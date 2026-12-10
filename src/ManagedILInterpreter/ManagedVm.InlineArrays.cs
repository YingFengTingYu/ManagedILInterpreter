using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal sealed record InlineArrayShape(FieldDefinition? Field, TypeReference Element, int Length);

    internal partial class ManagedVm
    {
        private readonly AssemblyTypeCache<string, InlineArrayShape?> inlineShapes = new();

        internal InlineArrayShape? InlineShape(TypeReference type)
        {
            if (!type.IsValueType || type.IsPrimitive)
            {
                return null;
            }
            var definition = FindGuestType(type);
            int frameworkLength = definition == null ? FrameworkInlineLength(type) : 0;
            if (definition is not { IsValueType: true } && frameworkLength == 0)
            {
                return null;
            }

            string key = TypeKey(type);
            var shapes = inlineShapes.For(type);
            if (shapes.TryGetValue(key, out var cached))
            {
                return cached;
            }

            if (frameworkLength != 0)
            {
                var item = ((GenericInstanceType)type).GenericArguments[0];
                ValidateElement(item);
                return shapes[key] = new(null, item, frameworkLength);
            }
            var attribute = definition!.CustomAttributes.FirstOrDefault(a =>
                            a.AttributeType.FullName == "System.Runtime.CompilerServices.InlineArrayAttribute" &&
                            PackageAssemblies.IsFramework(PackageAssemblies.Scope(a.AttributeType)));
            if (attribute == null)
            {
                return shapes[key] = null;
            }

            if (attribute.ConstructorArguments is not [{ Type.MetadataType: MetadataType.Int32, Value: int length }] ||
                            length < 1 || definition.IsExplicitLayout || definition.ClassSize > 0 || definition.IsEnum ||
                            definition.Fields.Where(f => !f.IsStatic).ToArray() is not [var field])
            {
                throw new TypeLoadException($"Invalid inline array declaration '{type}'.");
            }

            if (length > MaxBlockBytes / GuestPointerSize)
            {
                throw new VmLimitException($"Inline array '{type}' exceeds the element budget.");
            }

            var element = ResolveType(field.FieldType, GenericContext.For(type));
            ValidateElement(element);
            return shapes[key] = new(field, element, length);

            void ValidateElement(TypeReference elementType)
            {
                if (elementType is ByReferenceType && definition != null && assemblies.IsFrameworkImage(definition.Module) &&
                    definition.CustomAttributes.Any(a => a.AttributeType.FullName == "System.Runtime.CompilerServices.IsByRefLikeAttribute"))
                {
                    return;
                }

                if (elementType is GenericParameter || ManagedBcl.InvalidGenericArgument(this, elementType))
                {
                    throw new TypeLoadException($"Unsupported inline array element '{elementType}'.");
                }
            }
        }

        // These fifteen public .NET 10 structures all have one private field of T and
        // [InlineArray(N)]. A type with the same name in another assembly is unrelated.
        private static int FrameworkInlineLength(TypeReference type)
        {
            if (type is not GenericInstanceType { GenericArguments.Count: 1 } generic ||
                generic.ElementType.Namespace != "System.Runtime.CompilerServices" || generic.ElementType.DeclaringType != null)
            {
                return 0;
            }

            int length = generic.ElementType.Name switch
            {
                "InlineArray2`1" => 2,
                "InlineArray3`1" => 3,
                "InlineArray4`1" => 4,
                "InlineArray5`1" => 5,
                "InlineArray6`1" => 6,
                "InlineArray7`1" => 7,
                "InlineArray8`1" => 8,
                "InlineArray9`1" => 9,
                "InlineArray10`1" => 10,
                "InlineArray11`1" => 11,
                "InlineArray12`1" => 12,
                "InlineArray13`1" => 13,
                "InlineArray14`1" => 14,
                "InlineArray15`1" => 15,
                "InlineArray16`1" => 16,
                _ => 0
            };
            if (length == 0)
            {
                return 0;
            }

            var scope = PackageAssemblies.Scope(type);
            return (scope.Name, Convert.ToHexString(scope.PublicKeyToken ?? [])) is
                ("System.Private.CoreLib", "7CEC85D7BEA7798E") or ("System.Runtime", "B03F5F7F11D50A3A") ? length : 0;
        }

        internal Array InlineStorage(GuestObject value, InlineArrayShape shape)
        {
            if (value.InlineElements is { } existing)
            {
                return existing;
            }

            ChargeBlock(checked(shape.Length * GuestPointerSize));
            return value.InlineElements = shape.Element is ByReferenceType
                ? new VmReference?[shape.Length] : NewArray(shape.Element, GenericContext.Empty, shape.Length);
        }
    }

    // Keep a reference to the original variable. Assigning a new struct to that variable must
    // immediately become visible through outstanding element references and sliced spans.
    internal sealed class VmInlineBuffer(ManagedVm vm, VmReference source, InlineArrayShape shape)
    {
        internal VmReference Source => source;
        internal int Length => shape.Length;
        internal TypeReference Element => shape.Element;

        internal VmPointer Pointer(int index, bool readOnly)
        {
            if (Element is ByReferenceType)
            {
                int width = vm.GuestPointerSize;
                return new VmPointer(this, checked(index * width), checked(Length * width),
                    (_, _, _) => throw new VmFaultException("Cannot access bytes of a managed byref buffer."))
                    { ReadOnly = readOnly || source.IsReadOnly, Alignment = width };
            }

            int unit = vm.MemorySize(Element);
            int length = checked(unit * Length);
            if (length > ManagedVm.MaxBlockBytes)
            {
                throw new VmLimitException("Inline array exceeds the byte budget.");
            }

            return new(source, checked(index * unit), length, (offset, bytes, write) =>
                        {
                            if (write && (readOnly || source.IsReadOnly))
                            {
                                throw new VmFaultException("Cannot write through a read-only inline array reference.");
                            }

                            vm.ChargeBlock(bytes.Length);
                            int used = 0;
                            while (used < bytes.Length)
                            {
                                int start = offset % unit;
                                int count = Math.Min(unit - start, bytes.Length - used);
                                var slot = Address(offset / unit);
                                var raw = vm.Encode(slot.Value, Element);
                                if (write)
                                {
                                    bytes.AsSpan(used, count).CopyTo(raw.AsSpan(start));
                                    slot.Value = vm.Decode(raw, Element);
                                }
                                else
                                {
                                    raw.AsSpan(start, count).CopyTo(bytes.AsSpan(used));
                                }
                                used += count;
                                offset += count;
                            }
                        });
        }

        internal VmReference Address(int index, bool readOnly = false, bool allowEnd = false)
        {
            if ((uint)index > (uint)Length || index == Length && !allowEnd)
            {
                throw new IndexOutOfRangeException();
            }

            GuestObject Current() => source.Value as GuestObject ?? throw new VmFaultException("Missing inline array storage.");
            object? Read()
            {
                var value = vm.InlineStorage(Current(), shape).GetValue(index);
                return (readOnly || source.IsReadOnly) && Element.IsValueType ? vm.Copy(value) : value;
            }
            void Write(object? value)
            {
                if (source.IsReadOnly || readOnly)
                {
                    throw new VmFaultException("Cannot write through a read-only inline array reference.");
                }

                var current = Current();
                vm.InlineStorage(current, shape).SetValue(vm.ConvertValue(value, Element, GenericContext.Empty), index);
                // Fields in a byte-backed enclosing struct materialize their value on each read.
                if (!ReferenceEquals(source.Value, current))
                {
                    source.Value = current;
                }
            }
            return new(Read, Write, Element, this, index, readOnly: readOnly || source.IsReadOnly);
        }
    }
}
