using System.Globalization;
using System.Numerics;
using System.Text;

namespace ManagedILInterpreter;

internal static class PortableNumericFormatting
{
    public static string FormatBigInteger(BigInteger value, string? format, NumberFormatInfo info)
    {
        var (specifier, precision) = ParseFormat(format);
        if (specifier is 'B' or 'b')
        {
            int count = checked((int)PortableBigInteger.GetBitLength(value) + 1);
            return FormatBits(value.ToByteArray(), count, Math.Max(0, precision), value.Sign < 0 ? '1' : '0');
        }
        return value.ToString(format, info);
    }

    public static string FormatWide(BigInteger value, string? format, NumberFormatInfo info)
    {
        var (specifier, precision) = ParseFormat(format);
        switch (specifier)
        {
            case 'X':
            case 'x':
                var word = value & PortableWideWord.MaxUnsigned;
                string hex = word.ToString(specifier == 'X' ? "X" : "x", CultureInfo.InvariantCulture).TrimStart('0');
                if (hex.Length == 0) hex = "0";
                return hex.PadLeft(Math.Max(0, precision), '0');
            case 'B':
            case 'b':
                var raw = value & PortableWideWord.MaxUnsigned;
                int bitCount = Math.Max(1, (int)PortableBigInteger.GetBitLength(raw));
                return FormatBits(raw.ToByteArray(), bitCount, precision, '0');
            case 'G':
            case 'g':
            case 'R':
            case 'r':
                if (precision > 0)
                {
                    string digits = BigInteger.Abs(value).ToString(CultureInfo.InvariantCulture);
                    int scale = digits.Length;
                    if (digits.Length > precision) digits = RoundDigits(digits, precision, ref scale, tiesToEven: false);
                    return General(digits, scale, value.Sign < 0, precision, specifier, info);
                }
                return value.ToString("D", info);
            default:
                return value.ToString(format, info);
        }
    }

    private static string FormatBits(byte[] bytes, int bitCount, int precision, char pad)
    {
        int count = Math.Max(bitCount, precision);
        var text = new char[count];
        int i = 0;
        for (; i < count - bitCount; i++) text[i] = pad;
        for (int bit = bitCount - 1; bit >= 0; bit--, i++)
            text[i] = (char)('0' + ((bytes[bit / 8] >> (bit & 7)) & 1));
        return new string(text);
    }

    public static string FormatHalf(PortableHalf value, string? format, NumberFormatInfo info)
    {
        if (PortableHalf.IsNaN(value)) return info.NaNSymbol;
        bool negative = PortableHalf.IsNegative(value);
        if (PortableHalf.IsInfinity(value)) return negative ? info.NegativeInfinitySymbol : info.PositiveInfinitySymbol;

        var (specifier, precision) = ParseFormat(format);
        switch (specifier)
        {
            case 'G': case 'g': case 'R': case 'r':
                HalfExact(PortableHalf.Abs(value), out string digits, out int scale);
                if (specifier is 'R' or 'r' || precision <= 0)
                {
                    (digits, scale) = ShortestHalf(value, digits, scale);
                    precision = 5;
                }
                else if (digits.Length > precision)
                {
                    digits = RoundDigits(digits, precision, ref scale, tiesToEven: true);
                }
                return General(digits, scale, negative, precision, specifier, info);
            case '\0':
                HalfExact(PortableHalf.Abs(value), out string customDigits, out int customScale);
                if (customDigits.Length > 5) customDigits = RoundDigits(customDigits, 5, ref customScale, tiesToEven: true);
                decimal exact = MakeDecimal(customDigits, customScale, negative);
                string formatted = exact.ToString(format, info);
                // Decimal drops the sign if a custom format rounds to zero.
                // IEEE formats preserve it when zero falls back to section one.
                if (negative && formatted.Length != 0 && UsesFirstSectionForZero(format!) &&
                    formatted == 0m.ToString(format, info))
                    return info.NegativeSign + formatted;
                return formatted;
            case 'F': case 'f': case 'N': case 'n': case 'C': case 'c':
            case 'E': case 'e': case 'P': case 'p':
                // A binary16 input widens to Single without any loss, including
                // all subnormals and the sign of zero.
                return ((float)value).ToString(format, info);
            default:
                throw new FormatException("Format specifier was invalid.");
        }
    }

