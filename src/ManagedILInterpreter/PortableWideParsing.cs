using System.Globalization;
using System.Numerics;
using System.Text;

namespace ManagedILInterpreter;

internal static class PortableWideParsing
{
    private const NumberStyles Binary = (NumberStyles)1024;
    private const NumberStyles White = NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static bool ParseUtf8(byte[] value, NumberStyles? style, IFormatProvider provider, bool signed, bool attempt, out object result)
    {
        Validate(style ?? NumberStyles.Integer);
        try
        {
            return Parse(StrictUtf8.GetString(value), style, provider, signed, attempt, out result, utf8: true);
        }
        catch (DecoderFallbackException)
        {
            return Failed(signed, attempt, overflow: false, out result);
        }
    }

    public static bool Parse(string? value, NumberStyles? styles, IFormatProvider provider, bool signed, bool attempt, out object result, bool utf8 = false)
    {
        if (!attempt && value is null) throw new ArgumentNullException("s");
        var style = styles ?? NumberStyles.Integer;
        Validate(style);
        if (value is null) return Failed(signed, attempt, overflow: false, out result);

        if ((style & (NumberStyles.AllowHexSpecifier | Binary)) != 0)
            return ParseBase(value, style, signed, attempt, out result);

        Span<byte> digits = stackalloc byte[39];
        if (!PortableNumberLexer.TryRead(value, style, NumberFormatInfo.GetInstance(provider), digits, out var parts, utf8))
            return Failed(signed, attempt, overflow: false, out result);
        if (parts.NonZeroTail || parts.Scale > 39 || parts.Scale < parts.Count ||
            !signed && parts.Negative && (parts.Count != 0 || parts.DecimalPoint))
            return Failed(signed, attempt, overflow: true, out result);
        BigInteger n = BigInteger.Zero;
        for (int i = 0; i < parts.Scale; i++)
            n = n * 10 + (i < parts.Count ? digits[i] : 0);
        if (parts.Negative) n = -n;
        if (signed ? n < PortableWideWord.MinSigned || n > PortableWideWord.MaxSigned : n > PortableWideWord.MaxUnsigned)
            return Failed(signed, attempt, overflow: true, out result);
        result = signed ? (object)PortableInt128.Wrap(n) : PortableUInt128.Wrap(n);
        return true;
    }

    private static bool ParseBase(string value, NumberStyles style, bool signed, bool attempt, out object result)
    {
        int shift = (style & Binary) != 0 ? 1 : 4;
        int mask = (1 << shift) - 1;
        int index = 0, end = value.Length;
        if ((style & NumberStyles.AllowLeadingWhite) != 0)
            while (index < end && IsWhite(value[index])) index++;
        int start = index;
        bool overflow = false;
        ulong high = 0, low = 0;
        for (; index < end; index++)
        {
            char c = value[index];
            int digit = c is >= '0' and <= '9' ? c - '0' : c is >= 'a' and <= 'f' ? c - 'a' + 10 :
                c is >= 'A' and <= 'F' ? c - 'A' + 10 : -1;
            if ((uint)digit > (uint)mask) break;
            overflow |= high >> (64 - shift) != 0;
            high = (high << shift) | (low >> (64 - shift));
            low = (low << shift) | (uint)digit;
        }
        bool any = index != start;
        if ((style & NumberStyles.AllowTrailingWhite) != 0)
            while (index < end && IsWhite(value[index])) index++;
        while (index < end && value[index] == '\0') index++;
        if (!any || index != end) return Failed(signed, attempt, overflow: false, out result);
        if (overflow) return Failed(signed, attempt, overflow: true, out result);
        result = signed ? (object)new PortableInt128(high, low) : new PortableUInt128(high, low);
        return true;
    }

    private static bool IsWhite(char c) => c == ' ' || c is >= '\t' and <= '\r';

    private static void Validate(NumberStyles style)
    {
        if ((style & ~(NumberStyles.Any | NumberStyles.AllowHexSpecifier | Binary)) != 0)
            throw new ArgumentException("An undefined NumberStyles value is being used.", "style");
        if ((style & NumberStyles.AllowHexSpecifier) != 0 && (style & ~(NumberStyles.AllowHexSpecifier | White)) != 0)
            throw new ArgumentException("With AllowHexSpecifier, only AllowLeadingWhite and AllowTrailingWhite are valid.", "style");
        if ((style & Binary) != 0 && (style & ~(Binary | White)) != 0)
            throw new ArgumentException("With AllowBinarySpecifier, only AllowLeadingWhite and AllowTrailingWhite are valid.", "style");
    }

    private static bool Failed(bool signed, bool attempt, bool overflow, out object result)
    {
        if (!attempt)
        {
            if (overflow) throw new OverflowException();
            throw new FormatException("Input was not in a correct format.");
        }
        result = signed ? (object)PortableInt128.Zero : PortableUInt128.Zero;
        return false;
    }

    public static object? Create(bool signed, string mode, object? input)
    {
        bool check = mode == "CreateChecked";
        bool saturate = mode == "CreateSaturating";
        BigInteger n;
        switch (input)
        {
            case PortableHalf h: return CreateFloat(signed, (double)h, check);
            case float f: return CreateFloat(signed, f, check);
            case double d: return CreateFloat(signed, d, check);
            case decimal d: n = new BigInteger(d); saturate = true; break;
            case BigInteger b: n = b; break;
            case PortableInt128 i: n = i.Value; break;
            case PortableUInt128 u: n = u.Value; break;
            case sbyte b: n = b; break;
            case byte b: n = b; break;
            case short b: n = b; break;
            case ushort b: n = b; break;
            case char b: n = (ushort)b; break;
            case int b: n = b; break;
            case uint b: n = b; break;
            case long b: n = b; break;
            case ulong b: n = b; break;
            case IntPtr b: n = b.ToInt64(); break;
            case UIntPtr b: n = b.ToUInt64(); break;
            default: return null;
        }
        if (check) return signed ? (object)PortableInt128.Checked(n) : PortableUInt128.Checked(n);
        if (saturate)
        {
            var min = signed ? PortableWideWord.MinSigned : BigInteger.Zero;
            var max = signed ? PortableWideWord.MaxSigned : PortableWideWord.MaxUnsigned;
            n = BigInteger.Max(min, BigInteger.Min(max, n));
        }
        return signed ? (object)PortableInt128.Wrap(n) : PortableUInt128.Wrap(n);
    }

    private static object CreateFloat(bool signed, double value, bool check) => (signed, check) switch
    {
        (true, true) => (object)checked((PortableInt128)value),
        (false, true) => checked((PortableUInt128)value),
        (true, false) => (object)(PortableInt128)value,
        _ => (PortableUInt128)value
    };
}
