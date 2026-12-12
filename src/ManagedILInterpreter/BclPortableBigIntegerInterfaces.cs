using System.Numerics;
using Mono.Cecil;

namespace ManagedILInterpreter;

internal static partial class ManagedBcl
{
    private static object? PortableBigIntegerInterface(ManagedVm vm, string contract, MethodReference method, object?[] args)
    {
        BigInteger Arg(int index) => NumberArgument<BigInteger>(args[index]);
        return (contract, method.Name) switch
        {
            ("IAdditionOperators`3", "op_Addition" or "op_CheckedAddition") => Arg(0) + Arg(1),
            ("ISubtractionOperators`3", "op_Subtraction" or "op_CheckedSubtraction") => Arg(0) - Arg(1),
            ("IMultiplyOperators`3", "op_Multiply" or "op_CheckedMultiply") => Arg(0) * Arg(1),
            ("IDivisionOperators`3", "op_Division" or "op_CheckedDivision") => Arg(0) / Arg(1),
            ("IModulusOperators`3", "op_Modulus") => Arg(0) % Arg(1),
            ("IUnaryPlusOperators`2", "op_UnaryPlus") => Arg(0),
            ("IUnaryNegationOperators`2", "op_UnaryNegation" or "op_CheckedUnaryNegation") => -Arg(0),
            ("IIncrementOperators`1", "op_Increment" or "op_CheckedIncrement") => Arg(0) + BigInteger.One,
            ("IDecrementOperators`1", "op_Decrement" or "op_CheckedDecrement") => Arg(0) - BigInteger.One,
            ("IEqualityOperators`3", "op_Equality") => Arg(0) == Arg(1),
            ("IEqualityOperators`3", "op_Inequality") => Arg(0) != Arg(1),
            ("IComparisonOperators`3", "op_LessThan") => Arg(0) < Arg(1),
            ("IComparisonOperators`3", "op_LessThanOrEqual") => Arg(0) <= Arg(1),
            ("IComparisonOperators`3", "op_GreaterThan") => Arg(0) > Arg(1),
            ("IComparisonOperators`3", "op_GreaterThanOrEqual") => Arg(0) >= Arg(1),
            ("IAdditiveIdentity`2", "get_AdditiveIdentity") or ("INumberBase`1", "get_Zero") => BigInteger.Zero,
            ("IMultiplicativeIdentity`2", "get_MultiplicativeIdentity") or ("INumberBase`1", "get_One") => BigInteger.One,
            ("INumber`1", "Clamp" or "ClampNative") => ClampBigInteger(Arg(0), Arg(1), Arg(2)),
            ("INumber`1", "CopySign") => PortableBigInteger.CopySign(Arg(0), Arg(1)),
            ("INumber`1", "Max" or "MaxNative" or "MaxNumber") => BigInteger.Max(Arg(0), Arg(1)),
            ("INumber`1", "Min" or "MinNative" or "MinNumber") => BigInteger.Min(Arg(0), Arg(1)),
            ("INumber`1", "Sign") => Arg(0).Sign,
            ("INumberBase`1", "get_Radix") => 2,
            ("INumberBase`1", "Abs") => BigInteger.Abs(Arg(0)),
            ("INumberBase`1", "IsCanonical" or "IsFinite" or "IsInteger" or "IsRealNumber") => true,
            ("INumberBase`1", "IsComplexNumber" or "IsImaginaryNumber" or "IsInfinity" or "IsNaN" or
                "IsNegativeInfinity" or "IsPositiveInfinity" or "IsSubnormal") => false,
            ("INumberBase`1", "IsEvenInteger") => Arg(0).IsEven,
            ("INumberBase`1", "IsOddInteger") => !Arg(0).IsEven,
            ("INumberBase`1", "IsNegative") => Arg(0).Sign < 0,
            ("INumberBase`1", "IsPositive") => Arg(0).Sign >= 0,
            ("INumberBase`1", "IsNormal") => !Arg(0).IsZero,
            ("INumberBase`1", "IsZero") => Arg(0).IsZero,
            ("INumberBase`1", "MaxMagnitude" or "MaxMagnitudeNumber") => PortableBigInteger.Magnitude(Arg(0), Arg(1), true),
            ("INumberBase`1", "MinMagnitude" or "MinMagnitudeNumber") => PortableBigInteger.Magnitude(Arg(0), Arg(1), false),
            ("INumberBase`1", "MultiplyAddEstimate") => Arg(0) * Arg(1) + Arg(2),
            ("ISignedNumber`1", "get_NegativeOne") or ("IBinaryNumber`1", "get_AllBitsSet") => BigInteger.MinusOne,
            ("IBinaryNumber`1", "IsPow2") => Arg(0).IsPowerOfTwo,
            ("IBinaryNumber`1", "Log2") => PortableBigInteger.Log2(Arg(0)),
            ("IBitwiseOperators`3", "op_BitwiseAnd") => Arg(0) & Arg(1),
            ("IBitwiseOperators`3", "op_BitwiseOr") => Arg(0) | Arg(1),
            ("IBitwiseOperators`3", "op_ExclusiveOr") => Arg(0) ^ Arg(1),
            ("IBitwiseOperators`3", "op_OnesComplement") => ~Arg(0),
            ("IShiftOperators`3", "op_LeftShift") => Arg(0) << (int)args[1]!,
            ("IShiftOperators`3", "op_RightShift") => Arg(0) >> (int)args[1]!,
            ("IShiftOperators`3", "op_UnsignedRightShift") => PortableBigInteger.UnsignedShift(Arg(0), (int)args[1]!),
            ("IBinaryInteger`1", "DivRem") => NumericPair(vm, method.ReturnType, PortableBigInteger.DivRem(Arg(0), Arg(1))),
            ("IBinaryInteger`1", "LeadingZeroCount") => PortableBigInteger.LeadingZeroCount(Arg(0)),
            ("IBinaryInteger`1", "TrailingZeroCount") => PortableBigInteger.TrailingZeroCount(Arg(0)),
            ("IBinaryInteger`1", "PopCount") => PortableBigInteger.PopCount(Arg(0)),
            ("IBinaryInteger`1", "RotateLeft") => PortableBigInteger.Rotate(Arg(0), (int)args[1]!, right: false),
            ("IBinaryInteger`1", "RotateRight") => PortableBigInteger.Rotate(Arg(0), (int)args[1]!, right: true),
            ("INumberBase`1", "CreateChecked" or "CreateSaturating" or "CreateTruncating") =>
                CreatePortableBigInteger(vm, method, args[0]),
            ("IParsable`1" or "ISpanParsable`1" or "IUtf8SpanParsable`1" or "INumberBase`1", "Parse" or "TryParse") =>
                ParsePortableBigInteger(vm, contract, method, args),
            ("IBinaryInteger`1", "ReadBigEndian" or "ReadLittleEndian" or "TryReadBigEndian" or "TryReadLittleEndian") =>
                ReadPortableBigInteger(vm, method, args),
            _ => null
        };
    }

