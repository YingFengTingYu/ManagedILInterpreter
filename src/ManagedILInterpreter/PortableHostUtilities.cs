using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;
#if !NETSTANDARD2_0
using System.Text.Unicode;
#endif

namespace ManagedILInterpreter;

internal static class PortableHostUtilities
{
    public static int ArrayMaxLength =>
#if NETSTANDARD2_0
        0x7FFFFFC7;
#else
        Array.MaxLength;
#endif

    public static bool TryEnsureSufficientExecutionStack()
    {
#if NETSTANDARD2_0
        try { RuntimeHelpers.EnsureSufficientExecutionStack(); return true; }
        catch (InsufficientExecutionStackException) { return false; }
#else
        return RuntimeHelpers.TryEnsureSufficientExecutionStack();
#endif
    }

#if NETSTANDARD2_0
    internal delegate void SpanWriter<T>(Span<char> destination, T state);
    public static string CreateString<T>(int length, T state, SpanWriter<T> action)
    {
        PortableHostGuards.ThrowIfNull(action);
        PortableHostGuards.ThrowIfNegative(length);
        if (length == 0) return string.Empty;
        var storage = new char[length];
        action(storage, state);
        return new string(storage);
    }
#else
    public static string CreateString<T>(int length, T state, SpanAction<char, T> action) =>
        string.Create(length, state, action);
#endif

    public static bool IsDateOrTimeOnly(object value)
    {
#if NETSTANDARD2_0
        Type type = value.GetType();
        return type.Assembly == typeof(DateTime).Assembly && type.FullName is "System.DateOnly" or "System.TimeOnly";
#else
        return value is DateOnly or TimeOnly;
#endif
    }

    public static long Clamp(long value, long min, long max)
    {
#if NETSTANDARD2_0
        if (min > max) throw new ArgumentException("The lower limit is greater than the upper limit.");
        return value < min ? min : value > max ? max : value;
#else
        return Math.Clamp(value, min, max);
#endif
    }

    public static unsafe string StringFromSpan(ReadOnlySpan<char> chars)
    {
#if NETSTANDARD2_0
        if (chars.IsEmpty) return string.Empty;
        fixed (char* start = chars) return new string(start, 0, chars.Length);
#else
        return new string(chars);
#endif
    }

    public static bool IsAscii(char c) => c <= '\x7f';
    public static bool IsAsciiDigit(char c) => c is >= '0' and <= '9';
    public static bool IsAsciiLetterLower(char c) => c is >= 'a' and <= 'z';
    public static bool IsAsciiLetterUpper(char c) => c is >= 'A' and <= 'Z';
    public static bool IsAsciiLetter(char c) => IsAsciiLetterUpper(c) || IsAsciiLetterLower(c);
    public static bool IsAsciiLetterOrDigit(char c) => IsAsciiLetter(c) || IsAsciiDigit(c);

    // This call shape is used for guest number formatting: reject invalid input and
    // treat this buffer as the final input. Avoid the allocating string/byte conversions.
    public static OperationStatus Utf8FromUtf16(ReadOnlySpan<char> input, Span<byte> output, out int read, out int written)
    {
#if NETSTANDARD2_0
        read = written = 0;
        while (read < input.Length)
        {
            char first = input[read];
            int scalar = first;
            int width = 1;
            if (char.IsSurrogate(first))
            {
                if (!char.IsHighSurrogate(first) || read + 1 >= input.Length || !char.IsLowSurrogate(input[read + 1]))
                    return OperationStatus.InvalidData;
                scalar = ((first - 0xd800) << 10) + (input[read + 1] - 0xdc00) + 0x10000;
                width = 2;
            }
            int count = scalar < 0x80 ? 1 : scalar < 0x800 ? 2 : scalar < 0x10000 ? 3 : 4;
            if (count > output.Length - written) return OperationStatus.DestinationTooSmall;
            if (count == 1)
                output[written] = (byte)scalar;
            else
            {
                int remaining = count - 1;
                output[written] = (byte)(((0xFF << (8 - count)) & 0xFF) | (scalar >> (6 * remaining)));
                for (int i = 1; i < count; i++)
                    output[written + i] = (byte)(0x80 | ((scalar >> (6 * (remaining - i))) & 0x3F));
            }
            read += width;
            written += count;
        }
        return OperationStatus.Done;
#else
        return Utf8.FromUtf16(input, output, out read, out written, replaceInvalidSequences: false, isFinalBlock: true);
#endif
    }

