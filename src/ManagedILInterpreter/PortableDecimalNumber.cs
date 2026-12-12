using System.Globalization;
using System.Numerics;
using System.Text;

namespace ManagedILInterpreter;

internal static class PortableDecimalNumber
{
    private static bool Negative(decimal value) => decimal.GetBits(value)[3] < 0;

    private static BigInteger MagnitudeBits(int[] bits) =>
        ((BigInteger)(uint)bits[2] << 64) | ((ulong)(uint)bits[1] << 32) | (uint)bits[0];

    private static decimal CopySign(decimal value, decimal sign)
    {
        int[] v = decimal.GetBits(value);
        return new decimal(v[0], v[1], v[2], Negative(sign), unchecked((byte)(v[3] >> 16)));
    }

    private static decimal Magnitude(decimal a, decimal b, bool maximum)
    {
        int order = decimal.Compare(Math.Abs(a), Math.Abs(b));
        return order == 0 ? (maximum == Negative(a) ? b : a) : (order > 0 == maximum ? a : b);
    }

    private static bool Canonical(decimal value)
    {
        int[] bits = decimal.GetBits(value);
        return (bits[3] & 0x001F0000) == 0 || MagnitudeBits(bits) % 10 != 0;
    }

    private static bool Parity(decimal value, bool odd)
    {
        decimal integer = decimal.Truncate(value);
        return integer == value && ((decimal.GetBits(integer)[0] & 1) != 0) == odd;
    }

    public static decimal Round(decimal d, MidpointRounding mode) => Round(d, 0, mode);

    public static decimal Round(decimal d, int decimals, MidpointRounding mode)
    {
        decimal value = d;
        if ((uint)decimals > 28) throw new ArgumentOutOfRangeException(nameof(decimals));
        if ((uint)mode > 4) throw new ArgumentException("Invalid midpoint rounding mode.", nameof(mode));
        if ((int)mode <= 1) return decimal.Round(value, decimals, mode);
        int[] bits = decimal.GetBits(value);
        int scale = (bits[3] >> 16) & 0xff;
        if (scale <= decimals) return value;
        bool negative = bits[3] < 0;
        var divisor = BigInteger.Pow(10, scale - decimals);
        var result = BigInteger.DivRem(MagnitudeBits(bits), divisor, out var fraction);
        if (!fraction.IsZero && ((int)mode == 3 && negative || (int)mode == 4 && !negative))
            result += BigInteger.One;
        int Word(BigInteger n) => unchecked((int)(uint)(n & uint.MaxValue));
        return new decimal(Word(result), Word(result >> 32), Word(result >> 64), negative, (byte)decimals);
    }

    public static object? Invoke(string contract, string method, object?[] args, bool roundUsesDigits = false)
    {
        decimal Arg(int i) => (decimal)args[i]!;
        return (contract, method) switch
        {
            ("IAdditionOperators`3", "op_Addition" or "op_CheckedAddition") => Arg(0) + Arg(1),
            ("ISubtractionOperators`3", "op_Subtraction" or "op_CheckedSubtraction") => Arg(0) - Arg(1),
            ("IMultiplyOperators`3", "op_Multiply" or "op_CheckedMultiply") => Arg(0) * Arg(1),
            ("IDivisionOperators`3", "op_Division" or "op_CheckedDivision") => Arg(0) / Arg(1),
            ("IModulusOperators`3", "op_Modulus") => Arg(0) % Arg(1),
            ("IUnaryPlusOperators`2", "op_UnaryPlus") => +Arg(0),
            ("IUnaryNegationOperators`2", "op_UnaryNegation" or "op_CheckedUnaryNegation") => -Arg(0),
            ("IIncrementOperators`1", "op_Increment" or "op_CheckedIncrement") => Arg(0) + 1m,
            ("IDecrementOperators`1", "op_Decrement" or "op_CheckedDecrement") => Arg(0) - 1m,
            ("IEqualityOperators`3", "op_Equality") => Arg(0) == Arg(1),
            ("IEqualityOperators`3", "op_Inequality") => Arg(0) != Arg(1),
            ("IComparisonOperators`3", "op_LessThan") => Arg(0) < Arg(1),
            ("IComparisonOperators`3", "op_LessThanOrEqual") => Arg(0) <= Arg(1),
            ("IComparisonOperators`3", "op_GreaterThan") => Arg(0) > Arg(1),
            ("IComparisonOperators`3", "op_GreaterThanOrEqual") => Arg(0) >= Arg(1),
            ("IAdditiveIdentity`2", "get_AdditiveIdentity") or ("INumberBase`1", "get_Zero") => 0m,
            ("IMultiplicativeIdentity`2", "get_MultiplicativeIdentity") or ("INumberBase`1", "get_One") => 1m,
            ("ISignedNumber`1", "get_NegativeOne") => -1m,
            ("IMinMaxValue`1", "get_MinValue") => decimal.MinValue,
            ("IMinMaxValue`1", "get_MaxValue") => decimal.MaxValue,
            ("INumber`1", "Clamp") => Clamp(Arg(0), Arg(1), Arg(2), native: false),
            ("INumber`1", "ClampNative") => Clamp(Arg(0), Arg(1), Arg(2), native: true),
            ("INumber`1", "CopySign") => CopySign(Arg(0), Arg(1)),
            ("INumber`1", "Max" or "MaxNumber") => Arg(0) >= Arg(1) ? Arg(0) : Arg(1),
            ("INumber`1", "MaxNative") => Arg(0) > Arg(1) ? Arg(0) : Arg(1),
            ("INumber`1", "Min" or "MinNative" or "MinNumber") => Arg(0) < Arg(1) ? Arg(0) : Arg(1),
            ("INumber`1", "Sign") => Math.Sign(Arg(0)),
            ("INumberBase`1", "get_Radix") => 10,
            ("INumberBase`1", "Abs") => Math.Abs(Arg(0)),
            ("INumberBase`1", "IsCanonical") => Canonical(Arg(0)),
            ("INumberBase`1", "IsFinite" or "IsRealNumber") => true,
            ("INumberBase`1", "IsComplexNumber" or "IsImaginaryNumber" or "IsInfinity" or "IsNaN" or
                "IsNegativeInfinity" or "IsPositiveInfinity" or "IsSubnormal") => false,
            ("INumberBase`1", "IsEvenInteger") => Parity(Arg(0), odd: false),
            ("INumberBase`1", "IsOddInteger") => Parity(Arg(0), odd: true),
            ("INumberBase`1", "IsNegative") => Negative(Arg(0)),
            ("INumberBase`1", "IsPositive") => !Negative(Arg(0)),
            ("INumberBase`1", "IsInteger") => Arg(0) == decimal.Truncate(Arg(0)),
            ("INumberBase`1", "IsNormal") => Arg(0) != 0m,
            ("INumberBase`1", "IsZero") => Arg(0) == 0m,
            ("INumberBase`1", "MaxMagnitude" or "MaxMagnitudeNumber") => Magnitude(Arg(0), Arg(1), maximum: true),
            ("INumberBase`1", "MinMagnitude" or "MinMagnitudeNumber") => Magnitude(Arg(0), Arg(1), maximum: false),
            ("INumberBase`1", "MultiplyAddEstimate") => Arg(0) * Arg(1) + Arg(2),
            ("IFloatingPointConstants`1", "get_E") => 2.7182818284590452353602874714m,
            ("IFloatingPointConstants`1", "get_Pi") => 3.1415926535897932384626433833m,
            ("IFloatingPointConstants`1", "get_Tau") => 6.2831853071795864769252867666m,
            ("IFloatingPoint`1", "Ceiling") => decimal.Ceiling(Arg(0)),
            ("IFloatingPoint`1", "Floor") => decimal.Floor(Arg(0)),
            ("IFloatingPoint`1", "Truncate") => decimal.Truncate(Arg(0)),
            ("IFloatingPoint`1", "Round") => args.Length switch
            {
                1 => Round(Arg(0), 0, MidpointRounding.ToEven),
                2 when roundUsesDigits => Round(Arg(0), (int)args[1]!, MidpointRounding.ToEven),
                2 => Round(Arg(0), 0, (MidpointRounding)(int)args[1]!),
                _ => Round(Arg(0), (int)args[1]!, (MidpointRounding)(int)args[2]!)
            },
            _ => null
        };
    }

