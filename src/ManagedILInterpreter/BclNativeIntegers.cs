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

            if (signed ? TryNativeBitOperation<nint>(method, args, out result) :
                TryNativeBitOperation<nuint>(method, args, out result))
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
                    result = signed ? (object)(method.Name == "get_MaxValue" ? nint.MaxValue : nint.MinValue) :
                        method.Name == "get_MaxValue" ? nuint.MaxValue : nuint.MinValue;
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
                nint high = nint.BigMul(NumberArgument<nint>(args[0]), NumberArgument<nint>(args[1]), out nint low);
                lower.Value = low;
                return high;
            }

            nuint unsignedHigh = nuint.BigMul(NumberArgument<nuint>(args[0]), NumberArgument<nuint>(args[1]), out nuint unsignedLow);
            lower.Value = unsignedLow;
            return unsignedHigh;
        }

        private static bool TryNativeBitOperation<T>(MethodReference method, object?[] args, out object? result)
            where T : struct, IBinaryInteger<T>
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
            var value = NumberArgument<T>(args[0]);
            result = method.Name switch
            {
                "LeadingZeroCount" => T.LeadingZeroCount(value),
                "TrailingZeroCount" => T.TrailingZeroCount(value),
                "PopCount" => T.PopCount(value),
                "RotateLeft" => T.RotateLeft(value, (int)args[1]!),
                "RotateRight" => T.RotateRight(value, (int)args[1]!),
                "Log2" => T.Log2(value),
                _ => T.IsPow2(value)
            };
            return true;
        }
    }
}
