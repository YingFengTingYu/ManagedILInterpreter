using System.Globalization;
using System.Numerics;
using Mono.Cecil;

namespace ManagedILInterpreter;

internal static partial class ManagedBcl
{
    private static object? PortableSignedIntegerInterface(ManagedVm vm, string contract, MethodReference method, object?[] args)
    {
        PortableInt128 Arg(int index) => NumberArgument<PortableInt128>(args[index]);
        PortableInt128 Step(PortableInt128 value) => method.Name switch
        {
            "op_Increment" => unchecked(++value),
            "op_CheckedIncrement" => checked(++value),
            "op_Decrement" => unchecked(--value),
            _ => checked(--value)
        };
        return (contract, method.Name) switch
        {
            ("IAdditionOperators`3", "op_Addition") => unchecked(Arg(0) + Arg(1)),
            ("IAdditionOperators`3", "op_CheckedAddition") => checked(Arg(0) + Arg(1)),
            ("ISubtractionOperators`3", "op_Subtraction") => unchecked(Arg(0) - Arg(1)),
            ("ISubtractionOperators`3", "op_CheckedSubtraction") => checked(Arg(0) - Arg(1)),
            ("IMultiplyOperators`3", "op_Multiply") => unchecked(Arg(0) * Arg(1)),
            ("IMultiplyOperators`3", "op_CheckedMultiply") => checked(Arg(0) * Arg(1)),
            ("IDivisionOperators`3", "op_Division") => unchecked(Arg(0) / Arg(1)),
            ("IDivisionOperators`3", "op_CheckedDivision") => checked(Arg(0) / Arg(1)),
            ("IModulusOperators`3", "op_Modulus") => Arg(0) % Arg(1),
            ("IUnaryPlusOperators`2", "op_UnaryPlus") => +Arg(0),
            ("IUnaryNegationOperators`2", "op_UnaryNegation") => unchecked(-Arg(0)),
            ("IUnaryNegationOperators`2", "op_CheckedUnaryNegation") => checked(-Arg(0)),
            ("IIncrementOperators`1", "op_Increment" or "op_CheckedIncrement") => Step(Arg(0)),
            ("IDecrementOperators`1", "op_Decrement" or "op_CheckedDecrement") => Step(Arg(0)),
            ("IEqualityOperators`3", "op_Equality") => Arg(0) == Arg(1),
            ("IEqualityOperators`3", "op_Inequality") => Arg(0) != Arg(1),
            ("IComparisonOperators`3", "op_LessThan") => Arg(0) < Arg(1),
            ("IComparisonOperators`3", "op_LessThanOrEqual") => Arg(0) <= Arg(1),
            ("IComparisonOperators`3", "op_GreaterThan") => Arg(0) > Arg(1),
            ("IComparisonOperators`3", "op_GreaterThanOrEqual") => Arg(0) >= Arg(1),
            ("IAdditiveIdentity`2", "get_AdditiveIdentity") => PortableInt128.Zero,
            ("IMultiplicativeIdentity`2", "get_MultiplicativeIdentity") => PortableInt128.One,
            ("INumber`1", "Clamp") => PortableInt128.Clamp(Arg(0), Arg(1), Arg(2)),
            ("INumber`1", "ClampNative") => PortableInt128.Clamp(Arg(0), Arg(1), Arg(2)),
            ("INumber`1", "CopySign") => PortableInt128.CopySign(Arg(0), Arg(1)),
            ("INumber`1", "Max") => PortableInt128.Max(Arg(0), Arg(1)),
            ("INumber`1", "MaxNative") => PortableInt128.Max(Arg(0), Arg(1)),
            ("INumber`1", "MaxNumber") => PortableInt128.Max(Arg(0), Arg(1)),
            ("INumber`1", "Min") => PortableInt128.Min(Arg(0), Arg(1)),
            ("INumber`1", "MinNative") => PortableInt128.Min(Arg(0), Arg(1)),
            ("INumber`1", "MinNumber") => PortableInt128.Min(Arg(0), Arg(1)),
            ("INumber`1", "Sign") => PortableInt128.Sign(Arg(0)),
            ("INumberBase`1", "get_Zero") => PortableInt128.Zero,
            ("INumberBase`1", "get_One") => PortableInt128.One,
            ("INumberBase`1", "get_Radix") => 2,
            ("INumberBase`1", "Abs") => PortableInt128.Abs(Arg(0)),
            ("INumberBase`1", "IsCanonical") => true,
            ("INumberBase`1", "IsComplexNumber") => false,
            ("INumberBase`1", "IsEvenInteger") => PortableInt128.IsEvenInteger(Arg(0)),
            ("INumberBase`1", "IsFinite") => true,
            ("INumberBase`1", "IsImaginaryNumber") => false,
            ("INumberBase`1", "IsInfinity") => false,
            ("INumberBase`1", "IsInteger") => true,
            ("INumberBase`1", "IsNaN") => false,
            ("INumberBase`1", "IsNegative") => PortableInt128.IsNegative(Arg(0)),
            ("INumberBase`1", "IsNegativeInfinity") => false,
            ("INumberBase`1", "IsNormal") => Arg(0) != PortableInt128.Zero,
            ("INumberBase`1", "IsOddInteger") => PortableInt128.IsOddInteger(Arg(0)),
            ("INumberBase`1", "IsPositive") => PortableInt128.IsPositive(Arg(0)),
            ("INumberBase`1", "IsPositiveInfinity") => false,
            ("INumberBase`1", "IsRealNumber") => true,
            ("INumberBase`1", "IsSubnormal") => false,
            ("INumberBase`1", "IsZero") => Arg(0) == PortableInt128.Zero,
            ("INumberBase`1", "MaxMagnitude") => PortableInt128.MaxMagnitude(Arg(0), Arg(1)),
            ("INumberBase`1", "MaxMagnitudeNumber") => PortableInt128.MaxMagnitude(Arg(0), Arg(1)),
            ("INumberBase`1", "MinMagnitude") => PortableInt128.MinMagnitude(Arg(0), Arg(1)),
            ("INumberBase`1", "MinMagnitudeNumber") => PortableInt128.MinMagnitude(Arg(0), Arg(1)),
            ("INumberBase`1", "MultiplyAddEstimate") => unchecked(Arg(0) * Arg(1) + Arg(2)),
            ("ISignedNumber`1", "get_NegativeOne") => PortableInt128.NegativeOne,
            ("IMinMaxValue`1", "get_MinValue") => PortableInt128.MinValue,
            ("IMinMaxValue`1", "get_MaxValue") => PortableInt128.MaxValue,
            ("IBinaryNumber`1", "get_AllBitsSet") => ~PortableInt128.Zero,
            ("IBinaryNumber`1", "IsPow2") => PortableInt128.IsPow2(Arg(0)),
            ("IBinaryNumber`1", "Log2") => PortableInt128.Log2(Arg(0)),
            ("IBitwiseOperators`3", "op_BitwiseAnd") => Arg(0) & Arg(1),
            ("IBitwiseOperators`3", "op_BitwiseOr") => Arg(0) | Arg(1),
            ("IBitwiseOperators`3", "op_ExclusiveOr") => Arg(0) ^ Arg(1),
            ("IBitwiseOperators`3", "op_OnesComplement") => ~Arg(0),
            ("IShiftOperators`3", "op_LeftShift") => Arg(0) << (int)args[1]!,
            ("IShiftOperators`3", "op_RightShift") => Arg(0) >> (int)args[1]!,
            ("IShiftOperators`3", "op_UnsignedRightShift") => Arg(0) >>> (int)args[1]!,
            ("IBinaryInteger`1", "DivRem") => NumericPair(vm, method.ReturnType, PortableInt128.DivRem(Arg(0), Arg(1))),
            ("IBinaryInteger`1", "LeadingZeroCount") => PortableInt128.LeadingZeroCount(Arg(0)),
            ("IBinaryInteger`1", "TrailingZeroCount") => PortableInt128.TrailingZeroCount(Arg(0)),
            ("IBinaryInteger`1", "PopCount") => PortableInt128.PopCount(Arg(0)),
            ("IBinaryInteger`1", "RotateLeft") => PortableInt128.RotateLeft(Arg(0), (int)args[1]!),
            ("IBinaryInteger`1", "RotateRight") => PortableInt128.RotateRight(Arg(0), (int)args[1]!),
            ("IBinaryInteger`1", "ReadBigEndian" or "ReadLittleEndian" or "TryReadBigEndian" or "TryReadLittleEndian") =>
                ReadPortableWideInteger(vm, method, args, signed: true),
            ("INumberBase`1", "CreateChecked" or "CreateSaturating" or "CreateTruncating") =>
                CreatePortableWideInteger(vm, method, args[0], signed: true),
            ("IParsable`1" or "ISpanParsable`1" or "IUtf8SpanParsable`1" or "INumberBase`1", "Parse" or "TryParse") =>
                ParsePortableWideInteger(vm, contract, method, args, signed: true),
            _ => null
        };
    }

