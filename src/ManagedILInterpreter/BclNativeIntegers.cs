using System.Numerics;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        internal static bool TryNativeInteger(MethodReference method, object? target, object?[] args, out object? result)
        {
            result = null;
            bool signed = method.DeclaringType.MetadataType == MetadataType.IntPtr;
            if (!signed && method.DeclaringType.MetadataType != MetadataType.UIntPtr)
            {
                return false;
            }

            if (TryNativeBitOperation(signed, method, args, out result))
            {
                return true;
            }

            static nint Native(object? value) => value switch
            {
                nint n => n,
                nuint n => unchecked((nint)n),
                int n => n,
                uint n => unchecked((nint)n),
                long n => checked((nint)n),
                ulong n => unchecked((nint)checked((nuint)n)),
                _ => throw new VmFaultException("Expected a native integer.")
            };
            object Number(nint value) => signed ? (object)value : unchecked((nuint)value);
            switch (method.Name, args.Length)
            {
                case (".ctor", 1):
                    result = args[0] is VmFunction or VmReference or VmPointer ? args[0] : Number(Native(args[0]));
                    return true;
                case ("get_Size", 0): result = IntPtr.Size; return true;
                case ("get_MaxValue" or "get_MinValue", 0) when !method.HasThis && method.Parameters.Count == 0 &&
                    ValidScalarSignature(method) && Matches(method.ReturnType, method.DeclaringType):
                    bool maximum = method.Name == "get_MaxValue";
                    result = signed ? (object)unchecked((nint)(IntPtr.Size == 8
                        ? (maximum ? long.MaxValue : long.MinValue) : (maximum ? int.MaxValue : int.MinValue))) :
                        unchecked((nuint)(maximum ? (IntPtr.Size == 8 ? ulong.MaxValue : uint.MaxValue) : 0));
                    return true;
                case ("get_Zero", 0): result = Number(0); return true;
                case ("BigMul", 3) when !method.HasThis && ValidScalarSignature(method) &&
                    method.Parameters is [var left, var right, { ParameterType: ByReferenceType lower }] &&
                    Matches(left.ParameterType, method.DeclaringType) && Matches(right.ParameterType, method.DeclaringType) &&
                    Matches(lower.ElementType, method.DeclaringType) && Matches(method.ReturnType, method.DeclaringType):
                    result = NativeBigMul(signed, args); return true;
                case ("op_Equality" or "op_Inequality", 2):
                    bool equal = args[0] switch
                    {
                        VmReference a when args[1] is VmReference b => a.SameLocation(b),
                        VmPointer a when args[1] is VmPointer b => a.SameRegion(b) && a.Offset == b.Offset,
                        VmFunction a when args[1] is VmFunction b => a.Identity == b.Identity,
                        _ => Equals(args[0], args[1])
                    };
                    result = (method.Name == "op_Equality") == equal; return true;
                case ("Add" or "op_Addition", 2):
                    if (args[0] is VmPointer ptr) { result = ptr.Add(Native(args[1])); return true; }
                    result = Number(unchecked(Native(args[0]) + Native(args[1]))); return true;
                case ("Subtract" or "op_Subtraction", 2):
                    if (args[0] is VmPointer address) { result = address.Add(-Native(args[1])); return true; }
                    result = Number(unchecked(Native(args[0]) - Native(args[1]))); return true;
                case ("ToInt32", 0): result = checked((int)Native(target)); return true;
                case ("ToInt64", 0): result = (long)Native(target); return true;
                case ("ToUInt32", 0): result = checked((uint)(nuint)Native(target)); return true;
                case ("ToUInt64", 0): result = (ulong)(nuint)Native(target); return true;
                case ("ToPointer", 0): result = target; return true;
                case ("op_Explicit" or "op_Implicit", 1):
                    if (args[0] is VmFunction or VmReference or VmPointer)
                    {
                        if (method.ReturnType.MetadataType is not (MetadataType.IntPtr or MetadataType.UIntPtr or MetadataType.Pointer))
                        {
                            throw new VmFaultException("A managed address has no numeric representation.");
                        }

                        result = args[0]; return true;
                    }
                    nint bits = Native(args[0]);
                    result = method.ReturnType.MetadataType switch
                    {
                        MetadataType.Int32 => (object)checked((int)bits),
                        MetadataType.Int64 => (long)bits,
                        MetadataType.UInt32 => checked((uint)(nuint)bits),
                        MetadataType.UInt64 => (ulong)(nuint)bits,
                        MetadataType.UIntPtr => unchecked((nuint)bits),
                        MetadataType.IntPtr or MetadataType.Pointer => bits,
                        _ => throw new VmFaultException($"Unsupported native integer conversion '{method}'.")
                    };
                    return true;
                default: return false;
            }
        }

        private static object NativeBigMul(bool signed, object?[] args)
        {
            var lower = (VmReference?)args[2] ?? throw new NullReferenceException();
            if (signed)
            {
                nint left = NumberArgument<nint>(args[0]), right = NumberArgument<nint>(args[1]);
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_BITS
                nint high = PortableNativeMultiply.SignedNative(left, right, out nint low);
#else
                nint high = nint.BigMul(left, right, out nint low);
#endif
                lower.Value = low;
                return high;
            }

            nuint unsignedLeft = NumberArgument<nuint>(args[0]), unsignedRight = NumberArgument<nuint>(args[1]);
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_BITS
            nuint unsignedHigh = PortableNativeMultiply.UnsignedNative(unsignedLeft, unsignedRight, out nuint unsignedLow);
#else
            nuint unsignedHigh = nuint.BigMul(unsignedLeft, unsignedRight, out nuint unsignedLow);
#endif
            lower.Value = unsignedLow;
            return unsignedHigh;
        }

        private static bool TryNativeBitOperation(bool signed, MethodReference method, object?[] args, out object? result)
        {
            result = null;
            bool rotate = method.Name is "RotateLeft" or "RotateRight";
            if (method.Name is not ("LeadingZeroCount" or "TrailingZeroCount" or "PopCount" or "RotateLeft" or
                                    "RotateRight" or "Log2" or "IsPow2") ||
                method.HasThis || !ValidScalarSignature(method) || args.Length != (rotate ? 2 : 1) ||
                method.Parameters.Count != args.Length || !Matches(method.Parameters[0].ParameterType, method.DeclaringType) ||
                (method.Name == "IsPow2" ? !CapabilityType(method.ReturnType, "System.Boolean") :
                    !Matches(method.ReturnType, method.DeclaringType)) ||
                rotate && !CapabilityType(method.Parameters[1].ParameterType, "System.Int32"))
            {
                return false;
            }

            // Only a real native integer may enter numeric bit operations. VM references,
            // function handles and managed pointers have no numeric representation here.
            nuint value = signed ? unchecked((nuint)NumberArgument<nint>(args[0])) : NumberArgument<nuint>(args[0]);
            bool negative = signed && unchecked((nint)value) < 0;
            if (method.Name == "IsPow2")
            {
                result = !negative && BitOperations.IsPow2(value);
                return true;
            }
            if (negative && method.Name == "Log2")
            {
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_BITS
                PortableArgumentGuard.Check(unchecked((nint)value), nameof(value), includeZero: false);
#else
                result = nint.Log2(unchecked((nint)value));
                return true;
#endif
            }
            nuint bits = method.Name switch
            {
                "LeadingZeroCount" => (nuint)BitOperations.LeadingZeroCount(value),
                "TrailingZeroCount" => (nuint)BitOperations.TrailingZeroCount(value),
                "PopCount" => (nuint)BitOperations.PopCount(value),
                "RotateLeft" => BitOperations.RotateLeft(value, (int)args[1]!),
                "RotateRight" => BitOperations.RotateRight(value, (int)args[1]!),
                _ => (nuint)BitOperations.Log2(value)
            };
            result = signed ? (object)unchecked((nint)bits) : bits;
            return true;
        }
    }
}
