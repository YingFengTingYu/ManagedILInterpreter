using System.Globalization;
using System.Text;

namespace ManagedILInterpreter;

internal readonly partial struct PortablePrimitiveInteger
{
    private const NumberStyles AllowBinary = (NumberStyles)1024;
    private const NumberStyles White = NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public bool ParseUtf8(byte[] utf8, NumberStyles? styles, IFormatProvider? provider, bool attempt, out object value)
    {
        ValidateStyle(styles ?? NumberStyles.Integer);
        string text;
        try { text = StrictUtf8.GetString(utf8); }
        catch (DecoderFallbackException)
        {
            if (!attempt) throw new FormatException("Input was not in a correct format.");
            value = PackBits(0);
            return false;
        }
        if (!attempt && styles is null && scalar == "System.Char" && text.Length == 2 &&
            char.IsSurrogatePair(text[0], text[1]))
            throw new OverflowException("Value was either too large or too small for a character.");
        return ParseText(text, styles, provider, attempt, out value);
    }

    public bool ParseText(string? text, NumberStyles? styles, IFormatProvider? provider, bool attempt, out object value)
    {
        if (text is null && !attempt)
            throw new ArgumentNullException("s");
        NumberStyles style = styles ?? NumberStyles.Integer;
        ValidateStyle(style);
        if (scalar == "System.Char")
        {
            if (!attempt) { value = char.Parse(text!); return true; }
            bool ok = char.TryParse(text, out char c);
            value = c;
            return ok;
        }

        if (text is null)
        {
            value = PackBits(0);
            return false;
        }

        if ((style & AllowBinary) != 0)
        {
            int first = 0, last = text.Length;
            if ((style & NumberStyles.AllowLeadingWhite) != 0)
                while (first < last && IsParseWhitespace(text[first])) first++;
            int digits = first;
            bool overflow = false;
            ulong bits = 0;
            while (first < last && text[first] is '0' or '1')
            {
                overflow |= (bits & (1UL << (width - 1))) != 0;
                bits = ((bits << 1) | (uint)(text[first++] - '0')) & mask;
            }
            bool any = first != digits;
            if ((style & NumberStyles.AllowTrailingWhite) != 0)
                while (first < last && IsParseWhitespace(text[first])) first++;
            while (first < last && text[first] == '\0') first++;
            bool valid = any && first == last;
            if (valid && !overflow) { value = PackBits(bits); return true; }
            if (!attempt)
            {
                if (valid) throw new OverflowException();
                throw new FormatException("Input was not in a correct format.");
            }
            value = PackBits(0);
            return false;
        }

        // Delegate normal decimal/hex and culture handling to the same sized
        // primitive string overload, rather than parsing through double or long.
        switch (scalar)
        {
            case "System.Byte": return Use(text, byte.Parse, byte.TryParse, style, provider, attempt, out value);
            case "System.SByte": return Use(text, sbyte.Parse, sbyte.TryParse, style, provider, attempt, out value);
            case "System.Int16": return Use(text, short.Parse, short.TryParse, style, provider, attempt, out value);
            case "System.UInt16": return Use(text, ushort.Parse, ushort.TryParse, style, provider, attempt, out value);
            case "System.Int32": return Use(text, int.Parse, int.TryParse, style, provider, attempt, out value);
            case "System.UInt32": return Use(text, uint.Parse, uint.TryParse, style, provider, attempt, out value);
            case "System.Int64": return Use(text, long.Parse, long.TryParse, style, provider, attempt, out value);
            case "System.UInt64": return Use(text, ulong.Parse, ulong.TryParse, style, provider, attempt, out value);
            case "System.IntPtr":
                bool signedOK = width == 32 ? Use<int>(text, int.Parse, int.TryParse, style, provider, attempt, out value) :
                    Use<long>(text, long.Parse, long.TryParse, style, provider, attempt, out value);
                value = value is int i ? new IntPtr(i) : new IntPtr((long)value);
                return signedOK;
            case "System.UIntPtr":
                bool unsignedOK = width == 32 ? Use<uint>(text, uint.Parse, uint.TryParse, style, provider, attempt, out value) :
                    Use<ulong>(text, ulong.Parse, ulong.TryParse, style, provider, attempt, out value);
                value = value is uint u ? new UIntPtr(u) : new UIntPtr((ulong)value);
                return unsignedOK;
            default: throw new InvalidOperationException();
        }
    }

    private void ValidateStyle(NumberStyles style)
    {
        if (scalar == "System.Char") return; // Char's explicit interface slots do not inspect styles.
        if ((style & ~(NumberStyles.Any | NumberStyles.AllowHexSpecifier | AllowBinary)) != 0)
            throw new ArgumentException("An undefined NumberStyles value is being used.", "style");
        if ((style & NumberStyles.AllowHexSpecifier) != 0 && (style & ~(NumberStyles.AllowHexSpecifier | White)) != 0)
            throw new ArgumentException("With AllowHexSpecifier, only AllowLeadingWhite and AllowTrailingWhite are valid.", "style");
        if ((style & AllowBinary) != 0 && (style & ~(AllowBinary | White)) != 0)
            throw new ArgumentException("With AllowBinarySpecifier, only AllowLeadingWhite and AllowTrailingWhite are valid.", "style");
    }

    private static bool IsParseWhitespace(char c) => c == ' ' || c is >= '\t' and <= '\r';
    private delegate T Parse<T>(string text, NumberStyles style, IFormatProvider? provider);
    private delegate bool TryParse<T>(string text, NumberStyles style, IFormatProvider? provider, out T value);

    private static bool Use<T>(string text, Parse<T> parse, TryParse<T> tryParse,
        NumberStyles style, IFormatProvider? provider, bool attempt, out object value) where T : struct
    {
        if (!attempt) { value = parse(text, style, provider); return true; }
        bool success = tryParse(text, style, provider, out T parsed);
        value = parsed;
        return success;
    }
}
