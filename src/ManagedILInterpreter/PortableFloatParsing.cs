using System.Globalization;
using System.Numerics;
using System.Text;

namespace ManagedILInterpreter;

// Decimal text is rounded once, directly to the guest IEEE format. Widening
// a parsed double and casting to Half/Single would round twice at midpoints.
internal static class PortableFloatParsing
{
    private readonly record struct Format(int Fraction, int Exponent)
    {
        public int Bias => (1 << (Exponent - 1)) - 1;
        public ulong Sign => 1UL << (Fraction + Exponent);
        public ulong Infinity => ((1UL << Exponent) - 1) << Fraction;
        public ulong NaN => Sign | Infinity | (1UL << (Fraction - 1));
    }

    private static Format For(string target) => target switch
    {
        "System.Half" => new Format(10, 5),
        "System.Single" => new Format(23, 8),
        "System.Double" => new Format(52, 11),
        _ => throw new ArgumentException("Unknown IEEE format.", nameof(target))
    };

    public static bool Parse(string target, string? value, NumberStyles? styles, IFormatProvider provider,
        bool attempt, out ulong bits)
    {
        if (!attempt && value is null) throw new ArgumentNullException("s");
        NumberStyles style = styles ?? (NumberStyles.Float | NumberStyles.AllowThousands);
        Validate(style);
        return ParseCore(For(target), value, style, NumberFormatInfo.GetInstance(provider), attempt, out bits);
    }

    public static bool ParseUtf8(string target, byte[] value, NumberStyles? styles, IFormatProvider provider,
        bool attempt, out ulong bits)
    {
        NumberStyles style = PortableNumberLexer.Utf8DecimalStyle(styles ?? (NumberStyles.Float | NumberStyles.AllowThousands));
        string text;
        try { text = PortableBigInteger.StrictUtf8.GetString(value); }
        catch (DecoderFallbackException)
        {
            return Failed(attempt, out bits);
        }
        return ParseCore(For(target), text, style, NumberFormatInfo.GetInstance(provider), attempt, out bits, utf8: true);
    }

    private static void Validate(NumberStyles style)
    {
        if ((style & ~NumberStyles.Any) != 0)
            throw new ArgumentException("Invalid number style for a floating-point value.", nameof(style));
    }

    private static bool ParseCore(Format format, string? value, NumberStyles style, NumberFormatInfo info,
        bool attempt, out ulong bits, bool utf8 = false)
    {
        if (value is null) return Failed(attempt, out bits);
        // Over 1,075 decimal places would be required to distinguish inputs
        // around the smallest binary64 midpoint without a sticky bit. 1,200
        // significant digits plus sticky covers every IEEE target here.
        Span<byte> digits = stackalloc byte[1200];
        if (!PortableNumberLexer.TryRead(value, style, info, digits, out var parts, utf8))
        {
            if (TrySpecial(format, value.Trim(), info, utf8, out bits)) return true;
            return Failed(attempt, out bits);
        }

        ulong sign = parts.Negative ? format.Sign : 0;
        if (parts.Count == 0 || parts.Scale < -400)
        {
            bits = sign;
            return true;
        }
        if (parts.Scale > 400)
        {
            bits = sign | format.Infinity;
            return true;
        }

        BigInteger numerator = BigInteger.Zero, denominator = BigInteger.One;
        for (int i = 0; i < parts.Count; i++)
            numerator = numerator * 10 + digits[i];
        int decimalPower = (int)parts.Scale - parts.Count;
        if (decimalPower > 0) numerator *= BigInteger.Pow(10, decimalPower);
        else if (decimalPower < 0) denominator = BigInteger.Pow(10, -decimalPower);

        int exponent = (int)(PortableBigInteger.GetBitLength(numerator) - PortableBigInteger.GetBitLength(denominator));
        if (exponent >= 0 ? numerator < (denominator << exponent) : (numerator << -exponent) < denominator)
            exponent--;
        if (exponent > format.Bias)
        {
            bits = sign | format.Infinity;
            return true;
        }

        int minimum = 1 - format.Bias;
        exponent = Math.Max(exponent, minimum);
        int shift = format.Fraction - exponent;
        if (shift >= 0) numerator <<= shift;
        else denominator <<= -shift;

        var significand = BigInteger.DivRem(numerator, denominator, out var remainder);
        int relation = (remainder << 1).CompareTo(denominator);
        if (relation > 0 || relation == 0 && (parts.NonZeroTail || !significand.IsEven)) significand++;
        ulong hidden = 1UL << format.Fraction;
        var rounded = (ulong)significand;
        if (rounded >= hidden << 1)
        {
            rounded >>= 1;
            exponent++;
        }
        if (exponent > format.Bias) bits = sign | format.Infinity;
        else if (rounded < hidden) bits = sign | rounded;
        else bits = sign | ((ulong)(exponent + format.Bias) << format.Fraction) | (rounded - hidden);
        return true;
    }

    private static bool TrySpecial(Format format, string value, NumberFormatInfo info, bool utf8, out ulong bits)
    {
        const StringComparison cmp = StringComparison.OrdinalIgnoreCase;
        if (value.Equals(info.PositiveInfinitySymbol, cmp)) { bits = format.Infinity; return true; }
        if (value.Equals(info.NegativeInfinitySymbol, cmp)) { bits = format.Sign | format.Infinity; return true; }
        if (value.Equals(info.NaNSymbol, cmp)) { bits = format.NaN; return true; }
        if (StartsWithSign(value, info.PositiveSign, utf8))
        {
            var rest = value.Substring(info.PositiveSign.Length);
            if (rest.Equals(info.PositiveInfinitySymbol, cmp)) { bits = format.Infinity; return true; }
            if (rest.Equals(info.NaNSymbol, cmp)) { bits = format.NaN; return true; }
        }
        else if (StartsWithSign(value, info.NegativeSign, utf8) &&
            value.Substring(info.NegativeSign.Length).Equals(info.NaNSymbol, cmp))
        {
            bits = format.NaN;
            return true;
        }
        bits = 0;
        return false;
    }

    private static bool StartsWithSign(string value, string sign, bool utf8)
    {
        if (!value.StartsWith(sign, StringComparison.OrdinalIgnoreCase)) return false;
        if (!utf8) return true;

        // The pinned UTF-8 comparison fast path consumes complete ASCII
        // 4/8-byte blocks. Its terminal three-byte non-ASCII fallback does not
        // recognize a prefix in these cases. Keep that outcome without the
        // runtime routine's reads beyond the nominal prefix length.
        byte[] encoded = Encoding.UTF8.GetBytes(sign);
        if ((encoded.Length & 3) != 3) return true;
        int tail = encoded.Length - 3;
        for (int i = 0; i < tail; i++) if (encoded[i] >= 128) return true;
        for (int i = tail; i < encoded.Length; i++) if (encoded[i] >= 128) return false;
        return true;
    }

    private static bool Failed(bool attempt, out ulong bits)
    {
        if (!attempt) throw new FormatException("Input was not in a correct format.");
        bits = 0;
        return false;
    }
}