    private static object? PortableUnsignedIntegerInterface(ManagedVm vm, string contract, MethodReference method, object?[] args)
    {
        PortableUInt128 Arg(int index) => NumberArgument<PortableUInt128>(args[index]);
        PortableUInt128 Step(PortableUInt128 value) => method.Name switch
        {
            "op_Increment" => unchecked(++value),
            "op_CheckedIncrement" => checked(++value),
            "op_Decrement" => unchecked(--value),
            _ => checked(--value)
        };
        return (contract, method.Name) switch
        {
            ("IAdditionOperators`3", "op_Addition") => unchecked(Arg(0) + Arg(1)),
            ("IAdditionOperators`3", "op_CheckedAddition") => checked(Arg(0) + Arg(1)),
            ("ISubtractionOperators`3", "op_Subtraction") => unchecked(Arg(0) - Arg(1)),
            ("ISubtractionOperators`3", "op_CheckedSubtraction") => checked(Arg(0) - Arg(1)),
            ("IMultiplyOperators`3", "op_Multiply") => unchecked(Arg(0) * Arg(1)),
            ("IMultiplyOperators`3", "op_CheckedMultiply") => checked(Arg(0) * Arg(1)),
            ("IDivisionOperators`3", "op_Division") => unchecked(Arg(0) / Arg(1)),
            ("IDivisionOperators`3", "op_CheckedDivision") => checked(Arg(0) / Arg(1)),
            ("IModulusOperators`3", "op_Modulus") => Arg(0) % Arg(1),
            ("IUnaryPlusOperators`2", "op_UnaryPlus") => +Arg(0),
            ("IUnaryNegationOperators`2", "op_UnaryNegation") => unchecked(-Arg(0)),
            ("IUnaryNegationOperators`2", "op_CheckedUnaryNegation") => checked(-Arg(0)),
            ("IIncrementOperators`1", "op_Increment" or "op_CheckedIncrement") => Step(Arg(0)),
            ("IDecrementOperators`1", "op_Decrement" or "op_CheckedDecrement") => Step(Arg(0)),
            ("IEqualityOperators`3", "op_Equality") => Arg(0) == Arg(1),
            ("IEqualityOperators`3", "op_Inequality") => Arg(0) != Arg(1),
            ("IComparisonOperators`3", "op_LessThan") => Arg(0) < Arg(1),
            ("IComparisonOperators`3", "op_LessThanOrEqual") => Arg(0) <= Arg(1),
            ("IComparisonOperators`3", "op_GreaterThan") => Arg(0) > Arg(1),
            ("IComparisonOperators`3", "op_GreaterThanOrEqual") => Arg(0) >= Arg(1),
            ("IAdditiveIdentity`2", "get_AdditiveIdentity") => PortableUInt128.Zero,
            ("IMultiplicativeIdentity`2", "get_MultiplicativeIdentity") => PortableUInt128.One,
            ("INumber`1", "Clamp") => PortableUInt128.Clamp(Arg(0), Arg(1), Arg(2)),
            ("INumber`1", "ClampNative") => PortableUInt128.Clamp(Arg(0), Arg(1), Arg(2)),
            ("INumber`1", "CopySign") => Arg(0),
            ("INumber`1", "Max") => PortableUInt128.Max(Arg(0), Arg(1)),
            ("INumber`1", "MaxNative") => PortableUInt128.Max(Arg(0), Arg(1)),
            ("INumber`1", "MaxNumber") => PortableUInt128.Max(Arg(0), Arg(1)),
            ("INumber`1", "Min") => PortableUInt128.Min(Arg(0), Arg(1)),
            ("INumber`1", "MinNative") => PortableUInt128.Min(Arg(0), Arg(1)),
            ("INumber`1", "MinNumber") => PortableUInt128.Min(Arg(0), Arg(1)),
            ("INumber`1", "Sign") => PortableUInt128.Sign(Arg(0)),
            ("INumberBase`1", "get_Zero") => PortableUInt128.Zero,
            ("INumberBase`1", "get_One") => PortableUInt128.One,
            ("INumberBase`1", "get_Radix") => 2,
            ("INumberBase`1", "Abs") => Arg(0),
            ("INumberBase`1", "IsCanonical") => true,
            ("INumberBase`1", "IsComplexNumber") => false,
            ("INumberBase`1", "IsEvenInteger") => PortableUInt128.IsEvenInteger(Arg(0)),
            ("INumberBase`1", "IsFinite") => true,
            ("INumberBase`1", "IsImaginaryNumber") => false,
            ("INumberBase`1", "IsInfinity") => false,
            ("INumberBase`1", "IsInteger") => true,
            ("INumberBase`1", "IsNaN") => false,
            ("INumberBase`1", "IsNegative") => false,
            ("INumberBase`1", "IsNegativeInfinity") => false,
            ("INumberBase`1", "IsNormal") => Arg(0) != PortableUInt128.Zero,
            ("INumberBase`1", "IsOddInteger") => PortableUInt128.IsOddInteger(Arg(0)),
            ("INumberBase`1", "IsPositive") => true,
            ("INumberBase`1", "IsPositiveInfinity") => false,
            ("INumberBase`1", "IsRealNumber") => true,
            ("INumberBase`1", "IsSubnormal") => false,
            ("INumberBase`1", "IsZero") => Arg(0) == PortableUInt128.Zero,
            ("INumberBase`1", "MaxMagnitude") => PortableUInt128.Max(Arg(0), Arg(1)),
            ("INumberBase`1", "MaxMagnitudeNumber") => PortableUInt128.Max(Arg(0), Arg(1)),
            ("INumberBase`1", "MinMagnitude") => PortableUInt128.Min(Arg(0), Arg(1)),
            ("INumberBase`1", "MinMagnitudeNumber") => PortableUInt128.Min(Arg(0), Arg(1)),
            ("INumberBase`1", "MultiplyAddEstimate") => unchecked(Arg(0) * Arg(1) + Arg(2)),
            ("IMinMaxValue`1", "get_MinValue") => PortableUInt128.MinValue,
            ("IMinMaxValue`1", "get_MaxValue") => PortableUInt128.MaxValue,
            ("IBinaryNumber`1", "get_AllBitsSet") => ~PortableUInt128.Zero,
            ("IBinaryNumber`1", "IsPow2") => PortableUInt128.IsPow2(Arg(0)),
            ("IBinaryNumber`1", "Log2") => PortableUInt128.Log2(Arg(0)),
            ("IBitwiseOperators`3", "op_BitwiseAnd") => Arg(0) & Arg(1),
            ("IBitwiseOperators`3", "op_BitwiseOr") => Arg(0) | Arg(1),
            ("IBitwiseOperators`3", "op_ExclusiveOr") => Arg(0) ^ Arg(1),
            ("IBitwiseOperators`3", "op_OnesComplement") => ~Arg(0),
            ("IShiftOperators`3", "op_LeftShift") => Arg(0) << (int)args[1]!,
            ("IShiftOperators`3", "op_RightShift") => Arg(0) >> (int)args[1]!,
            ("IShiftOperators`3", "op_UnsignedRightShift") => Arg(0) >>> (int)args[1]!,
            ("IBinaryInteger`1", "DivRem") => NumericPair(vm, method.ReturnType, PortableUInt128.DivRem(Arg(0), Arg(1))),
            ("IBinaryInteger`1", "LeadingZeroCount") => PortableUInt128.LeadingZeroCount(Arg(0)),
            ("IBinaryInteger`1", "TrailingZeroCount") => PortableUInt128.TrailingZeroCount(Arg(0)),
            ("IBinaryInteger`1", "PopCount") => PortableUInt128.PopCount(Arg(0)),
            ("IBinaryInteger`1", "RotateLeft") => PortableUInt128.RotateLeft(Arg(0), (int)args[1]!),
            ("IBinaryInteger`1", "RotateRight") => PortableUInt128.RotateRight(Arg(0), (int)args[1]!),
            ("IBinaryInteger`1", "ReadBigEndian" or "ReadLittleEndian" or "TryReadBigEndian" or "TryReadLittleEndian") =>
                ReadPortableWideInteger(vm, method, args, signed: false),
            ("INumberBase`1", "CreateChecked" or "CreateSaturating" or "CreateTruncating") =>
                CreatePortableWideInteger(vm, method, args[0], signed: false),
            ("IParsable`1" or "ISpanParsable`1" or "IUtf8SpanParsable`1" or "INumberBase`1", "Parse" or "TryParse") =>
                ParsePortableWideInteger(vm, contract, method, args, signed: false),
            _ => null
        };
    }

