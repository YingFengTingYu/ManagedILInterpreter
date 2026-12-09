// Adapted from dotnet/runtime v10.0.15, Number.Parsing.Common.cs and
// NumberFormatInfo.cs. MIT license in licenses/DotNetRuntime/LICENSE.TXT.
using System.Globalization;

namespace ManagedILInterpreter;

// A bounded significant-digit buffer and decimal point position. Lexing never
// allocates storage proportional to an exponent specified by guest text.
internal static class PortableNumberLexer
{
    internal readonly record struct Parts(int Count, long Scale, bool Negative, bool NonZeroTail, bool DecimalPoint);

    internal static NumberStyles Utf8DecimalStyle(NumberStyles style)
    {
        const NumberStyles binary = (NumberStyles)1024;
        const NumberStyles white = NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite;
        if ((style & ~(NumberStyles.Any | NumberStyles.AllowHexSpecifier | binary)) != 0 ||
            (style & NumberStyles.AllowHexSpecifier) != 0 && (style & ~(NumberStyles.AllowHexSpecifier | white)) != 0 ||
            (style & binary) != 0 && (style & ~(binary | white)) != 0)
            throw new ArgumentException("Invalid number style.", nameof(style));
        // .NET validates the integer-style flag set, then invokes a base-ten
        // lexer even if the caller supplied the hex or binary flag.
        return style & ~(NumberStyles.AllowHexSpecifier | binary);
    }

    public static bool TryRead(string input, NumberStyles styles, NumberFormatInfo info, Span<byte> digits, out Parts parts, bool utf8 = false)
    {
        parts = default;
        int index = 0;
        bool hasSign = false, parens = false, negative = false, sawCurrency = false;
        bool currency = (styles & NumberStyles.AllowCurrencySymbol) != 0;
        string symbol = currency ? info.CurrencySymbol : "";
        string decimalPoint = currency ? info.CurrencyDecimalSeparator : info.NumberDecimalSeparator;
        string group = currency ? info.CurrencyGroupSeparator : info.NumberGroupSeparator;
        char Current() => index < input.Length ? input[index] : '\0';
        bool Allows(NumberStyles flag) => (styles & flag) != 0;
        bool Token(string text) => Match(input, ref index, text, looseSpace: !utf8);

        while (index < input.Length)
        {
            char ch = Current();
            if (Allows(NumberStyles.AllowLeadingWhite) && IsWhite(ch) &&
                (!hasSign || sawCurrency || info.NumberNegativePattern == 2))
            {
                index++;
            }
            else if (!hasSign && Allows(NumberStyles.AllowLeadingSign) && ReadSign(input, ref index, info, out negative, looseSpace: !utf8))
            {
                hasSign = true;
            }
            else if (!hasSign && ch == '(' && Allows(NumberStyles.AllowParentheses))
            {
                hasSign = parens = negative = true;
                index++;
            }
            else if (Token(symbol))
            {
                sawCurrency = true;
                symbol = "";
            }
            else break;
        }

        int significant = 0, lastNonzero = 0;
        long scale = 0;
        bool sawDigit = false, decimalSeen = false;
        while (index < input.Length)
        {
            char ch = Current();
            if (IsDigit(ch))
            {
                sawDigit = true;
                if (ch != '0' || significant != 0)
                {
                    if (significant < digits.Length) digits[significant] = (byte)(ch - '0');
                    significant++;
                    if (ch != '0') lastNonzero = significant;
                    if (!decimalSeen) scale++;
                }
                else if (decimalSeen)
                {
                    scale--;
                }
                index++;
            }
            else if (!decimalSeen && Allows(NumberStyles.AllowDecimalPoint) &&
                (Token(decimalPoint) ||
                 currency && !sawCurrency && Token(info.NumberDecimalSeparator)))
            {
                decimalSeen = true;
            }
            else if (!(sawDigit && !decimalSeen && Allows(NumberStyles.AllowThousands) &&
                (Token(group) ||
                 currency && !sawCurrency && Token(info.NumberGroupSeparator))))
            {
                break;
            }
        }

        if (!sawDigit) return false;
        if (Current() is 'E' or 'e' && Allows(NumberStyles.AllowExponent))
        {
            int previous = index++;
            ReadSign(input, ref index, info, out bool negativeExponent, looseSpace: !utf8);
            if (!IsDigit(Current())) index = previous;
            else
            {
                long exp = 0;
                while (IsDigit(Current()))
                {
                    exp = Math.Min(2_147_483_648L, 10 * exp + input[index++] - '0');
                }
                scale += negativeExponent ? -exp : exp;
            }
        }

        while (index < input.Length)
        {
            char ch = Current();
            if (Allows(NumberStyles.AllowTrailingWhite) && IsWhite(ch)) index++;
            else if (!hasSign && Allows(NumberStyles.AllowTrailingSign) && ReadSign(input, ref index, info, out negative, looseSpace: !utf8))
                hasSign = true;
            else if (parens && ch == ')') { parens = false; index++; }
            else if (Token(symbol)) symbol = "";
            else break;
        }
        if (parens) return false;
        while (index < input.Length && Current() == '\0') index++;
        if (index != input.Length) return false;
        parts = new Parts(Math.Min(lastNonzero, digits.Length), lastNonzero == 0 ? 0 : scale, negative,
            lastNonzero > digits.Length, decimalSeen);
        return true;
    }

    private static bool ReadSign(string input, ref int index, NumberFormatInfo info, out bool negative, bool looseSpace)
    {
        negative = false;
        if (Match(input, ref index, info.PositiveSign, looseSpace)) return true;
        string sign = info.NegativeSign;
        if (Match(input, ref index, sign, looseSpace))
        {
            negative = true;
            return true;
        }
        if (index < input.Length && input[index] == '-' && sign.Length == 1 &&
            sign[0] is '\u2012' or '\u207B' or '\u208B' or '\u2212' or '\u2796' or '\uFE63' or '\uFF0D')
        {
            index++;
            negative = true;
            return true;
        }
        return false;
    }

    private static bool Match(string input, ref int index, string token, bool looseSpace)
    {
        if (token.Length == 0 || token[0] == '\0') return false;
        int n = 0;
        while (n < token.Length && token[n] != '\0')
        {
            if (index + n >= input.Length) return false;
            char actual = input[index + n], expected = token[n];
            if (actual != expected && !(looseSpace && actual == ' ' && expected is '\u00a0' or '\u202f')) return false;
            n++;
        }
        index += n;
        return true;
    }

    private static bool IsWhite(char c) => c == ' ' || c is >= '\t' and <= '\r';
    private static bool IsDigit(char c) => c is >= '0' and <= '9';
}