    private static decimal Clamp(decimal value, decimal min, decimal max, bool native)
    {
        if (min > max) throw new ArgumentException($"{min} cannot be greater than {max}.");
        if (!native) return value < min ? min : value > max ? max : value;
        decimal lower = value > min ? value : min;
        return lower < max ? lower : max;
    }

    public static object? Create(string method, object? value)
    {
        bool check = method == "CreateChecked";
        if (value is float f) return CreateFloating(f, f, check);
        if (value is double d) return CreateFloating(d, null, check);
        if (value is PortableHalf half) return CreateFloating((float)half, (float)half, check);
        if (value is PortableInt128 i) return CreateInteger(i.Value, check);
        if (value is PortableUInt128 u) return CreateInteger(u.Value, check);
        if (value is BigInteger b) return CreateInteger(b, check);
        return value switch
        {
            byte n => (decimal)n, sbyte n => (decimal)n, char n => (decimal)n, short n => (decimal)n, ushort n => (decimal)n,
            int n => (decimal)n, uint n => (decimal)n, long n => (decimal)n, ulong n => (decimal)n,
            IntPtr n => (decimal)n.ToInt64(), UIntPtr n => (decimal)n.ToUInt64(), decimal n => n, _ => null
        };
    }

    private static decimal CreateInteger(BigInteger value, bool check)
    {
        if (!check)
        {
            BigInteger max = new BigInteger(decimal.MaxValue);
            if (value >= max) return decimal.MaxValue;
            if (value <= -max) return decimal.MinValue;
        }
        return (decimal)value;
    }

    private static decimal CreateFloating(double value, float? fromSingle, bool check)
    {
        const double boundary = 79228162514264337593543950336.0;
        if (!check)
        {
            if (value >= boundary) return decimal.MaxValue;
            if (value <= -boundary) return decimal.MinValue;
            if (double.IsNaN(value)) return 0.0m;
        }
        // Single-to-decimal rounds differently than widening Single to Double.
        return fromSingle is float f ? (decimal)f : (decimal)value;
    }

    public static bool Parse(string? value, NumberStyles? styles, IFormatProvider provider, bool attempt, out decimal result)
    {
        var style = styles ?? NumberStyles.Number;
        if (attempt) return decimal.TryParse(value, style, provider, out result);
        result = decimal.Parse(value!, style, provider);
        return true;
    }

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    public static bool ParseUtf8(byte[] value, NumberStyles? styles, IFormatProvider provider, bool attempt, out decimal result)
    {
        var style = PortableNumberLexer.Utf8DecimalStyle(styles ?? NumberStyles.Number);
        string? text;
        try { text = StrictUtf8.GetString(value); }
        catch (DecoderFallbackException) { text = null; }
        if (text != null && PortableNumberLexer.TryRead(text, style, NumberFormatInfo.GetInstance(provider),
            Span<byte>.Empty, out _, utf8: true))
            return Parse(text, style, provider, attempt, out result);
        if (!attempt) throw new FormatException("Input was not in a correct format.");
        result = 0m;
        return false;
    }
}