    private static object? CreatePortableWideInteger(ManagedVm vm, MethodReference method, object? argument, bool signed)
    {
        if (method is not GenericInstanceMethod { GenericArguments.Count: 1 } generic)
            return null;
        var source = generic.GenericArguments[0];
        if (vm.FindGuestType(source) != null)
            return CreateNumberFromGuest(vm, method, source, argument);
        string? scalar = NumericScalar(source);
        if (scalar == null) return null;
        if (argument is BigInteger number) ChargeBigIntegerValue(vm, number);
        return PortableWideParsing.Create(signed, method.Name, PortableScalarInput(scalar, argument));
    }

    private static object ParsePortableWideInteger(ManagedVm vm, string contract, MethodReference method, object?[] args, bool signed)
    {
        bool hasStyles = contract == "INumberBase`1";
        NumberStyles? styles = hasStyles ? (NumberStyles)(int)args[1]! : null;
        bool attempt = method.Name == "TryParse";
        var provider = NumberFormatProvider(vm, method.Module, args[hasStyles ? 2 : 1]);
        return ParsePortableWideIntegerValue(vm, method.Parameters[0].ParameterType, args[0], styles, provider, signed,
            attempt, attempt ? (VmReference?)args[^1] : null);
    }

    private static object ParsePortableWideIntegerValue(ManagedVm vm, TypeReference source, object? input,
        NumberStyles? styles, IFormatProvider provider, bool signed, bool attempt, VmReference? destination)
    {
        object value;
        bool success;
        switch (input)
        {
            case string or null when source.MetadataType == MetadataType.String:
                var text = (string?)input;
                if (text != null)
                {
                    vm.ChargeBlock(text.Length);
                    text = (string)vm.PublishString(text)!;
                }
                success = PortableWideParsing.Parse(text, styles, provider, signed, attempt, out value);
                break;
            case BclSpan { ReadOnly: true, Element.MetadataType: MetadataType.Char } chars when Matches(chars.Type, source):
                var str = new string(SpanInput<char>(vm, chars));
                success = PortableWideParsing.Parse(str, styles, provider, signed, attempt, out value);
                break;
            case BclSpan { ReadOnly: true, Element.MetadataType: MetadataType.Byte } bytes when Matches(bytes.Type, source):
                var raw = SpanInput<byte>(vm, bytes);
                success = PortableWideParsing.ParseUtf8(raw, styles, provider, signed, attempt, out value);
                break;
            default:
                throw new VmFaultException("Expected text matching the numeric parse interface.");
        }
        if (!attempt) return value;
        (destination ?? throw new NullReferenceException()).Value = value;
        return success;
    }