    private static bool UsesFirstSectionForZero(string format)
    {
        int sections = 0;
        for (int i = 0; i < format.Length && format[i] != '\0'; i++)
        {
            char c = format[i];
            if (c is '\'' or '"')
            {
                while (i + 1 < format.Length && format[i + 1] != '\0' && format[++i] != c) { }
            }
            else if (c == '\\') i++;
            else if (c == ';' && ++sections == 2)
                return i + 1 >= format.Length || format[i + 1] is '\0' or ';';
        }
        return true;
    }

    private static string General(string digits, int scale, bool negative, int maximumDigits, char format, NumberFormatInfo info)
    {
        digits = digits.TrimEnd('0');
        if (digits.Length == 0)
            return negative ? info.NegativeSign + "0" : "0";
        string sign = negative ? info.NegativeSign : "";
        if (scale > maximumDigits || scale < -3)
        {
            int exponent = scale - 1;
            return sign + digits[0] + (digits.Length > 1 ? info.NumberDecimalSeparator + digits.Substring(1) : "") +
                (format is 'g' or 'r' ? "e" : "E") +
                (exponent < 0 ? info.NegativeSign : info.PositiveSign) +
                Math.Abs(exponent).ToString("D2", CultureInfo.InvariantCulture);
        }
        if (scale <= 0)
            return sign + "0" + info.NumberDecimalSeparator + new string('0', -scale) + digits;
        if (scale >= digits.Length)
            return sign + digits.PadRight(scale, '0');
        return sign + digits.Substring(0, scale) + info.NumberDecimalSeparator + digits.Substring(scale);
    }

    private static string RoundDigits(string digits, int precision, ref int scale, bool tiesToEven)
    {
        if (digits.Length <= precision) return digits;
        bool increment = digits[precision] > '5';
        if (digits[precision] == '5')
        {
            increment = !tiesToEven || (digits[precision - 1] & 1) != 0;
            for (int i = precision + 1; !increment && i < digits.Length; i++)
                increment = digits[i] != '0';
        }
        if (!increment) return digits.Substring(0, precision);

        char[] kept = digits.Substring(0, precision).ToCharArray();
        for (int i = kept.Length - 1; i >= 0; i--)
        {
            if (kept[i] != '9')
            {
                kept[i]++;
                return new string(kept);
            }
            kept[i] = '0';
        }
        scale++;
        kept[0] = '1';
        return new string(kept);
    }

    private static (string Digits, int Scale) ShortestHalf(PortableHalf value, string digits, int scale)
    {
        ushort magnitude = (ushort)(value.Bits & 0x7fff);
        if (magnitude == 0) return ("0", 1);
        for (int p = 1; p <= 5 && p < digits.Length; p++)
        {
            int candidateScale = scale;
            string candidate = RoundDigits(digits, p, ref candidateScale, tiesToEven: true);
            if (RoundTrips(candidate, candidateScale, magnitude)) return (candidate, candidateScale);

            // At a binary power of two the round-trip interval is
            // asymmetric. The nearest decimal at a precision can lie
            // outside, while the adjacent decimal at that precision fits.
            var exactLower = digits.Substring(0, p);
            if (candidate != exactLower || candidateScale != scale)
            {
                if (RoundTrips(exactLower, scale, magnitude)) return (exactLower, scale);
            }
            else
            {
                int exclusive = int.Parse(exactLower, CultureInfo.InvariantCulture) + 1;
                var upper = exclusive.ToString(CultureInfo.InvariantCulture);
                int upperScale = scale + (upper.Length > p ? 1 : 0);
                if (upper.Length > p) upper = upper.Substring(0, p);
                if (RoundTrips(upper, upperScale, magnitude)) return (upper, upperScale);
            }
        }

        int finalScale = scale;
        return (RoundDigits(digits, 5, ref finalScale, tiesToEven: true), finalScale);
    }