    private static object? CreatePortableBigInteger(ManagedVm vm, MethodReference method, object? value)
    {
        if (method is not GenericInstanceMethod { GenericArguments.Count: 1 } generic)
            return null;
        var source = generic.GenericArguments[0];
        if (vm.FindGuestType(source) != null)
            return CreateNumberFromGuest(vm, method, source, value);

        if (NumericScalar(source) == null) return null;
        if (value is BigInteger existing)
        {
            ChargeBigIntegerValue(vm, existing);
            return existing;
        }
        if (method.Name != "CreateChecked" && value switch
        {
            double n => double.IsNaN(n),
            float n => float.IsNaN(n),
            Half n => Half.IsNaN(n),
            _ => false
        }) return BigInteger.Zero;
        return BigIntegerConversion(vm, method, value);
    }

    private static object ParsePortableBigInteger(ManagedVm vm, string contract, MethodReference method, object?[] args)
    {
        bool hasStyles = contract == "INumberBase`1";
        System.Globalization.NumberStyles? styles = hasStyles ? (System.Globalization.NumberStyles)(int)args[1]! : null;
        bool attempt = method.Name == "TryParse";
        var provider = NumberFormatProvider(vm, method.Module, args[hasStyles ? 2 : 1]);
        return BigIntegerParseValue(vm, method.Parameters[0].ParameterType, args[0], styles, provider, attempt,
            attempt ? (VmReference?)args[^1] : null);
    }

