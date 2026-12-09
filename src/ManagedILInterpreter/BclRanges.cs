using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        internal static bool IsIndexOrRange(TypeReference type) =>
            type.FullName is "System.Index" or "System.Range" && ScalarPlatformType(type);

        private static bool TryRangeValue(ManagedVm vm, MethodReference method, object? target,
            object?[] args, bool construct, out object? result)
        {
            result = null;
            if (!ValidScalarSignature(method))
            {
                return false;
            }

            if (method.HasThis && (construct || target is VmReference) && method.Name == ".ctor")
            {
                object? value = method.FullName switch
                {
                    "System.Void System.Index::.ctor(System.Int32,System.Boolean)" => new Index((int)args[0]!, (bool)args[1]!),
                    "System.Void System.Range::.ctor(System.Index,System.Index)" => new Range((Index)args[0]!, (Index)args[1]!),
                    _ => null
                };
                if (value == null)
                {
                    return false;
                }
                if (target is VmReference address)
                {
                    address.Value = value;
                }
                else
                {
                    result = value;
                }
                return true;
            }

            if (!method.HasThis)
            {
                result = method.FullName switch
                {
                    "System.Index System.Index::get_Start()" => Index.Start,
                    "System.Index System.Index::get_End()" => Index.End,
                    "System.Index System.Index::FromStart(System.Int32)" or
                        "System.Index System.Index::op_Implicit(System.Int32)" => Index.FromStart((int)args[0]!),
                    "System.Index System.Index::FromEnd(System.Int32)" => Index.FromEnd((int)args[0]!),
                    "System.Range System.Range::get_All()" => System.Range.All,
                    "System.Range System.Range::StartAt(System.Index)" => System.Range.StartAt((Index)args[0]!),
                    "System.Range System.Range::EndAt(System.Index)" => System.Range.EndAt((Index)args[0]!),
                    _ => null
                };
                return result != null;
            }

            switch (target)
            {
                case Index index:
                    result = method.FullName switch
                    {
                        "System.Int32 System.Index::get_Value()" => index.Value,
                        "System.Boolean System.Index::get_IsFromEnd()" => index.IsFromEnd,
                        "System.Int32 System.Index::GetOffset(System.Int32)" => index.GetOffset((int)args[0]!),
                        "System.Boolean System.Index::Equals(System.Index)" => index.Equals((Index)args[0]!),
                        "System.Boolean System.Index::Equals(System.Object)" => index.Equals(args[0]),
                        "System.Int32 System.Index::GetHashCode()" => index.GetHashCode(),
                        "System.String System.Index::ToString()" => index.ToString(),
                        _ => null
                    };
                    break;
                case Range range:
                    result = method.FullName switch
                    {
                        "System.Index System.Range::get_Start()" => range.Start,
                        "System.Index System.Range::get_End()" => range.End,
                        "System.Boolean System.Range::Equals(System.Range)" => range.Equals((Range)args[0]!),
                        "System.Boolean System.Range::Equals(System.Object)" => range.Equals(args[0]),
                        "System.Int32 System.Range::GetHashCode()" => range.GetHashCode(),
                        "System.String System.Range::ToString()" => range.ToString(),
                        _ => null
                    };
                    if (method.FullName == "System.ValueTuple`2<System.Int32,System.Int32> System.Range::GetOffsetAndLength(System.Int32)" &&
                        method.ReturnType is GenericInstanceType tuple && ScalarPlatformType(tuple) && tuple.GenericArguments.All(ScalarPlatformType))
                    {
                        var (offset, length) = range.GetOffsetAndLength((int)args[0]!);
                        result = new GuestTuple(vm, tuple, tuple.GenericArguments.ToArray(), [offset, length]);
                    }
                    break;
            }
            return result != null;
        }

        private static bool TryRangeEquality(MethodReference method, object? target, object?[] args, out object? result)
        {
            result = null;
            if (method.Name != "Equals" || !method.HasThis || method.ExplicitThis || method.HasGenericParameters ||
                method.CallingConvention != MethodCallingConvention.Default || !CapabilityType(method.ReturnType, "System.Boolean") ||
                method.Parameters is not [{ ParameterType: var type }] || !IsIndexOrRange(type) ||
                !IsFrameworkGeneric(method.DeclaringType, "System.IEquatable`1", type))
            {
                return false;
            }

            result = (target, args[0]) switch
            {
                (Index left, Index right) => left.Equals(right),
                (Range left, Range right) => left.Equals(right),
                _ => null
            };
            return result != null;
        }

        private static bool TryGetSubArray(ManagedVm vm, MethodReference method, object?[] args, out object? result)
        {
            result = null;
            if (method is not GenericInstanceMethod { Name: "GetSubArray", HasThis: false, ExplicitThis: false,
                    CallingConvention: MethodCallingConvention.Generic, GenericArguments.Count: 1 } call ||
                call.ElementMethod.GenericParameters.Count != 1 || !ScalarPlatformType(method.DeclaringType) ||
                method.ReturnType is not ArrayType { IsVector: true } output || method.Parameters is not
                [{ ParameterType: ArrayType { IsVector: true } input }, { ParameterType: var rangeType }] ||
                !CapabilityType(rangeType, "System.Range") || !Matches(output.ElementType, call.GenericArguments[0]) ||
                !Matches(input.ElementType, output.ElementType) || args is not [var array, Range range])
            {
                return false;
            }

            PortableHostGuards.ThrowIfNull(array);
            if (array is not Array source || !PortableHostCollections.IsSzArray(source.GetType()))
            {
                throw new InvalidCastException(input.FullName);
            }

            var declared = input.ElementType;
            var element = vm.ArrayElementType(source) ?? (source is string[] ? method.Module.TypeSystem.String : declared);
            bool exact = Matches(element, declared);
            if (!exact && !vm.IsGuestAssignable(new ArrayType(element), input))
            {
                throw new InvalidCastException(input.FullName);
            }

            var (offset, length) = range.GetOffsetAndLength(source.Length);
            if (length == 0 && exact)
            {
                result = vm.EmptyArray(element, GenericContext.Empty);
                return true;
            }

            vm.ChargeBlock(length);
            var slice = vm.NewArray(element, GenericContext.Empty, length, initializeValueElements: false);
            if (element.IsValueType && source is object?[] slots && slice is object?[] values)
            {
                // A simulated struct occupies a reference slot, but its new array slot owns a copy.
                for (int i = 0; i < length; i++)
                {
                    vm.Tick();
                    values[i] = vm.Copy(slots[offset + i]);
                }
            }
            else
            {
                Array.Copy(source, offset, slice, 0, length);
            }
            result = slice;
            return true;
        }
    }
}
