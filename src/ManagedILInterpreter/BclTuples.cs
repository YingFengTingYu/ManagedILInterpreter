using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        internal sealed partial class GuestTuple(ManagedVm vm, TypeReference type, TypeReference[] fields,
            object?[]? items, byte[]? storage = null) : IFrameworkValue, IComparable
        {
            // A tuple read from memory keeps padding and arbitrary field bit patterns intact.
            private object?[]? values = items;
            private byte[]? bytes = storage;
            public TypeReference Type => type;
            public TypeReference[] Fields => fields;

            public GuestTuple Copy()
            {
                if (bytes != null)
                {
                    vm.ChargeBlock(bytes.Length);
                    return new(vm, type, fields, null, bytes.ToArray());
                }

                var copy = new object?[values!.Length];
                for (int i = 0; i < copy.Length; i++)
                    copy[i] = CopyElement(vm, fields[i], values[i]);
                return new(vm, type, fields, copy);
            }

            internal object? GetItem(int index) => bytes == null ? values![index] : vm.ReadTupleStorageField(type, index, bytes);

            internal object? ReadNullablePayload(int index) => bytes == null ? null : vm.ReadTupleNullablePayload(type, index, bytes);

            internal void SetItem(int index, object? value)
            {
                if (bytes == null)
                {
                    values![index] = CopyElement(vm, fields[index], value);
                }
                else
                {
                    vm.WriteTupleStorageField(type, index, bytes, value);
                }
            }

            internal bool CopyBytesTo(Span<byte> target)
            {
                if (bytes == null)
                {
                    return false;
                }

                bytes.CopyTo(target);
                return true;
            }

            internal void Assign(GuestTuple source)
            {
                if (!ReferenceEquals(this, source))
                {
                    var copy = source.Copy();
                    values = copy.values;
                    bytes = copy.bytes;
                }
            }
        }

        internal static bool IsValueTuple(TypeReference type)
        {
            const string prefix = "ValueTuple`";
            if (type is GenericInstanceType tuple)
            {
                int count = tuple.GenericArguments.Count;
                string name = tuple.ElementType.Name;
                if (count is < 1 or > 8 || tuple.ElementType.Namespace != "System" ||
                    name.Length != prefix.Length + 1 || name[prefix.Length] != '0' + count ||
                    !name.StartsWith(prefix, StringComparison.Ordinal)) return false;
            }
            else if (type.FullName != "System.ValueTuple") return false;
            return PackageAssemblies.IsFramework(PackageAssemblies.Scope(type));
        }

        internal static TypeReference[]? TupleFields(TypeReference type) => !IsValueTuple(type) ? null :
            type is GenericInstanceType tuple ? tuple.GenericArguments.ToArray() : [];

        internal static object? DefaultTuple(ManagedVm vm, TypeReference type) =>
            TupleFields(type) is { } fields ? new GuestTuple(vm, type, fields, fields.Select(t => vm.Default(t, GenericContext.Empty)).ToArray()) : null;

        internal static int TupleFieldIndex(string name) => name switch
        {
            "Item1" => 0,
            "Item2" => 1,
            "Item3" => 2,
            "Item4" => 3,
            "Item5" => 4,
            "Item6" => 5,
            "Item7" => 6,
            "Rest" => 7,
            _ => -1
        };

        // For a closed tuple and its matching !N field the receiver already
        // carries the substituted type. Open or malformed sites use TupleField.
        internal static int? DirectTupleIndex(FieldReference field, GuestTuple tuple)
        {
            if (field.FieldType is not GenericParameter { Type: GenericParameterType.Type } parameter ||
                field.DeclaringType is not GenericInstanceType owner || owner.ContainsGenericParameter)
                return null;
            int index = TupleFieldIndex(field.Name);
            return (uint)index < (uint)tuple.Fields.Length && parameter.Position == index &&
                Matches(owner, tuple.Type) ? index : null;
        }

        internal static bool TupleField(ManagedVm vm, TypeReference owner, FieldReference field, object? receiver,
            bool write, ref object? value)
        {
            var slot = receiver as VmReference;
            if ((slot != null ? slot.Value : receiver) is not GuestTuple tuple || !Matches(owner, tuple.Type))
            {
                return false;
            }

            int index = TupleFieldIndex(field.Name);
            if ((uint)index >= (uint)tuple.Fields.Length ||
                !Matches(vm.ResolveType(field.FieldType, GenericContext.For(owner)), tuple.Fields[index]))
            {
                throw new MissingFieldException(owner.FullName, field.Name);
            }

            if (write)
            {
                tuple.SetItem(index, vm.ConvertValue(value, tuple.Fields[index], GenericContext.Empty));
                if (slot != null && !ReferenceEquals(slot.Value, tuple))
                {
                    slot.Value = tuple;
                }
            }
            else
            {
                value = tuple.GetItem(index);
            }

            return true;
        }

        internal static VmReference? TupleAddress(object? value) => value is GuestTuple tuple ?
            new VmReference(() => tuple, v =>
            {
                if (v is not GuestTuple next || !Matches(tuple.Type, next.Type))
                {
                    throw new InvalidCastException();
                }

                tuple.Assign(next);
            }, tuple.Type, tuple) : null;

        internal static object? ReadTupleNullablePayload(object? receiver, string field) =>
            (receiver is VmReference slot ? slot.Value : receiver) is GuestTuple tuple
                ? tuple.ReadNullablePayload(TupleFieldIndex(field)) : null;

        private static bool TryTuple(ManagedVm vm, MethodReference site, object? target, object?[] args, bool construct, out object? result)
        {
            result = null;
            var owner = OpenName(site.DeclaringType);
            if (owner == "System.TupleExtensions")
            {
                return TryTupleExtension(vm, site, args, out result);
            }
            if (TryReferenceTuple(vm, site, target, args, construct, out result))
            {
                return true;
            }

            if (owner == "System.ValueTuple" && site.Name == "Create" && !site.HasThis && !site.ExplicitThis && args.Length <= 8)
            {
                var type = site.ReturnType;
                if (TupleFields(type) is not { } fields || fields.Length != args.Length || args.Length != site.Parameters.Count)
                {
                    return false;
                }

                if (fields.Length == 0)
                {
                    if (site is MethodSpecification || site.HasGenericParameters) return false;
                    result = new GuestTuple(vm, type, fields, []);
                    return true;
                }
                if (site is not GenericInstanceMethod factory || factory.GenericArguments.Count != fields.Length) return false;
                var contents = new object?[fields.Length];
                for (int i = 0; i < fields.Length; i++)
                {
                    var element = factory.GenericArguments[i];
                    if (!Matches(site.Parameters[i].ParameterType, element)) return false;
                    var value = CopyElement(vm, element, args[i]);
                    if (i == 7)
                    {
                        if (TupleFields(fields[i]) is not { Length: 1 } tail || !Matches(tail[0], element)) return false;
                        contents[i] = new GuestTuple(vm, fields[i], tail, [value]);
                    }
                    else
                    {
                        if (!Matches(fields[i], element)) return false;
                        contents[i] = value;
                    }
                }
                result = new GuestTuple(vm, type, fields, contents); return true;
            }
            if (site.Name == ".ctor" && site.HasThis && !site.ExplicitThis && site.CallingConvention == MethodCallingConvention.Default &&
                CapabilityType(site.ReturnType, "System.Void") && TupleFields(site.DeclaringType) is { Length: > 0 } members &&
                members.Length == args.Length && site.Parameters.Select(p => p.ParameterType).Zip(members).All(pair => Matches(pair.First, pair.Second)))
            {
                if (members.Length == 8 && args[7] is not GuestTuple)
                {
                    throw new ArgumentException("The last element of an eight-element tuple must be a ValueTuple.");
                }

                var tuple = new GuestTuple(vm, site.DeclaringType, members, args).Copy();
                if (construct)
                {
                    result = tuple;
                }
                else if (target is VmReference address)
                {
                    address.Value = tuple;
                }
                else
                {
                    return false;
                }

                return true;
            }
            if ((target is VmReference slot ? slot.Value : target) is not GuestTuple instance)
            {
                return false;
            }

            return TryValueTupleMember(vm, site, instance, target as VmReference, args, out result);
        }
    }
}
