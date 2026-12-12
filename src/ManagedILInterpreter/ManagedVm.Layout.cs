using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal sealed record MarshaledFieldInfo(FieldDefinition Field, TypeReference Type, int Offset, int Size, int Alignment, bool WideChars);

    internal partial class ManagedVm
    {
        private const int DefaultPackingSize = 64;
        private readonly AssemblyTypeCache<string, (int Size, int Alignment, IReadOnlyList<MarshaledFieldInfo> Fields)> marshaledLayouts = new();

        private sealed class UnsupportedMarshalTupleException(TypeReference type) :
            Exception($"'{type.FullName}' cannot be marshaled as a structure.");

        internal (int Size, int Alignment, IReadOnlyList<MarshaledFieldInfo> Fields) MarshaledLayout(TypeReference type,
            bool forStructure = false)
        {
            string key = TypeKey(type);
            var layouts = marshaledLayouts.For(type);
            if (layouts.TryGetValue(key, out var existing))
            {
                return existing;
            }

            var fields = new List<MarshaledFieldInfo>();
            try
            {
                var shape = Layout(type, 0, marshaled: true, fieldAt: (field, member, offset, slot, wide) =>
                    fields.Add(new(field, member, offset, slot.Size, slot.Alignment, wide)));
                return layouts[key] = (shape.Size, shape.Alignment, fields);
            }
            catch (UnsupportedMarshalTupleException error)
            {
                throw forStructure ? new TypeLoadException(error.Message) : new ArgumentException(error.Message);
            }
        }

        // An explicit-layout union may legally give two reference fields the same GC slot.
        // Store that reference as a managed object, including while its containing value is boxed.
        internal static FieldDefinition StorageField(FieldDefinition field)
        {
            if (field.IsStatic || !field.DeclaringType.IsExplicitLayout || !IsObjectSlot(field.FieldType))
            {
                return field;
            }
            if (field.Offset < 0 || field.Offset % IntPtr.Size != 0)
            {
                throw new TypeLoadException($"Field '{field}' is not aligned for a managed reference.");
            }
            foreach (var candidate in field.DeclaringType.Fields)
                if (!candidate.IsStatic && candidate.Offset == field.Offset && IsObjectSlot(candidate.FieldType))
                    return candidate;
            throw new InvalidOperationException("No matching explicit-layout field.");

            static bool IsObjectSlot(TypeReference t) => !t.IsValueType && t is not (PointerType or FunctionPointerType or ByReferenceType or GenericParameter);
        }

        internal (string Location, TypeReference Element, bool ReadOnly) FieldAddressInfo(TypeReference owner, FieldReference field, MethodDefinition caller)
        {
            if (ManagedBcl.TupleFields(owner) is { } fields)
            {
                int index = ManagedBcl.TupleFieldIndex(field.Name);
                if ((uint)index >= (uint)fields.Length ||
                    TypeKey(ResolveType(field.FieldType, GenericContext.For(owner))) != TypeKey(fields[index]))
                {
                    throw new MissingFieldException(owner.FullName, field.Name);
                }
                return (TypeKey(owner) + ":" + field.Name, fields[index], false);
            }

            var type = FindGuestType(owner);
            if (type == null)
            {
                return (TypeKey(owner) + ":" + field.Name, ResolveType(field.FieldType, GenericContext.For(owner)), false);
            }
            var (member, declaredOwner) = Field(field, owner);
            if (member.IsStatic)
            {
                Initialize(declaredOwner);
            }
            bool readOnly = member.IsInitOnly && !(caller.IsConstructor &&
                caller.DeclaringType == member.DeclaringType && caller.IsStatic == member.IsStatic);
            // Preserve the actual slot type even if a caller supplies a malformed MemberRef signature.
            var element = ResolveType(member.FieldType, GenericContext.For(declaredOwner));
            return (TypeKey(declaredOwner) + ":" + StorageField(member).MetadataToken.ToInt32(), element, readOnly);
        }

        internal int SizeOf(TypeReference type) => Layout(type, 0).Size;

        internal int MarshaledSize(TypeReference type, bool forStructure = false)
        {
            if (type is GenericInstanceType || type.HasGenericParameters || FindGuestType(type)?.IsEnum == true)
            {
                throw new ArgumentException($"'{type.FullName}' has no standalone marshal size.");
            }

            return MarshaledLayout(type, forStructure).Size;
        }

        internal nint MarshaledOffset(TypeReference type, string name)
        {
            if (type.HasGenericParameters || type.ContainsGenericParameter)
            {
                throw new ArgumentException($"'{type.FullName}' is an open generic type.", "t");
            }

            var owner = FindGuestType(type) ?? (ManagedBcl.IsWideNumericType(type) ? ManagedBcl.FrameworkTypeDefinition(type) : null);
            var field = MarshaledLayout(type).Fields.LastOrDefault(member => member.Field.Name == name &&
                (member.Field.DeclaringType == owner || !member.Field.IsPrivate));
            return field?.Offset ?? throw new ArgumentException($"'{name}' is not an instance field of '{type.FullName}'.", "fieldName");
        }

        private (int Size, int Alignment) Layout(TypeReference type, int depth, bool marshaled = false, bool wideChars = false,
            Action<FieldDefinition, TypeReference, int, (int Size, int Alignment), bool>? fieldAt = null, bool transferable = false)
        {
            Tick();
            transferable |= !marshaled && fieldAt != null;
            if (depth > 64)
            {
                throw new VmFaultException("Invalid nested value-type layout.");
            }

            if (type is ByReferenceType or FunctionPointerType or PointerType || !marshaled && !type.IsValueType)
            {
                return (IntPtr.Size, IntPtr.Size);
            }

            if (marshaled && depth > 0 && type.MetadataType == MetadataType.String)
            {
                return (IntPtr.Size, IntPtr.Size);
            }

            if (marshaled && IsDecimalStorage(type))
            {
                return (16, 8);
            }
            if (marshaled && ManagedBcl.TupleFields(type) is { } tupleFields)
            {
                return MarshaledTupleLayout(type, tupleFields, depth, fieldAt);
            }
            if (!marshaled && FrameworkStorageLayout(type) is { Size: > 0 } framework)
            {
                return framework;
            }
            if (ManagedBcl.IsBigIntegerType(type))
            {
                if (marshaled)
                {
                    throw new ArgumentException($"'{type.FullName}' cannot be marshaled as a structure.");
                }
                if (transferable)
                {
                    throw new VmFaultException($"Cannot transfer bytes from '{type}' containing managed references.");
                }

                var slots = ValueSlots(type, ManagedBcl.BigIntegerType);
                return (slots.Size, slots.Alignment);
            }

            int scalar = type.MetadataType switch
            {
                MetadataType.Boolean when marshaled => 4,
                MetadataType.Char when marshaled => wideChars ? 2 : 1,
                MetadataType.Boolean or MetadataType.Byte or MetadataType.SByte => 1,
                MetadataType.Char or MetadataType.Int16 or MetadataType.UInt16 => 2,
                MetadataType.Int32 or MetadataType.UInt32 or MetadataType.Single => 4,
                MetadataType.Int64 or MetadataType.UInt64 or MetadataType.Double => 8,
                MetadataType.IntPtr or MetadataType.UIntPtr => IntPtr.Size,
                MetadataType.ValueType when ManagedBcl.IsArgumentHandle(type) => IntPtr.Size,
                _ => 0
            };
            if (scalar != 0)
            {
                return (scalar, scalar);
            }

            if (!marshaled && ManagedTupleLayout(type, depth, transferable) is { } tuple)
            {
                return (tuple.Size, tuple.Alignment);
            }
            if (!marshaled && NullableStorageLayout(type, depth, transferable) is { } nullable)
            {
                return (nullable.Size, nullable.Alignment);
            }
            bool wideNumeric = marshaled && ManagedBcl.IsWideNumericType(type);
            var definition = FindGuestType(type) ?? (wideNumeric ? ManagedBcl.FrameworkTypeDefinition(type) : null);
            var valueType = definition ?? (!marshaled ? ManagedBcl.FrameworkTypeDefinition(type) : null);
            if (valueType?.IsEnum == true)
            {
                return Layout(EnumStorage(valueType), depth + 1, marshaled);
            }
            if (!marshaled && !transferable && definition is { IsValueType: true, IsExplicitLayout: true })
            {
                var slots = ValueSlots(type, definition);
                return (slots.Size, slots.Alignment);
            }
            if (InlineShape(type) is { } inline)
            {
                if (transferable && !inline.Element.IsValueType)
                {
                    throw new VmFaultException($"Cannot transfer bytes from inline array '{type}' containing managed references.");
                }

                var slot = Layout(inline.Element, depth + 1, marshaled, wideChars, transferable: transferable);
                if (inline.Field != null)
                {
                    fieldAt?.Invoke(inline.Field, inline.Element, 0, slot, wideChars);
                }

                int elementAlignment = slot.Alignment;
                if (definition is { PackingSize: > 0 } && (marshaled || !ManagedBcl.ContainsReferences(this, inline.Element, depth + 1)))
                {
                    elementAlignment = Math.Min(elementAlignment, definition.PackingSize);
                }

                return (checked(slot.Size * inline.Length), elementAlignment);
            }
            if (!marshaled && !transferable && definition is { IsValueType: true, IsExplicitLayout: false } &&
                ManagedBcl.ContainsReferences(this, type, depth))
            {
                return ManagedReferenceLayout(type, definition, depth);
            }

            if (definition == null || definition.IsAutoLayout)
            {
                if (marshaled)
                {
                    throw new ArgumentException($"'{type.FullName}' cannot be marshaled as a structure.");
                }

                throw new VmFaultException($"No managed storage layout for '{type.FullName}'.");
            }
            int pack = definition.PackingSize > 0 ? definition.PackingSize : DefaultPackingSize;
            int end = 0, alignment = 1;
            if (marshaled && !definition.IsValueType && definition.BaseType is { MetadataType: not MetadataType.Object } parent)
            {
                var inherited = Layout(ResolveType(parent, GenericContext.For(type)), depth + 1, true, fieldAt: fieldAt);
                (end, alignment) = inherited;
            }
            foreach (var field in definition.Fields.Where(f => !f.IsStatic))
            {
                var fieldType = ResolveType(field.FieldType, GenericContext.For(type));
                if (!marshaled && !fieldType.IsValueType && fieldType is not (PointerType or FunctionPointerType))
                {
                    throw new VmFaultException($"Layout of a struct containing references is runtime-specific: '{type}'.");
                }

                bool wide = definition.IsUnicodeClass || definition.IsAutoClass && PortableHostPlatform.IsWindows();
                var member = marshaled && field.HasMarshalInfo
                    ? MarshaledField(fieldType, field.MarshalInfo, depth + 1, wide)
                    : Layout(fieldType, depth + 1, marshaled, wide, transferable: transferable);
                int memberAlignment = Math.Min(pack, member.Alignment);
                alignment = Math.Max(alignment, memberAlignment);
                int offset = definition.IsExplicitLayout ? field.Offset : Align(end, memberAlignment);
                if (offset < 0)
                {
                    throw new VmFaultException($"Invalid field offset for '{field}'.");
                }

                fieldAt?.Invoke(field, fieldType, offset, member, wide);
                end = Math.Max(end, checked(offset + member.Size));
            }
            if (wideNumeric)
            {
                // Int128 and UInt128 inherit the runtime's alignment beyond that of their UInt64 fields.
                return FrameworkStorageLayout(type);
            }
            int size = definition.ClassSize > 0 ? Math.Max(definition.ClassSize, end) : Align(end, alignment);
            return (Math.Max(1, size), alignment);
        }

        private (int Size, int Alignment) MarshaledTupleLayout(TypeReference type, TypeReference[] fields, int depth,
            Action<FieldDefinition, TypeReference, int, (int Size, int Alignment), bool>? fieldAt)
        {
            if (fields.Length > 1)
            {
                throw new UnsupportedMarshalTupleException(type);
            }
            if (fields.Length == 0)
            {
                return (1, 1);
            }

            var item = fields[0];
            (int Size, int Alignment) slot;
            if (ManagedBcl.TupleFields(item) is { Length: > 1 } && depth > 0)
            {
                // A nested sequential native layout retains a one-byte slot for its
                // unmarshalable member. Transferring that member still raises TypeLoadException.
                slot = (1, 1);
            }
            else if (!item.IsValueType && item is not (ByReferenceType or PointerType or FunctionPointerType) &&
                FindGuestType(item) is not { IsSequentialLayout: true } and not { IsExplicitLayout: true })
            {
                // The native descriptor for a reference without formatted layout is a pointer.
                // Only reference forms already supported by the VM have a transfer codec.
                slot = (IntPtr.Size, IntPtr.Size);
            }
            else
            {
                slot = MarshaledTupleFieldLayout(item, depth + 1);
            }

            if (fieldAt != null)
            {
                var field = ManagedBcl.FrameworkTypeDefinition(type)?.Fields.FirstOrDefault(f => f.Name == "Item1") ??
                    throw new VmFaultException($"Missing field metadata for '{type.FullName}'.");
                fieldAt(field, item, 0, slot, false);
            }
            return (Align(slot.Size, slot.Alignment), slot.Alignment);
        }

        private (int Size, int Alignment) MarshaledTupleFieldLayout(TypeReference type, int depth)
        {
            if (NullableElement(type) is { } element)
            {
                Tick();
                if (depth > 64)
                {
                    throw new VmFaultException("Invalid nested value-type layout.");
                }
                var member = MarshaledTupleFieldLayout(element, depth + 1);
                int alignment = Math.Max(sizeof(int), member.Alignment);
                int size = checked(Align(sizeof(int), member.Alignment) + member.Size);
                return (Align(size, alignment), alignment);
            }

            if (IsFrameworkStorage(type, "System.Guid") || IsFrameworkStorage(type, "System.TimeSpan"))
            {
                return FrameworkStorageLayout(type);
            }
            if (ManagedBcl.FrameworkTypeDefinition(type) is { IsEnum: true } enumeration)
            {
                type = EnumStorage(enumeration);
            }
            return Layout(type, depth, marshaled: true);
        }

        private (int Size, int Alignment) MarshaledField(TypeReference type, MarshalInfo info, int depth, bool wide)
        {
            if (info is FixedSysStringMarshalInfo text && type.MetadataType == MetadataType.String && text.Size > 0)
            {
                return (checked(text.Size * (wide ? 2 : 1)), wide ? 2 : 1);
            }

            if (info is FixedArrayMarshalInfo fixedArray && type is ArrayType array && fixedArray.Size > 0)
            {
                var element = fixedArray.ElementType is NativeType.None or NativeType.Max
                    ? Layout(array.ElementType, depth, true, wide)
                    : NativeScalarLayout(fixedArray.ElementType);
                return (checked(element.Size * fixedArray.Size), element.Alignment);
            }
            return NativeScalarLayout(info.NativeType);
        }

        private (int Size, int Alignment) ManagedReferenceLayout(TypeReference type, TypeDefinition definition, int depth)
        {
            // Sequential value types with GC fields use the same automatic field placement.
            var context = GenericContext.For(type);
            var fields = new List<AutoLayoutField>();
            foreach (var field in definition.Fields)
            {
                if (field.IsStatic)
                {
                    continue;
                }

                var item = ResolveType(field.FieldType, context);
                fields.Add(AutoField(item, Layout(item, depth + 1)));
            }
            return PlaceAutoFields(fields, containsReferences: true);
        }

        private static (int Size, int Alignment) NativeScalarLayout(NativeType type)
        {
            int size = type switch
            {
                NativeType.U1 or NativeType.I1 => 1,
                NativeType.U2 or NativeType.I2 or NativeType.VariantBool => 2,
                NativeType.U4 or NativeType.I4 or NativeType.R4 or NativeType.Boolean or NativeType.Error => 4,
                NativeType.U8 or NativeType.I8 or NativeType.R8 or NativeType.Currency => 8,
                NativeType.Int or NativeType.UInt or NativeType.LPStr or NativeType.LPWStr or NativeType.LPTStr or
                    NativeType.BStr or NativeType.Func or (NativeType)48 /* UnmanagedType.LPUTF8Str */ => IntPtr.Size,
                _ => throw new VmFaultException($"Unsupported field marshal descriptor '{type}'.")
            };
            return (size, size);
        }

        private static int Align(int offset, int alignment) =>
            checked((offset + alignment - 1) / alignment * alignment);
    }
}
