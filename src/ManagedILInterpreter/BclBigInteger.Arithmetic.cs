using System.Numerics;
using System.Runtime.CompilerServices;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const long MaxBigIntegerBits = 8L * ManagedVm.MaxBlockBytes;
        private const long MaxBigIntegerWork = 4L * ManagedVm.MaxBlockBytes;

#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_BIGINT
        private static long BigIntegerBits(BigInteger value) => PortableBigInteger.GetBitLength(BigInteger.Abs(value));
#else
        private static long BigIntegerBits(BigInteger value) => BigInteger.Abs(value).GetBitLength();
#endif
        private static long BigIntegerBytes(long bits) => (bits + 7) / 8;
        private static long BigIntegerLimbs(long bits) => Math.Max(1, (bits + 31) / 32);

        private static void CheckBigIntegerSize(long bits)
        {
            if (bits < 0 || bits > MaxBigIntegerBits)
            {
                throw new VmLimitException("BigInteger exceeds the managed mod size limit.");
            }
        }

        private static void ChargeBigInteger(ManagedVm vm, long resultBits, long work)
        {
            CheckBigIntegerSize(resultBits);
            if (work < 0 || work > MaxBigIntegerWork)
            {
                throw new VmLimitException("BigInteger operation exceeds the managed mod work limit.");
            }

            while (work > 0)
            {
                int block = (int)Math.Min(work, ManagedVm.MaxBlockBytes);
                vm.ChargeBlock(block);
                work -= block;
            }
        }

        private static void ChargeBigIntegerValue(ManagedVm vm, BigInteger value)
        {
            long bits = BigIntegerBits(value);
            ChargeBigInteger(vm, bits, BigIntegerBytes(bits));
        }

        private static bool BigIntegerUnit(BigInteger value) => value.IsOne || value == BigInteger.MinusOne;

        private static long BigIntegerAddBits(BigInteger left, long leftBits, BigInteger right, long rightBits, bool subtract) =>
            Math.Max(leftBits, rightBits) + (!left.IsZero && !right.IsZero &&
                (subtract ? left.Sign != right.Sign : left.Sign == right.Sign) ? 1 : 0);

        private static long BigIntegerProductBits(BigInteger left, long leftBits, BigInteger right, long rightBits) =>
            left.IsZero || right.IsZero ? 0 : BigIntegerUnit(left) ? rightBits : BigIntegerUnit(right) ? leftBits : leftBits + rightBits;

        private static long BigIntegerDivisionWork(long leftBits, long rightBits) => leftBits < rightBits ? 0 :
            (BigIntegerLimbs(leftBits) - BigIntegerLimbs(rightBits) + 1) * BigIntegerLimbs(rightBits);

        // The work estimates cover host calls that cannot yield back to the interpreter.
        // Additive work is charged by byte traffic, and multiplication and division by limb pairs.
        private static void ChargeBigIntegerOperation(ManagedVm vm, string name, object?[] args)
        {
            if (args is not [BigInteger left, ..])
            {
                foreach (var arg in args)
                {
                    if (arg is BigInteger value) ChargeBigIntegerValue(vm, value);
                }
                return;
            }

            long leftBits = BigIntegerBits(left);
            CheckBigIntegerSize(leftBits);
            long work = BigIntegerBytes(leftBits);
            long resultBits = leftBits;

            if (args is [_, BigInteger right, ..])
            {
                long rightBits = BigIntegerBits(right);
                CheckBigIntegerSize(rightBits);
                work += BigIntegerBytes(rightBits);
                resultBits = Math.Max(leftBits, rightBits);
                switch (name)
                {
                    case "Add" or "op_Addition" or "op_CheckedAddition":
                        resultBits = BigIntegerAddBits(left, leftBits, right, rightBits, subtract: false);
                        break;
                    case "Subtract" or "op_Subtraction" or "op_CheckedSubtraction":
                        resultBits = BigIntegerAddBits(left, leftBits, right, rightBits, subtract: true);
                        break;
                    case "Multiply" or "op_Multiply" or "op_CheckedMultiply" or "MultiplyAddEstimate":
                        resultBits = BigIntegerProductBits(left, leftBits, right, rightBits);
                        if (!left.IsZero && !right.IsZero && !BigIntegerUnit(left) && !BigIntegerUnit(right))
                        {
                            work += BigIntegerLimbs(leftBits) * BigIntegerLimbs(rightBits);
                        }
                        break;
                    case "Divide" or "Remainder" or "DivRem" or "op_Division" or "op_CheckedDivision" or "op_Modulus":
                        work += right.IsZero ? 0 : BigIntegerDivisionWork(leftBits, rightBits);
                        break;
                    case "GreatestCommonDivisor":
                        if (!left.IsZero && !right.IsZero && left != right)
                        {
                            work += 2 * BigIntegerLimbs(leftBits) * BigIntegerLimbs(rightBits);
                        }
                        break;
                    case "op_BitwiseAnd" when left.Sign < 0 && right.Sign < 0:
                    case "op_ExclusiveOr" when left.Sign != right.Sign && !left.IsZero && !right.IsZero:
                        resultBits++;
                        break;
                }

                if (args is [_, _, BigInteger third])
                {
                    long thirdBits = BigIntegerBits(third);
                    CheckBigIntegerSize(thirdBits);
                    work += BigIntegerBytes(thirdBits);
                    resultBits = Math.Max(resultBits, thirdBits);
                    if (name == "MultiplyAddEstimate" && !third.IsZero && !left.IsZero && !right.IsZero &&
                        third.Sign == left.Sign * right.Sign)
                    {
                        resultBits++;
                    }
                }
            }
            else if (name == "op_OnesComplement" && left.Sign >= 0 ||
                name is "op_Increment" or "op_CheckedIncrement" && left.Sign >= 0 ||
                name is "op_Decrement" or "op_CheckedDecrement" && left.Sign <= 0)
            {
                resultBits++;
            }
            else if (!left.IsZero && args is [_, int shift] && shift != 0)
            {
                if ((name == "op_LeftShift" && shift > 0) ||
                    (name is "op_RightShift" or "op_UnsignedRightShift" && shift < 0))
                {
                    resultBits += Math.Abs((long)shift);
                }
                else if (name is "RotateLeft" or "RotateRight" || name == "op_UnsignedRightShift" && left.Sign < 0)
                {
                    // Rotations and logical shifts of a negative integer use the finite signed word width.
                    long signedWidth = ((leftBits + 32) / 32) * 32;
                    resultBits = name == "op_UnsignedRightShift" ? Math.Max(0, signedWidth - shift) : signedWidth;
                }
            }

            ChargeBigInteger(vm, resultBits, work + BigIntegerBytes(resultBits));
        }

        private static BigInteger BigIntegerPower(ManagedVm vm, BigInteger value, int exponent)
        {
#if NETSTANDARD2_0
            PortableArgumentGuard.Check(exponent, nameof(exponent), includeZero: false);
#else
            PortableHostGuards.ThrowIfNegative(exponent);
#endif
            long bits = BigIntegerBits(value);
            CheckBigIntegerSize(bits);
            if (exponent == 0) return BigInteger.One;
            if (value.IsZero) return BigInteger.Zero;
            if (BigIntegerUnit(value)) return value.Sign < 0 && (exponent & 1) != 0 ? BigInteger.MinusOne : BigInteger.One;
            if (exponent == 1) return value;

            long inputWork = BigIntegerBytes(bits);
            ChargeBigInteger(vm, bits, inputWork);
            if (BigInteger.Abs(value).IsPowerOfTwo)
            {
                long shift = (bits - 1) * exponent;
                ChargeBigInteger(vm, shift + 1, BigIntegerBytes(shift + 1));
                var one = value.Sign < 0 && (exponent & 1) != 0 ? BigInteger.MinusOne : BigInteger.One;
                return one << (int)shift;
            }

            long resultBits = bits * exponent;
            CheckBigIntegerSize(resultBits);
            long limbs = BigIntegerLimbs(resultBits);
            ChargeBigInteger(vm, resultBits, 2 * limbs * limbs + BigIntegerBytes(resultBits));
            return BigInteger.Pow(value, exponent);
        }

        private static BigInteger BigIntegerModularPower(ManagedVm vm, BigInteger value, BigInteger exponent, BigInteger modulus)
        {
#if NETSTANDARD2_0
            PortableArgumentGuard.Check(exponent.Sign, nameof(exponent), includeZero: false);
#else
            PortableHostGuards.ThrowIfNegative(exponent.Sign, nameof(exponent));
#endif
            if (modulus.IsZero) throw new DivideByZeroException();

            long valueBits = BigIntegerBits(value), exponentBits = BigIntegerBits(exponent), modulusBits = BigIntegerBits(modulus);
            CheckBigIntegerSize(valueBits);
            CheckBigIntegerSize(exponentBits);
            CheckBigIntegerSize(modulusBits);
            if (BigIntegerUnit(modulus)) return BigInteger.Zero;
            if (exponent.IsZero) return BigInteger.One;
            if (value.IsZero) return BigInteger.Zero;
            if (BigIntegerUnit(value)) return value.Sign < 0 && !exponent.IsEven ? BigInteger.MinusOne : BigInteger.One;

            long work = BigIntegerBytes(valueBits) + BigIntegerBytes(exponentBits) + BigIntegerBytes(modulusBits) +
                BigIntegerDivisionWork(valueBits, modulusBits);
            if (exponent.IsOne)
            {
                ChargeBigInteger(vm, modulusBits, work);
                return value % modulus;
            }

            long limbs = BigIntegerLimbs(modulusBits);
            // There can be a modular square and multiply per exponent bit.
            ChargeBigInteger(vm, modulusBits, work + 2 * exponentBits * limbs * limbs);
            return BigInteger.ModPow(value, exponent, modulus);
        }

        private sealed record BigIntegerCallShape(bool Public);

        private static readonly ConditionalWeakTable<MethodReference, BigIntegerCallShape> BigIntegerCalls = new();

        internal static bool IsBigIntegerPublicCall(MethodReference method) =>
            BigIntegerCalls.GetValue(method, static call => new BigIntegerCallShape(
                call.CallingConvention == MethodCallingConvention.Default && !call.ExplicitThis &&
                !call.HasGenericParameters && call is not MethodSpecification && IsBigIntegerType(call.DeclaringType) &&
                FrameworkTypeDefinition(call.DeclaringType) is { } definition && definition.Methods.Any(candidate =>
                    candidate.IsPublic && candidate.HasThis == call.HasThis && candidate.FullName == call.FullName &&
                    MatchesBigIntegerSignature(candidate.ReturnType, call.ReturnType) && candidate.Parameters.Count == call.Parameters.Count &&
                    candidate.Parameters.Select(p => p.ParameterType).Zip(call.Parameters, (expected, actual) =>
                        MatchesBigIntegerSignature(expected, actual.ParameterType)).All(match => match)))).Public;

        private static bool MatchesBigIntegerSignature(TypeReference expected, TypeReference actual)
        {
            if (expected.FullName == BigIntegerName) return IsBigIntegerType(actual);
            if (expected is ByReferenceType byRef && actual is ByReferenceType address)
            {
                return MatchesBigIntegerSignature(byRef.ElementType, address.ElementType);
            }
            if (expected is GenericInstanceType generic && actual is GenericInstanceType closed)
            {
                return Matches(generic.ElementType, closed.ElementType) && generic.GenericArguments.Count == closed.GenericArguments.Count &&
                    generic.GenericArguments.Zip(closed.GenericArguments).All(pair => MatchesBigIntegerSignature(pair.First, pair.Second));
            }
            return Matches(expected, actual);
        }

        private static bool TryBigIntegerArithmetic(ManagedVm vm, MethodReference method, object? target, object?[] args,
            bool construct, out object? result)
        {
            result = null;
            if (method.Parameters.Count != args.Length)
            {
                return false;
            }

            if (!IsBigIntegerType(method.DeclaringType))
            {
                return target is BigInteger boxed && TryBigIntegerComparisonInterface(vm, method, boxed, args, out result);
            }
            if (method is GenericInstanceMethod)
            {
                return TryDirectNumberCreation(vm, method, args, out result);
            }
            if (!IsBigIntegerPublicCall(method))
            {
                return false;
            }

            if (method.Name == ".ctor" && args is [var input] && (construct || target is VmReference))
            {
                // The byte array and span overloads use the binary/text binding.
                result = input switch
                {
                    int x => new BigInteger(x),
                    uint x => new BigInteger(x),
                    long x => new BigInteger(x),
                    ulong x => new BigInteger(x),
                    float x => new BigInteger(x),
                    double x => new BigInteger(x),
                    decimal x => new BigInteger(x),
                    _ => null
                };
                if (result == null) return false;
                if (!construct)
                {
                    ((VmReference)target!).Value = result;
                    result = null;
                }
                return true;
            }

            if (method.HasThis)
            {
                if ((target is VmReference slot ? slot.Value : target) is not BigInteger value) return false;
                result = BigIntegerInstanceArithmetic(vm, method, value, args);
                return result != null;
            }

            result = BigIntegerStaticArithmetic(vm, method, args);
            if (result is BigInteger number) CheckBigIntegerSize(BigIntegerBits(number));
            return result != null;
        }

        private static bool TryBigIntegerComparisonInterface(ManagedVm vm, MethodReference method, BigInteger value, object?[] args,
            out object? result)
        {
            result = null;
            if (!method.HasThis || method.ExplicitThis || method.CallingConvention != MethodCallingConvention.Default ||
                method.HasGenericParameters || method is MethodSpecification || args is not [var other] ||
                method.Parameters is not [{ ParameterType: var parameter }])
            {
                return false;
            }

            if (method.Name == "CompareTo" && CapabilityType(method.ReturnType, "System.Int32") &&
                ((CapabilityType(parameter, "System.Object") && CapabilityType(method.DeclaringType, "System.IComparable")) ||
                 (IsBigIntegerType(parameter) && IsFrameworkGeneric(method.DeclaringType, "System.IComparable`1", parameter))))
            {
                ChargeBigIntegerValue(vm, value);
                if (other is BigInteger right) ChargeBigIntegerValue(vm, right);
                result = value.CompareTo(other);
                return true;
            }
            if (method.Name == "Equals" && CapabilityType(method.ReturnType, "System.Boolean") && IsBigIntegerType(parameter) &&
                IsFrameworkGeneric(method.DeclaringType, "System.IEquatable`1", parameter))
            {
                ChargeBigIntegerValue(vm, value);
                if (other is BigInteger right) ChargeBigIntegerValue(vm, right);
                result = value.Equals(other);
                return true;
            }
            return false;
        }

        private static object? BigIntegerInstanceArithmetic(ManagedVm vm, MethodReference method, BigInteger value, object?[] args)
        {
            switch (method.Name)
            {
                case "get_IsEven": return value.IsEven;
                case "get_IsOne": return value.IsOne;
                case "get_IsZero": return value.IsZero;
                case "get_Sign": return value.Sign;
                case "GetBitLength":
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_BIGINT
                    ChargeBigIntegerValue(vm, value);
                    return PortableBigInteger.GetBitLength(value);
#else
                    return value.GetBitLength();
#endif
                case "get_IsPowerOfTwo":
                    ChargeBigIntegerValue(vm, value);
                    return value.IsPowerOfTwo;
                case "GetHashCode":
                    ChargeBigIntegerValue(vm, value);
                    return value.GetHashCode();
                case "Equals" or "CompareTo":
                    ChargeBigIntegerValue(vm, value);
                    if (args[0] is BigInteger other) ChargeBigIntegerValue(vm, other);
                    bool compare = method.Name == "CompareTo";
                    return method.Parameters[0].ParameterType.MetadataType switch
                    {
                        MetadataType.Int64 => compare ? (object)value.CompareTo((long)args[0]!) : value.Equals((long)args[0]!),
                        MetadataType.UInt64 => compare ? (object)value.CompareTo((ulong)args[0]!) : value.Equals((ulong)args[0]!),
                        _ => compare ? (object)value.CompareTo(args[0]) : value.Equals(args[0])
                    };
                default: return null;
            }
        }

        private static object? BigIntegerStaticArithmetic(ManagedVm vm, MethodReference method, object?[] args)
        {
            var name = method.Name;
            if (name is "op_Explicit" or "op_Implicit")
            {
                return BigIntegerConversion(vm, method, args[0]);
            }
            if (name == "Pow" && args is [BigInteger basis, int power])
            {
                return BigIntegerPower(vm, basis, power);
            }
            if (name == "ModPow" && args is [BigInteger value, BigInteger exponent, BigInteger modulus])
            {
                return BigIntegerModularPower(vm, value, exponent, modulus);
            }
            if (name is "Parse" or "TryParse") return null;

            ChargeBigIntegerOperation(vm, name, args);
            if (method.ReturnType.MetadataType == MetadataType.Boolean && args is [var left, var right] &&
                TryBigIntegerComparison(left, right, out int order))
            {
                return name switch
                {
                    "op_Equality" => order == 0,
                    "op_Inequality" => order != 0,
                    "op_LessThan" => order < 0,
                    "op_LessThanOrEqual" => order <= 0,
                    "op_GreaterThan" => order > 0,
                    "op_GreaterThanOrEqual" => order >= 0,
                    _ => null
                };
            }

            return (name, args) switch
            {
                ("get_Zero", []) => BigInteger.Zero,
                ("get_One", []) => BigInteger.One,
                ("get_MinusOne", []) => BigInteger.MinusOne,
                ("Abs", [BigInteger x]) => BigInteger.Abs(x),
                ("Negate" or "op_UnaryNegation", [BigInteger x]) => -x,
                ("op_UnaryPlus", [BigInteger x]) => x,
                ("op_OnesComplement", [BigInteger x]) => ~x,
                ("op_Increment", [BigInteger x]) => ++x,
                ("op_Decrement", [BigInteger x]) => --x,
                ("IsEvenInteger", [BigInteger x]) => x.IsEven,
                ("IsOddInteger", [BigInteger x]) => !x.IsEven,
                ("IsNegative", [BigInteger x]) => x.Sign < 0,
                ("IsPositive", [BigInteger x]) => x.Sign >= 0,
                ("IsPow2", [BigInteger x]) => x.IsPowerOfTwo,
                ("Log", [BigInteger x]) => BigInteger.Log(x),
                ("Log", [BigInteger x, double logBase]) => BigInteger.Log(x, logBase),
                ("Log10", [BigInteger x]) => BigInteger.Log10(x),
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_BIGINT
                ("Log2", [BigInteger x]) => PortableBigInteger.Log2(x),
                ("LeadingZeroCount", [BigInteger x]) => PortableBigInteger.LeadingZeroCount(x),
                ("PopCount", [BigInteger x]) => PortableBigInteger.PopCount(x),
                ("TrailingZeroCount", [BigInteger x]) => PortableBigInteger.TrailingZeroCount(x),
#else
                ("Log2", [BigInteger x]) => BigInteger.Log2(x),
                ("LeadingZeroCount", [BigInteger x]) => BigInteger.LeadingZeroCount(x),
                ("PopCount", [BigInteger x]) => BigInteger.PopCount(x),
                ("TrailingZeroCount", [BigInteger x]) => BigInteger.TrailingZeroCount(x),
#endif
                ("Add" or "op_Addition", [BigInteger a, BigInteger b]) => a + b,
                ("Subtract" or "op_Subtraction", [BigInteger a, BigInteger b]) => a - b,
                ("Multiply" or "op_Multiply", [BigInteger a, BigInteger b]) => a * b,
                ("Divide" or "op_Division", [BigInteger a, BigInteger b]) => a / b,
                ("Remainder" or "op_Modulus", [BigInteger a, BigInteger b]) => a % b,
                ("DivRem", [BigInteger a, BigInteger b]) => NumericPair(vm, method.ReturnType, PortableBigInteger.DivRem(a, b)),
                ("DivRem", [BigInteger a, BigInteger b, VmReference or null]) => BigIntegerDivRem(a, b, (VmReference?)args[2]),
                ("GreatestCommonDivisor", [BigInteger a, BigInteger b]) => BigInteger.GreatestCommonDivisor(a, b),
                ("op_BitwiseAnd", [BigInteger a, BigInteger b]) => a & b,
                ("op_BitwiseOr", [BigInteger a, BigInteger b]) => a | b,
                ("op_ExclusiveOr", [BigInteger a, BigInteger b]) => a ^ b,
                ("op_LeftShift", [BigInteger x, int count]) => x.IsZero ? x : x << count,
                ("op_RightShift", [BigInteger x, int count]) => x.IsZero ? x : x >> count,
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_BIGINT
                ("op_UnsignedRightShift", [BigInteger x, int count]) => PortableBigInteger.UnsignedShift(x, count),
                ("RotateLeft", [BigInteger x, int count]) => PortableBigInteger.Rotate(x, count, right: false),
                ("RotateRight", [BigInteger x, int count]) => PortableBigInteger.Rotate(x, count, right: true),
#else
                ("op_UnsignedRightShift", [BigInteger x, int count]) => x.IsZero ? x : x >>> count,
                ("RotateLeft", [BigInteger x, int count]) => BigInteger.RotateLeft(x, count),
                ("RotateRight", [BigInteger x, int count]) => BigInteger.RotateRight(x, count),
#endif
                ("Compare", [BigInteger a, BigInteger b]) => BigInteger.Compare(a, b),
                ("CopySign", [BigInteger x, BigInteger sign]) => PortableBigInteger.CopySign(x, sign),
                ("Min", [BigInteger a, BigInteger b]) => BigInteger.Min(a, b),
                ("Max", [BigInteger a, BigInteger b]) => BigInteger.Max(a, b),
                ("MinMagnitude", [BigInteger a, BigInteger b]) => PortableBigInteger.Magnitude(a, b, maximum: false),
                ("MaxMagnitude", [BigInteger a, BigInteger b]) => PortableBigInteger.Magnitude(a, b, maximum: true),
                ("Clamp", [BigInteger x, BigInteger min, BigInteger max]) => ClampBigInteger(x, min, max),
                _ => null
            };
        }

        private static BigInteger ClampBigInteger(BigInteger value, BigInteger min, BigInteger max)
        {
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_BIGINT
            if (min > max) throw new ArgumentException($"{min} cannot be greater than {max}.");
            return BigInteger.Min(max, BigInteger.Max(min, value));
#else
            return BigInteger.Clamp(value, min, max);
#endif
        }

        private static bool TryBigIntegerComparison(object? left, object? right, out int result)
        {
            switch (left, right)
            {
                case (BigInteger a, BigInteger b): result = a.CompareTo(b); return true;
                case (BigInteger a, long b): result = a.CompareTo(b); return true;
                case (BigInteger a, ulong b): result = a.CompareTo(b); return true;
                case (long a, BigInteger b): result = -b.CompareTo(a); return true;
                case (ulong a, BigInteger b): result = -b.CompareTo(a); return true;
                default: result = 0; return false;
            }
        }

        private static BigInteger BigIntegerDivRem(BigInteger left, BigInteger right, VmReference? remainder)
        {
            var quotient = BigInteger.DivRem(left, right, out var value);
            (remainder ?? throw new NullReferenceException()).Value = value;
            return quotient;
        }

        private static object? BigIntegerConversion(ManagedVm vm, MethodReference method, object? source)
        {
            if (source is BigInteger value)
            {
                ChargeBigIntegerValue(vm, value);
                return NumericScalar(method.ReturnType) switch
                {
                    "System.Byte" => (byte)value,
                    "System.SByte" => (sbyte)value,
                    "System.Char" => (char)(ushort)value,
                    "System.Int16" => (short)value,
                    "System.UInt16" => (ushort)value,
                    "System.Int32" => (int)value,
                    "System.UInt32" => (uint)value,
                    "System.Int64" => (long)value,
                    "System.UInt64" => (ulong)value,
#if NETSTANDARD2_0
                    "System.Int128" => PortableInt128.Checked(value),
                    "System.UInt128" => PortableUInt128.Checked(value),
                    "System.IntPtr" => IntPtr.Size == 4 ? new IntPtr((int)value) : new IntPtr((long)value),
                    "System.UIntPtr" => UIntPtr.Size == 4 ? new UIntPtr((uint)value) : new UIntPtr((ulong)value),
                    "System.Half" => (PortableHalf)(double)value,
#else
                    "System.Int128" => (Int128)value,
                    "System.UInt128" => (UInt128)value,
                    "System.IntPtr" => (nint)value,
                    "System.UIntPtr" => (nuint)value,
                    "System.Half" => (Half)value,
#endif
                    "System.Single" => (float)value,
                    "System.Double" => (double)value,
                    "System.Decimal" => (decimal)value,
                    _ => null
                };
            }

            return source switch
            {
                byte item => (BigInteger)item,
                sbyte item => (BigInteger)item,
                char item => (BigInteger)item,
                short item => (BigInteger)item,
                ushort item => (BigInteger)item,
                int item => (BigInteger)item,
                uint item => (BigInteger)item,
                long item => (BigInteger)item,
                ulong item => (BigInteger)item,
#if NETSTANDARD2_0
                PortableInt128 item => item.Value,
                PortableUInt128 item => item.Value,
                nint item => new BigInteger((long)item),
                nuint item => new BigInteger((ulong)item),
                PortableHalf item => new BigInteger((double)item),
#else
                Int128 item => (BigInteger)item,
                UInt128 item => (BigInteger)item,
                nint item => (BigInteger)item,
                nuint item => (BigInteger)item,
                Half item => (BigInteger)item,
#endif
                float item => (BigInteger)item,
                double item => (BigInteger)item,
                decimal item => (BigInteger)item,
                _ => null
            };
        }
    }
}