    public static ReadOnlyMemory<char> StringAsMemory(string? text, Index startIndex)
    {
#if NETSTANDARD2_0
        if (text == null)
        {
            if (!startIndex.Equals(Index.Start)) throw new ArgumentNullException(nameof(text));
            return default;
        }
        int start = startIndex.GetOffset(text.Length);
        if ((uint)start > (uint)text.Length) throw new ArgumentOutOfRangeException();
        return MemoryExtensions.AsMemory(text, start);
#else
        return text.AsMemory(startIndex);
#endif
    }

    public static ReadOnlyMemory<char> StringAsMemory(string? text, Range range)
    {
#if NETSTANDARD2_0
        if (text == null)
        {
            if (!range.Start.Equals(Index.Start) || !range.End.Equals(Index.Start)) throw new ArgumentNullException(nameof(text));
            return default;
        }
        var (start, length) = range.GetOffsetAndLength(text.Length);
        return MemoryExtensions.AsMemory(text, start, length);
#else
        return text.AsMemory(range);
#endif
    }

#if NETSTANDARD2_0
    public static string[] Split(this string text, ReadOnlySpan<char> separator) => text.Split(separator.ToArray());

    public static string[] Split(this string text, char separator, StringSplitOptions options) =>
        text.Split(new[] { separator }, options);

    public static void CopyTo(this string source, Span<char> destination) => source.AsSpan().CopyTo(destination);

    public static bool ContainsAnyExceptInRange(this ReadOnlySpan<char> value, char lowInclusive, char highInclusive)
    {
        foreach (char c in value)
            if (c < lowInclusive || c > highInclusive) return true;
        return false;
    }

    public static int IndexOfAnyExcept(this Span<byte> buffer, byte value)
    {
        for (int i = 0; i < buffer.Length; i++)
            if (buffer[i] != value) return i;
        return -1;
    }

    public static HashSet<T> ToHashSet<T>(this IEnumerable<T> source, IEqualityComparer<T>? comparer = null)
    {
        PortableHostGuards.ThrowIfNull(source);
        return new HashSet<T>(source, comparer);
    }

    public static IEnumerable<T> DistinctBy<T, TKey>(this IEnumerable<T> source, Func<T, TKey> keySelector, IEqualityComparer<TKey>? comparer = null)
    {
        PortableHostGuards.ThrowIfNull(source);
        PortableHostGuards.ThrowIfNull(keySelector);
        return Enumerate();
        IEnumerable<T> Enumerate()
        {
            var keys = new HashSet<TKey>(comparer);
            foreach (T item in source)
                if (keys.Add(keySelector(item))) yield return item;
        }
    }

    public static T SingleOrDefault<T>(this IEnumerable<T> source, T defaultValue)
    {
        PortableHostGuards.ThrowIfNull(source);
        if (source is IList<T> list)
            return list.Count switch { 0 => defaultValue, 1 => list[0], _ => throw new InvalidOperationException("Sequence contains more than one element") };
        using var items = source.GetEnumerator();
        if (!items.MoveNext()) return defaultValue;
        T single = items.Current;
        if (items.MoveNext()) throw new InvalidOperationException("Sequence contains more than one element");
        return single;
    }

    public static T SingleOrDefault<T>(this IEnumerable<T> source, Func<T, bool> predicate, T defaultValue)
    {
        PortableHostGuards.ThrowIfNull(source);
        PortableHostGuards.ThrowIfNull(predicate);
        using var items = source.GetEnumerator();
        while (items.MoveNext())
        {
            T single = items.Current;
            if (!predicate(single)) continue;
            while (items.MoveNext())
                if (predicate(items.Current)) throw new InvalidOperationException("Sequence contains more than one matching element");
            return single;
        }
        return defaultValue;
    }
#endif
}
