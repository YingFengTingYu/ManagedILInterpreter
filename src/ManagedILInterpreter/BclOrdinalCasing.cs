using System.Text;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        // Ordinal casing keeps the Latin small letter long s distinct from ASCII S.
        private static char OrdinalUpper(char value) => value == '\u017F' ? value : char.ToUpperInvariant(value);

        private static char OrdinalCase(char value, bool upper)
        {
            if (upper)
            {
                return OrdinalUpper(value);
            }

            char lower = char.ToLowerInvariant(value);
            // Ordinal lower casing preserves the class defined by ordinal upper casing.
            return lower == value || OrdinalUpper(value) == OrdinalUpper(lower) ? lower : value;
        }

        private static string OrdinalCase(ManagedVm vm, string text, bool upper)
        {
            if (text.Length == 0)
            {
                return string.Empty;
            }

            vm.ChargeBlock(text.Length);
            int start = 0;
            while (start < text.Length && PortableHostUtilities.IsAscii(text[start]) &&
                !(upper ? PortableHostUtilities.IsAsciiLetterLower(text[start]) : PortableHostUtilities.IsAsciiLetterUpper(text[start])))
            {
                start++;
            }

            if (start == text.Length)
            {
                return text;
            }

            // The CLR allocates when it reaches non-ASCII input, even if its contents stay the same.
            return PortableHostUtilities.CreateString(text.Length, (text, upper, start), static (output, state) =>
            {
                state.text.AsSpan(0, state.start).CopyTo(output);
                OrdinalCase(state.text.AsSpan(state.start), output[state.start..], state.upper);
            });
        }

        private static void OrdinalCase(ReadOnlySpan<char> source, Span<char> destination, bool upper)
        {
            for (int i = 0; i < source.Length; i++)
            {
                char value = source[i];
                if (char.IsHighSurrogate(value) && i + 1 < source.Length &&
                    Rune.TryCreate(value, source[i + 1], out var rune))
                {
                    OrdinalCase(rune, upper).EncodeToUtf16(destination[i..]);
                    i++;
                }
                else
                {
                    destination[i] = OrdinalCase(value, upper);
                }
            }
        }

        private static Rune OrdinalCase(Rune rune, bool upper) => rune.IsBmp
            ? new Rune(OrdinalCase((char)rune.Value, upper))
            : OrdinalSupplementaryCase(rune, upper);

        private static Rune OrdinalSupplementaryCase(Rune rune, bool upper)
        {
            int value = rune.Value;
            // .NET 11 uses CharUnicodeInfo's supplementary simple mappings. The OS
            // can have a different Unicode version, so Rune.ToUpperInvariant is insufficient.
            // https://github.com/dotnet/runtime/blob/v11.0.0/src/libraries/System.Private.CoreLib/src/System/Globalization/SurrogateCasing.cs
            int delta = (upper, value) switch
            {
                (true, >= 0x10428 and <= 0x1044F or >= 0x104D8 and <= 0x104FB) => -40,
                (true, >= 0x10597 and <= 0x105A1 or >= 0x105A3 and <= 0x105B1 or
                    >= 0x105B3 and <= 0x105B9 or >= 0x105BB and <= 0x105BC) => -39,
                (true, >= 0x10CC0 and <= 0x10CF2) => -64,
                (true, >= 0x10D70 and <= 0x10D85 or >= 0x118C0 and <= 0x118DF or >= 0x16E60 and <= 0x16E7F) => -32,
                (true, >= 0x1E922 and <= 0x1E943) => -34,
                (false, >= 0x10400 and <= 0x10427 or >= 0x104B0 and <= 0x104D3) => 40,
                (false, >= 0x10570 and <= 0x1057A or >= 0x1057C and <= 0x1058A or
                    >= 0x1058C and <= 0x10592 or >= 0x10594 and <= 0x10595) => 39,
                (false, >= 0x10C80 and <= 0x10CB2) => 64,
                (false, >= 0x10D50 and <= 0x10D65 or >= 0x118A0 and <= 0x118BF or >= 0x16E40 and <= 0x16E5F) => 32,
                (false, >= 0x1E900 and <= 0x1E921) => 34,
                _ => 0
            };
            if (delta == 0)
            {
                return rune;
            }

            var mapped = new Rune(value + delta);
            Span<char> original = stackalloc char[2];
            Span<char> candidate = stackalloc char[2];
            rune.EncodeToUtf16(original);
            mapped.EncodeToUtf16(candidate);
            // NLS can preserve a supplementary value even when a simple mapping exists.
            return ((ReadOnlySpan<char>)original).Equals(candidate, StringComparison.OrdinalIgnoreCase) ? mapped : rune;
        }
    }
}
