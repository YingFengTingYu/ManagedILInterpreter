using System;
using System.Globalization;
using System.Reflection;
using System.Text;

namespace ManagedILInterpreter;

#if NETSTANDARD2_0
internal static class PortableCollation
{
    private delegate int IndexOfWithLength(CompareInfo self, ReadOnlySpan<char> source, ReadOnlySpan<char> value, CompareOptions options, out int matchLength);
    private static readonly IndexOfWithLength? NativeIndexOf = GetNativeIndexOf();

    private static IndexOfWithLength? GetNativeIndexOf()
    {
        var method = typeof(CompareInfo).GetMethod("IndexOf", BindingFlags.Instance | BindingFlags.Public, null,
            new[] { typeof(ReadOnlySpan<char>), typeof(ReadOnlySpan<char>), typeof(CompareOptions), typeof(int).MakeByRefType() }, null);
        return method == null ? null : (IndexOfWithLength)method.CreateDelegate(typeof(IndexOfWithLength));
    }

    public static int IndexOf(string source, string value, int start, CompareInfo culture, CompareOptions options, out int matched, Action? charge = null)
    {
        if (NativeIndexOf is not null)
        {
            int position = NativeIndexOf(culture, source.AsSpan(start), value.AsSpan(), options, out matched);
            return position < 0 ? -1 : start + position;
        }
        return IndexOfFallback(source, value, start, culture, options, out matched, charge);
    }

    // The older CompareInfo returns only the starting index. Recover the consumed
    // length using the same comparer, including combining marks in that match.
    internal static int IndexOfFallback(string source, string value, int start, CompareInfo culture, CompareOptions options, out int matched, Action? charge = null)
    {
        int position = culture.IndexOf(source, value, start, options);
        matched = 0;
        if (position < 0 || value.Length == 0) return position;
        if (options is CompareOptions.Ordinal or CompareOptions.OrdinalIgnoreCase)
        {
            matched = value.Length;
            return position;
        }
        if (culture.Compare(string.Empty, value, options) == 0) return position;
        int remaining = source.Length - position;
        for (int length = 1; length <= remaining; length++)
        {
            if ((length & 63) == 0) charge?.Invoke();
            if (culture.Compare(source, position, length, value, 0, value.Length, options) != 0) continue;
            matched = length;
            while (matched < remaining)
            {
                if ((matched & 63) == 0) charge?.Invoke();
                int end = position + matched;
                switch (CharUnicodeInfo.GetUnicodeCategory(source, end))
                {
                    case UnicodeCategory.NonSpacingMark:
                    case UnicodeCategory.SpacingCombiningMark:
                    case UnicodeCategory.EnclosingMark:
                        break;
                    default: return position;
                }
                int units = char.IsSurrogatePair(source, end) ? 2 : 1;
                if (culture.Compare(source, position, matched + units, value, 0, value.Length, options) != 0) break;
                matched += units;
            }
            return position;
        }

        return -1;
    }

    public static string Replace(string source, string oldValue, string? newValue, CompareInfo culture, CompareOptions options, int maximum, Action tick, Func<Exception> overflow)
    {
        int start = 0;
        StringBuilder? result = null;
        int newLength = newValue?.Length ?? 0;
        long total = source.Length;
        while (start < source.Length)
        {
            int index = IndexOf(source, oldValue, start, culture, options, out int matched, tick);
            if (index < 0 || matched == 0) break;
            tick();
            total += newLength - matched;
            if (total > maximum) throw overflow();
            result ??= new StringBuilder(Math.Min(maximum, source.Length));
            result.Append(source, start, index - start);
            result.Append(newValue);
            start = index + matched;
        }
        if (result is null) return source;
        result.Append(source, start, source.Length - start);
        return result.ToString();
    }
}
#endif
