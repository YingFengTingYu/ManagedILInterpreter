using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal partial class ManagedVm
    {
        private readonly record struct ByteRange(int Start, int End);
        private sealed record SlotLayout(int Size, int Alignment, List<ByteRange> References);
        private readonly AssemblyTypeCache<string, SlotLayout> slotLayouts = new();
        private readonly HashSet<string> pendingSlotLayouts = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> invalidSlotLayouts = new(StringComparer.Ordinal);
        private readonly HashSet<string> checkedContainers = new(StringComparer.Ordinal);

        internal void CheckMaterializedLayout(TypeReference type, int depth = 0)
        {
            if (depth >= 64)
            {
                throw new TypeLoadException($"Excessively nested value layout '{type.FullName}'.");
            }

            if (type is TypeSpecification specification and not (GenericInstanceType or FunctionPointerType))
            {
                CheckMaterializedLayout(specification.ElementType, depth + 1);
                return;
            }
            if (type.IsPrimitive || assemblies.Find(type) is not { } definition)
            {
                return;
            }

            if (definition.IsExplicitLayout)
            {
                _ = ValueSlots(type, definition);
                return;
            }
            if (type.ContainsGenericParameter)
            {
                return;
            }

            string key = TypeKey(type);
            if (checkedContainers.Contains(key))
            {
                return;
            }

            var context = GenericContext.For(type);
            foreach (var field in definition.Fields)
            {
                if (field.IsStatic || !field.FieldType.IsValueType && !field.FieldType.IsGenericParameter)
                {
                    continue;
                }

                var member = ResolveType(field.FieldType, context);
                if (member.IsValueType)
                {
                    CheckMaterializedLayout(member, depth + 1);
                }
            }
            if (definition.IsClass && !definition.IsValueType && definition.BaseType != null)
            {
                CheckMaterializedLayout(ResolveType(definition.BaseType, context), depth + 1);
            }

            checkedContainers.Add(key);
        }

        // Store disjoint ranges, never an allocation indexed by a guest field offset.
        private SlotLayout ValueSlots(TypeReference type, TypeDefinition definition)
        {
            string key = TypeKey(type);
            var layouts = slotLayouts.For(type);
            if (layouts.TryGetValue(key, out var cached))
            {
                return cached;
            }

            if (invalidSlotLayouts.TryGetValue(key, out var reason))
            {
                throw new TypeLoadException(reason);
            }

            if (pendingSlotLayouts.Count >= 64 || !pendingSlotLayouts.Add(key))
            {
                throw new TypeLoadException($"Recursive or excessively nested layout '{type.FullName}'.");
            }

            try
            {
                if (definition.IsExplicitLayout && definition.HasGenericParameters)
                {
                    throw new TypeLoadException($"Generic type '{type.FullName}' declares explicit layout.");
                }

                return layouts[key] = BuildValueSlots(type, definition);
            }
            catch (OverflowException)
            {
                var message = $"Field extent overflows the layout of '{type.FullName}'.";
                invalidSlotLayouts[key] = message;
                throw new TypeLoadException(message);
            }
            catch (TypeLoadException invalid)
            {
                invalidSlotLayouts[key] = invalid.Message;
                throw;
            }
            finally { pendingSlotLayouts.Remove(key); }
        }

        private SlotLayout StorageSlots(TypeReference type)
        {
            if (type is PointerType or FunctionPointerType)
            {
                return new(GuestPointerSize, GuestPointerSize, []);
            }

            if (type is ByReferenceType)
            {
                throw new TypeLoadException($"Unsupported managed byref in explicit storage: '{type}'.");
            }

            if (!type.IsValueType)
            {
                return new(GuestPointerSize, GuestPointerSize, [new(0, GuestPointerSize)]);
            }

            if (!type.IsPrimitive && assemblies.Find(type) is { } definition)
            {
                return definition.IsEnum ? StorageSlots(EnumStorage(definition)) : ValueSlots(type, definition);
            }
            if (ManagedBcl.IsBigIntegerType(type))
            {
                return ValueSlots(type, ManagedBcl.BigIntegerType);
            }

            if (ManagedTupleLayout(type) is { } tuple)
            {
                var references = new List<ByteRange>();
                if (tuple.ContainsReferences)
                {
                    foreach (var field in tuple.Fields)
                    {
                        foreach (var range in StorageSlots(field.Type).References)
                        {
                            Tick();
                            references.Add(new(checked(field.Offset + range.Start), checked(field.Offset + range.End)));
                        }
                    }
                    references.Sort((left, right) => left.Start.CompareTo(right.Start));
                }
                return new(tuple.Size, tuple.Alignment, references);
            }

            if (NullableStorageLayout(type) is { } nullable)
            {
                var child = StorageSlots(nullable.Element);
                var references = child.References.Select(range =>
                    new ByteRange(checked(nullable.ValueOffset + range.Start), checked(nullable.ValueOffset + range.End))).ToList();
                return new(nullable.Size, nullable.Alignment, references);
            }

            if (InlineShape(type) is { } inline)
            {
                // Validate the complete nested size before expanding GC slot ranges.
                var size = SizeOf(type);
                if (size > MaxBlockBytes)
                {
                    throw new VmLimitException("Inline array exceeds the layout byte budget.");
                }

                var item = StorageSlots(inline.Element);
                var references = new List<ByteRange>();
                for (int i = 0; i < inline.Length; i++)
                {
                    foreach (var range in item.References)
                    {
                        Tick();
                        references.Add(new(i * item.Size + range.Start, i * item.Size + range.End));
                    }
                }
                return new(size, item.Alignment, references);
            }
            // The interpreter knows the storage of its primitive platform values without a host Type.
            var scalar = Layout(type, 0);
            return new(scalar.Size, scalar.Alignment, []);
        }

        private SlotLayout BuildValueSlots(TypeReference type, TypeDefinition definition)
        {
            var context = GenericContext.For(type);
            var fields = new List<(FieldDefinition Field, TypeReference Type, SlotLayout Slot)>();
            foreach (var field in definition.Fields)
            {
                if (field.IsStatic)
                {
                    continue;
                }

                Tick();
                var member = ResolveType(field.FieldType, context);
                var slot = StorageSlots(member);
                fields.Add((field, member, slot));
            }
            bool containsReferences = fields.Any(f => f.Slot.References.Count > 0);
            bool automatic = !definition.IsExplicitLayout && containsReferences;
            var offsets = automatic ? new int[fields.Count] : [];
            var shape = automatic ? PlaceAutoFields(fields.Select(f => AutoField(f.Type, (f.Slot.Size, f.Slot.Alignment))).ToArray(),
                containsReferences, (index, offset) => offsets[index] = offset) : default;
            int pack = definition.PackingSize > 0 ? definition.PackingSize : DefaultPackingSize;
            int end = 0, alignment = 1;
            var references = new List<ByteRange>();
            var scalars = new List<ByteRange>();
            // Inline arrays repeat the same value shape at each element stride.
            var inline = definition.IsExplicitLayout ? null : InlineShape(type);
            for (int index = 0; index < fields.Count; index++)
            {
                var (field, _, slot) = fields[index];
                int memberAlignment = Math.Min(pack, slot.Alignment);
                int offset = automatic ? offsets[index] : definition.IsExplicitLayout ? field.Offset : Align(end, memberAlignment);
                if (offset < 0)
                {
                    throw new TypeLoadException($"Invalid offset on '{field.FullName}'.");
                }

                int count = inline?.Length ?? 1;
                int fieldEnd = checked(offset + checked(slot.Size * count));
                if (slot.References.Count == 0)
                {
                    if (definition.IsExplicitLayout)
                    {
                        scalars.Add(new(offset, fieldEnd));
                    }
                }
                else
                {
                    for (int i = 0; i < count; i++)
                    {
                        Tick();
                        int start = checked(offset + i * slot.Size), cursor = start;
                        foreach (var reference in slot.References)
                        {
                            Tick();
                            int first = checked(start + reference.Start), last = checked(start + reference.End);
                            if ((first % GuestPointerSize) != 0)
                            {
                                throw new TypeLoadException($"Unaligned object reference in '{field.FullName}'.");
                            }

                            if (definition.IsExplicitLayout && cursor < first)
                            {
                                scalars.Add(new(cursor, first));
                            }

                            references.Add(new(first, last));
                            cursor = last;
                        }
                        if (definition.IsExplicitLayout && cursor < start + slot.Size)
                        {
                            scalars.Add(new(cursor, start + slot.Size));
                        }
                    }
                }
                end = Math.Max(end, fieldEnd);
                alignment = Math.Max(alignment, memberAlignment);
            }
            if (references.Count > 0)
            {
                alignment = Math.Max(alignment, GuestPointerSize);
            }
            if (automatic)
            {
                alignment = shape.Alignment;
            }

            var merged = new List<ByteRange>();
            foreach (var part in references.OrderBy(r => r.Start))
            {
                if (merged.Count > 0 && merged[^1].End >= part.Start)
                {
                    var previous = merged[^1];
                    merged[^1] = new(previous.Start, Math.Max(previous.End, part.End));
                }
                else
                {
                    merged.Add(part);
                }
            }
            int next = 0;
            foreach (var scalar in scalars.OrderBy(r => r.Start))
            {
                while (next < merged.Count && merged[next].End <= scalar.Start)
                {
                    next++;
                }

                if (next < merged.Count && merged[next].Start < scalar.End)
                {
                    throw new TypeLoadException($"Object reference overlaps scalar storage in '{type.FullName}'.");
                }
            }
            int size = Math.Max(1, automatic ? end : Math.Max(end, definition.ClassSize));
            if (automatic || definition.ClassSize <= 0 || merged.Count > 0)
            {
                size = Align(size, alignment);
            }

            return new(size, alignment, merged);
        }
    }
}