    private static object ReadPortableBigInteger(ManagedVm vm, MethodReference method, object?[] args)
    {
        bool big = method.Name is "ReadBigEndian" or "TryReadBigEndian";
        ReadOnlySpan<byte> source;
        bool sourceUnsigned;
        bool attempt = false;
        if (method.Parameters[0].ParameterType is ArrayType)
        {
            var bytes = (byte[]?)args[0];
            source = args.Length == 3 ? bytes.AsSpan((int)args[1]!) : bytes.AsSpan();
            sourceUnsigned = (bool)args[^1]!;
            ChargeBigInteger(vm, 8L * source.Length, source.Length);
        }
        else
        {
            if (args[0] is not BclSpan { ReadOnly: true, Element.MetadataType: MetadataType.Byte } span ||
                !Matches(span.Type, method.Parameters[0].ParameterType))
                throw new VmFaultException("Expected a matching byte span for a binary integer interface call.");
            ChargeBigInteger(vm, 8L * span.Length, span.Length);
            source = SpanInput<byte>(vm, span);
            sourceUnsigned = (bool)args[1]!;
            attempt = args.Length == 3;
        }
        var value = PortableBigInteger.Read(source, sourceUnsigned, big);
        if (!attempt) return value;
        (args[2] as VmReference ?? throw new NullReferenceException()).Value = value;
        return true;
    }

    private static object? PortableBigIntegerInstance(ManagedVm vm, MethodReference method, BigInteger value, object?[] args)
    {
        ChargeBigIntegerValue(vm, value);
        bool intResult = CapabilityType(method.ReturnType, "System.Int32");
        if (intResult && args.Length == 0)
        {
            return method.Name switch
            {
                "GetByteCount" => PortableBigInteger.GenericByteCount(value),
                "GetShortestBitLength" => checked((int)PortableBigInteger.GetBitLength(value) + (value.Sign < 0 ? 1 : 0)),
                _ => null
            };
        }
        bool tryWrite = method.Name is "TryWriteBigEndian" or "TryWriteLittleEndian";
        bool big = method.Name is "TryWriteBigEndian" or "WriteBigEndian";
        if (!tryWrite && (!intResult || method.Name is not ("WriteBigEndian" or "WriteLittleEndian")) ||
            tryWrite && !CapabilityType(method.ReturnType, "System.Boolean") || args.Length is < 1 or > 2)
            return null;

        var destination = method.Parameters[0].ParameterType;
        if (!tryWrite && destination is ArrayType { IsVector: true } bytes && CapabilityType(bytes.ElementType, "System.Byte"))
        {
            if (args.Length == 2 && !CapabilityType(method.Parameters[1].ParameterType, "System.Int32"))
                return null;
            var array = (byte[]?)args[0];
            Span<byte> area = args.Length == 2 ? array.AsSpan((int)args[1]!) : array.AsSpan();
            if (!PortableBigInteger.TryWriteGeneric(value, area, big, out int count))
                throw new ArgumentException("Destination is too short.", "destination");
            return count;
        }
        if (args[0] is not BclSpan { ReadOnly: false } span || !CapabilityType(span.Element, "System.Byte") ||
            !Matches(span.Type, destination) || tryWrite != (args.Length == 2) ||
            tryWrite && (method.Parameters[1].ParameterType is not ByReferenceType countType ||
                !CapabilityType(countType.ElementType, "System.Int32") || args[1] is not (VmReference or null)))
            return null;

        int length = Math.Min(span.Length, PortableBigInteger.GenericByteCount(value));
        Span<byte> buffer = length <= 256 ? stackalloc byte[length] : new byte[length];
        bool success = PortableBigInteger.TryWriteGeneric(value, buffer, big, out int written);
        if (!success && !tryWrite) throw new ArgumentException("Destination is too short.", "destination");
        for (int i = 0; i < written; i++)
        {
            vm.Tick();
            span.Address(vm, i).Value = buffer[i];
        }
        if (tryWrite)
        {
            ((VmReference?)args[1] ?? throw new NullReferenceException()).Value = written;
            return success;
        }
        return written;
    }
}