    private static object ReadPortableWideInteger(ManagedVm vm, MethodReference method, object?[] args, bool signed)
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
            vm.ChargeBlock(source.Length);
        }
        else
        {
            if (args[0] is not BclSpan { ReadOnly: true, Element.MetadataType: MetadataType.Byte } span ||
                !Matches(span.Type, method.Parameters[0].ParameterType))
                throw new VmFaultException("Expected a matching byte span for a binary integer interface call.");
            source = SpanInput<byte>(vm, span);
            sourceUnsigned = (bool)args[1]!;
            attempt = args.Length == 3;
        }
        bool success = PortableWideEncoding.TryRead(source, big, sourceUnsigned, signed, out ulong high, out ulong low);
        object number = signed ? (object)new PortableInt128(high, low) : new PortableUInt128(high, low);
        if (attempt)
        {
            (args[2] as VmReference ?? throw new NullReferenceException()).Value = number;
            return success;
        }
        if (!success)
            throw new OverflowException();
        return number;
    }

    private static object? PortableWideIntegerInstance(ManagedVm vm, MethodReference method,
        ulong high, ulong low, bool signed, object?[] args)
    {
        bool intResult = CapabilityType(method.ReturnType, "System.Int32");
        if (intResult && args.Length == 0)
        {
            return method.Name switch
            {
                "GetByteCount" => PortableWideEncoding.Width,
                "GetShortestBitLength" => PortableWideEncoding.ShortestBitLength(high, low, signed),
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
            if (!PortableWideEncoding.TryWrite(area, high, low, big, out int count))
                throw new ArgumentException("Destination is too short.", "destination");
            return count;
        }
        if (args[0] is not BclSpan { ReadOnly: false } span || !CapabilityType(span.Element, "System.Byte") ||
            !Matches(span.Type, destination) || tryWrite != (args.Length == 2) ||
            tryWrite && (method.Parameters[1].ParameterType is not ByReferenceType countType ||
                !CapabilityType(countType.ElementType, "System.Int32") || args[1] is not (VmReference or null)))
            return null;

        Span<byte> buffer = stackalloc byte[PortableWideEncoding.Width];
        bool success = PortableWideEncoding.TryWrite(buffer[..Math.Min(span.Length, buffer.Length)], high, low, big, out int written);
        if (!success && !tryWrite)
            throw new ArgumentException("Destination is too short.", "destination");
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
