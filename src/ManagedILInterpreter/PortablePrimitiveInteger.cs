using System.Numerics;

namespace ManagedILInterpreter;

// Implements the statically constrained integer interface slots without asking
// the host CLR to supply generic math. Every operation works in the guest width.
internal readonly partial struct PortablePrimitiveInteger(int width, bool signed, string scalar)
{
    private readonly ulong mask = width == 64 ? ulong.MaxValue : (1UL << width) - 1;
    private readonly BigInteger min = signed ? -(BigInteger.One << (width - 1)) : BigInteger.Zero;
    private readonly BigInteger max = (BigInteger.One << (signed ? width - 1 : width)) - BigInteger.One;
    public int ByteWidth => width / 8;

    public static bool TryGet(string? scalar, out PortablePrimitiveInteger integer)
    {
        var (bits, signed) = scalar switch
        {
            "System.SByte" => (8, true), "System.Byte" => (8, false),
            "System.Int16" => (16, true), "System.UInt16" or "System.Char" => (16, false),
            "System.Int32" => (32, true), "System.UInt32" => (32, false),
            "System.Int64" => (64, true), "System.UInt64" => (64, false),
            "System.IntPtr" => (IntPtr.Size * 8, true), "System.UIntPtr" => (UIntPtr.Size * 8, false),
            _ => (0, false)
        };
        integer = bits == 0 ? default : new(bits, signed, scalar!);
        return bits != 0;
    }

    private BigInteger Unpack(object? value) => (scalar, value) switch
    {
        ("System.SByte", sbyte v) => v, ("System.Byte", byte v) => v,
        ("System.Int16", short v) => v, ("System.UInt16", ushort v) => v, ("System.Char", char v) => (ushort)v,
        ("System.Int32", int v) => v, ("System.UInt32", uint v) => v,
        ("System.Int64", long v) => v, ("System.UInt64", ulong v) => v,
        ("System.IntPtr", IntPtr v) => v.ToInt64(), ("System.UIntPtr", UIntPtr v) => v.ToUInt64(),
        _ => throw new InvalidCastException("Expected a matching scalar for a numeric interface call.")
    };

    private object PackBits(ulong bits) => scalar switch
    {
        "System.SByte" => unchecked((sbyte)bits), "System.Byte" => unchecked((byte)bits),
        "System.Int16" => unchecked((short)bits), "System.UInt16" => unchecked((ushort)bits),
        "System.Char" => unchecked((char)bits), "System.Int32" => unchecked((int)bits),
        "System.UInt32" => unchecked((uint)bits), "System.Int64" => unchecked((long)bits), "System.UInt64" => bits,
        "System.IntPtr" => unchecked((nint)(long)bits), "System.UIntPtr" => unchecked((nuint)bits),
        _ => throw new InvalidOperationException()
    };

    private ulong Bits(BigInteger value) => (ulong)(value & mask);
    private object Pack(BigInteger value, bool check = false)
    {
        if (check && (value < min || value > max)) throw new OverflowException();
        return PackBits(Bits(value));
    }

    public bool TryRead(ReadOnlySpan<byte> input, bool bigEndian, bool sourceUnsigned, out object output)
    {
        bool success = PortableWideEncoding.TryRead(input, bigEndian, sourceUnsigned, signed, out ulong high, out ulong low);
        if (success)
        {
            ulong extended = signed && (low & (1UL << (width - 1))) != 0 ? ulong.MaxValue : 0;
            success = high == extended && ((low ^ extended) & ~mask) == 0;
        }
        output = PackBits(success ? low : 0);
        return success;
    }

    public object? Create(string? source, string method, object? input)
    {
        bool check = method == "CreateChecked";
        bool saturate = method == "CreateSaturating";
        BigInteger value;

        if (TryGet(source, out var from))
            value = from.Unpack(input);
        else
        {
            switch (source, input)
            {
                case ("System.Int128", PortableInt128 n): value = n.Value; break;
                case ("System.UInt128", PortableUInt128 n): value = n.Value; break;
                case ("System.Numerics.BigInteger", BigInteger n): value = n; break;
                // Decimal and IEEE sources saturate for both non-checked creation modes.
                case ("System.Decimal", decimal n): value = new BigInteger(n); saturate = true; break;
                case ("System.Half", PortableHalf n): return CreateFloat((double)n, check);
                case ("System.Single", float n): return CreateFloat(n, check);
                case ("System.Double", double n): return CreateFloat(n, check);
                default: return null;
            }
        }

        return Pack(!check && saturate ? BigInteger.Min(max, BigInteger.Max(min, value)) : value, check);
    }

    private object CreateFloat(double value, bool check)
    {
        if (double.IsNaN(value))
        {
            if (check) throw new OverflowException();
            return PackBits(0);
        }
        if (double.IsInfinity(value))
        {
            if (check) throw new OverflowException();
            return Pack(value < 0 ? min : max);
        }
        var number = new BigInteger(value);
        return Pack(check ? number : BigInteger.Min(max, BigInteger.Max(min, number)), check);
    }

    internal object ConvertNativeFloat(double value) =>
        PackBits(PortableIntegerConversion.FromFloat(value, width, targetUnsigned: !signed, overflow: false));

    private static BigInteger Clamp(BigInteger value, BigInteger lower, BigInteger upper)
    {
        if (lower > upper) throw new ArgumentException($"{lower} cannot be greater than {upper}.");
        return value < lower ? lower : value > upper ? upper : value;
    }

    private static BigInteger Magnitude(BigInteger a, BigInteger b, bool maximum)
    {
        int compare = BigInteger.Abs(a).CompareTo(BigInteger.Abs(b));
        return compare == 0 ? (maximum ? BigInteger.Max(a, b) : BigInteger.Min(a, b)) :
            (compare > 0 == maximum ? a : b);
    }

    private BigInteger Division(BigInteger left, BigInteger right, bool remainder)
    {
        // Signed IL div/rem trap on min / -1 after promotion for widths >= 32.
        if (signed && width >= 32 && left == min && right == -BigInteger.One)
            throw new OverflowException();
        return remainder ? left % right : left / right;
    }

    private ulong Rotate(ulong value, int amount)
    {
        int shift = amount & (width - 1);
        return ((value << shift) | (value >> ((width - shift) & (width - 1)))) & mask;
    }

    internal readonly record struct Pair(object Quotient, object Remainder);

    public object? Invoke(string contract, string method, object?[] args)
    {
        var self = this;
        BigInteger Arg(int index) => self.Unpack(args[index]);
        ulong Raw() => self.Bits(Arg(0));
        int Shift() => (int)args[1]! & (self.ByteWidth * 8 - 1);
        return (contract, method) switch
        {
            ("IAdditionOperators`3", "op_Addition" or "op_CheckedAddition") => Pack(Arg(0) + Arg(1), method == "op_CheckedAddition"),
            ("ISubtractionOperators`3", "op_Subtraction" or "op_CheckedSubtraction") => Pack(Arg(0) - Arg(1), method == "op_CheckedSubtraction"),
            ("IMultiplyOperators`3", "op_Multiply" or "op_CheckedMultiply") => Pack(Arg(0) * Arg(1), method == "op_CheckedMultiply"),
            ("IDivisionOperators`3", "op_Division" or "op_CheckedDivision") => Pack(Division(Arg(0), Arg(1), false)),
            ("IModulusOperators`3", "op_Modulus") => Pack(Division(Arg(0), Arg(1), true)),
            ("IUnaryPlusOperators`2", "op_UnaryPlus") => Pack(Arg(0)),
            ("IUnaryNegationOperators`2", "op_UnaryNegation" or "op_CheckedUnaryNegation") => Pack(-Arg(0), method == "op_CheckedUnaryNegation"),
            ("IIncrementOperators`1", "op_Increment" or "op_CheckedIncrement") => Pack(Arg(0) + 1, method == "op_CheckedIncrement"),
            ("IDecrementOperators`1", "op_Decrement" or "op_CheckedDecrement") => Pack(Arg(0) - 1, method == "op_CheckedDecrement"),
            ("IEqualityOperators`3", "op_Equality") => Arg(0) == Arg(1),
            ("IEqualityOperators`3", "op_Inequality") => Arg(0) != Arg(1),
            ("IComparisonOperators`3", "op_LessThan") => Arg(0) < Arg(1),
            ("IComparisonOperators`3", "op_LessThanOrEqual") => Arg(0) <= Arg(1),
            ("IComparisonOperators`3", "op_GreaterThan") => Arg(0) > Arg(1),
            ("IComparisonOperators`3", "op_GreaterThanOrEqual") => Arg(0) >= Arg(1),
            ("IAdditiveIdentity`2", "get_AdditiveIdentity") or ("INumberBase`1", "get_Zero") => PackBits(0),
            ("IMultiplicativeIdentity`2", "get_MultiplicativeIdentity") or ("INumberBase`1", "get_One") => PackBits(1),
            ("INumber`1", "Clamp" or "ClampNative") => Pack(Clamp(Arg(0), Arg(1), Arg(2))),
            ("INumber`1", "CopySign") => !signed ? Pack(Arg(0)) : Pack(Arg(1).Sign < 0 ? -BigInteger.Abs(Arg(0)) : BigInteger.Abs(Arg(0)), true),
            ("INumber`1", "Max" or "MaxNative" or "MaxNumber") => Pack(BigInteger.Max(Arg(0), Arg(1))),
            ("INumber`1", "Min" or "MinNative" or "MinNumber") => Pack(BigInteger.Min(Arg(0), Arg(1))),
            ("INumber`1", "Sign") => Arg(0).Sign,
            ("INumberBase`1", "get_Radix") => 2,
            ("INumberBase`1", "Abs") => Pack(BigInteger.Abs(Arg(0)), true),
            ("INumberBase`1", "IsCanonical" or "IsFinite" or "IsInteger" or "IsRealNumber") => true,
            ("INumberBase`1", "IsComplexNumber" or "IsImaginaryNumber" or "IsInfinity" or "IsNaN" or
                "IsNegativeInfinity" or "IsPositiveInfinity" or "IsSubnormal") => false,
            ("INumberBase`1", "IsEvenInteger") => Arg(0).IsEven,
            ("INumberBase`1", "IsOddInteger") => !Arg(0).IsEven,
            ("INumberBase`1", "IsNegative") => Arg(0).Sign < 0,
            ("INumberBase`1", "IsPositive") => Arg(0).Sign >= 0,
            ("INumberBase`1", "IsNormal") => !Arg(0).IsZero,
            ("INumberBase`1", "IsZero") => Arg(0).IsZero,
            ("INumberBase`1", "MaxMagnitude" or "MaxMagnitudeNumber") => Pack(Magnitude(Arg(0), Arg(1), true)),
            ("INumberBase`1", "MinMagnitude" or "MinMagnitudeNumber") => Pack(Magnitude(Arg(0), Arg(1), false)),
            ("INumberBase`1", "MultiplyAddEstimate") => Pack(Arg(0) * Arg(1) + Arg(2)),
            ("ISignedNumber`1", "get_NegativeOne") when signed => PackBits(mask),
            ("IMinMaxValue`1", "get_MinValue") => Pack(min),
            ("IMinMaxValue`1", "get_MaxValue") => Pack(max),
            ("IBinaryNumber`1", "get_AllBitsSet") => PackBits(mask),
            ("IBinaryNumber`1", "IsPow2") => Arg(0).Sign > 0 && PortableBitOperations.IsPow2(Raw()),
            ("IBinaryNumber`1", "Log2") when Arg(0).Sign < 0 =>
                throw new ArgumentOutOfRangeException("value", args[0], "Non-negative number required."),
            ("IBinaryNumber`1", "Log2") => PackBits((ulong)PortableBitOperations.Log2(Raw())),
            ("IBitwiseOperators`3", "op_BitwiseAnd") => Pack(Arg(0) & Arg(1)),
            ("IBitwiseOperators`3", "op_BitwiseOr") => Pack(Arg(0) | Arg(1)),
            ("IBitwiseOperators`3", "op_ExclusiveOr") => Pack(Arg(0) ^ Arg(1)),
            ("IBitwiseOperators`3", "op_OnesComplement") => Pack(~Arg(0)),
            ("IShiftOperators`3", "op_LeftShift") => PackBits(Raw() << Shift()),
            ("IShiftOperators`3", "op_RightShift") => Pack(Arg(0) >> Shift()),
            ("IShiftOperators`3", "op_UnsignedRightShift") => PackBits(Raw() >> Shift()),
            ("IBinaryInteger`1", "DivRem") => new Pair(Pack(Division(Arg(0), Arg(1), false)), Pack(Division(Arg(0), Arg(1), true))),
            ("IBinaryInteger`1", "LeadingZeroCount") => PackBits((ulong)(PortableBitOperations.LeadingZeroCount(Raw()) - (64 - width))),
            ("IBinaryInteger`1", "TrailingZeroCount") => PackBits((ulong)Math.Min(width, PortableBitOperations.TrailingZeroCount(Raw()))),
            ("IBinaryInteger`1", "PopCount") => PackBits((ulong)PortableBitOperations.PopCount(Raw())),
            ("IBinaryInteger`1", "RotateLeft") => PackBits(Rotate(Raw(), (int)args[1]!)),
            ("IBinaryInteger`1", "RotateRight") => PackBits(Rotate(Raw(), -(int)args[1]!)),
            _ => null
        };
    }
}