    private static bool RoundTrips(string digits, int scale, ushort magnitude)
    {
        string scientific = digits + "e" + (scale - digits.Length).ToString(CultureInfo.InvariantCulture);
        return PortableFloatParsing.Parse("System.Half", scientific, NumberStyles.Float, CultureInfo.InvariantCulture,
            attempt: true, out ulong restored) && restored == magnitude;
    }

    private static void HalfExact(PortableHalf value, out string digits, out int scale)
    {
        ushort bits = value.Bits;
        int exponent = (bits >> 10) & 31;
        int significand = (bits & 1023) + (exponent == 0 ? 0 : 1024);
        if (significand == 0) { digits = "0"; scale = 1; return; }
        int binaryExponent = Math.Max(1, exponent) - 25;
        BigInteger integer = significand;
        if (binaryExponent >= 0)
        {
            digits = (integer << binaryExponent).ToString(CultureInfo.InvariantCulture);
            scale = digits.Length;
        }
        else
        {
            digits = (integer * BigInteger.Pow(5, -binaryExponent)).ToString(CultureInfo.InvariantCulture);
            scale = digits.Length + binaryExponent;
        }
        digits = digits.TrimEnd('0');
    }

    private static decimal MakeDecimal(string digits, int scale, bool negative)
    {
        BigInteger coefficient = BigInteger.Parse(digits, CultureInfo.InvariantCulture);
        int fractional = digits.Length - scale;
        if (fractional < 0)
        {
            coefficient *= BigInteger.Pow(10, -fractional);
            fractional = 0;
        }
        int Limb(int shift) => unchecked((int)(uint)((coefficient >> shift) & uint.MaxValue));
        return new decimal(Limb(0), Limb(32), Limb(64), negative, (byte)fractional);
    }

    public static (char Specifier, int Precision) ParseFormat(string? format)
    {
        if (string.IsNullOrEmpty(format) || format![0] == '\0') return ('G', -1);
        char c = format[0];
        if (c is not (>= 'A' and <= 'Z' or >= 'a' and <= 'z')) return ('\0', -1);
        if (format.Length == 1 || format[1] == '\0') return (c, -1);

        int digits = 0, i = 1;
        while (i < format.Length && format[i] is >= '0' and <= '9')
        {
            if (digits >= 100_000_000) throw new FormatException("Format precision was too large.");
            digits = digits * 10 + format[i++] - '0';
        }
        return i == format.Length || format[i] == '\0' ? (c, digits) : ('\0', -1);
    }

    public static bool TryCopyChars(string text, Span<char> target, out int written)
    {
        if (text.Length > target.Length) { written = 0; return false; }
        text.AsSpan().CopyTo(target);
        written = text.Length;
        return true;
    }

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static bool TryCopyUtf8(string text, Span<byte> target, bool preservePrefix, out int written)
    {
        if (preservePrefix)
        {
            // The INumberBase fallback first runs its UTF-16 formatter into a
            // bounded scratch buffer. No byte is written if that stage fails.
            int maximum = Encoding.UTF8.GetMaxCharCount(target.Length);
            int charCapacity = 256;
            while (charCapacity < maximum && charCapacity <= int.MaxValue / 2) charCapacity <<= 1;
            if (charCapacity < maximum) charCapacity = maximum;
            if (text.Length > charCapacity) { written = 0; return false; }

            var destination = target.ToArray();
            var source = text.ToCharArray();
            int count = 0;
            bool completed = false;
            try
            {
                StrictUtf8.GetEncoder().Convert(source, 0, source.Length, destination, 0, destination.Length,
                    flush: true, out _, out count, out completed);
            }
            catch (EncoderFallbackException ex)
            {
                throw new InvalidOperationException("The input is not valid UTF-8.", ex);
            }
            catch (ArgumentException)
            {
                // Encoder.Convert reports a zero-progress destination as an exception.
                // INumberBase reports false with zero output instead.
            }
            destination.AsSpan().CopyTo(target);
            written = completed ? count : 0;
            return completed;
        }

        byte[] bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length > target.Length) { written = 0; return false; }
        bytes.AsSpan().CopyTo(target);
        written = bytes.Length;
        return true;
    }
}
