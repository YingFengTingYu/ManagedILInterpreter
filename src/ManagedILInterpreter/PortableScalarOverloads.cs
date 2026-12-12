using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace ManagedILInterpreter;

// Adapters for newer overloads on existing .NET Standard host types. Parameter
// names/defaults intentionally match the corresponding guest metadata rows.
internal static class PortableStringOverloads
{
    public static bool Contains_Instance(string self, string value, StringComparison comparisonType) =>
        self.IndexOf(value, comparisonType) >= 0;

    public static bool Contains_Instance(string self, char value) => self.IndexOf(value) >= 0;

    public static bool Contains_Instance(string self, char value, StringComparison comparisonType) =>
        IndexOf_Instance(self, value, comparisonType) >= 0;

    public static int IndexOf_Instance(string self, char value, StringComparison comparisonType) =>
        comparisonType == StringComparison.Ordinal ? self.IndexOf(value) : self.IndexOf(value.ToString(), comparisonType);

    public static bool StartsWith_Instance(string self, char value) => self.Length != 0 && self[0] == value;
    public static bool EndsWith_Instance(string self, char value) => self.Length != 0 && self[self.Length - 1] == value;

    public static string Trim_Instance(string self, char trimChar) => self.Trim(new[] { trimChar });
    public static string TrimStart_Instance(string self) => self.TrimStart(Array.Empty<char>());
    public static string TrimEnd_Instance(string self) => self.TrimEnd(Array.Empty<char>());
    public static string TrimStart_Instance(string self, char trimChar) => self.TrimStart(new[] { trimChar });
    public static string TrimEnd_Instance(string self, char trimChar) => self.TrimEnd(new[] { trimChar });

    public static string[] Split_Instance(string self, char separator, StringSplitOptions options = StringSplitOptions.None) =>
        SplitCore(self, separator, null, int.MaxValue, options);

    public static string[] Split_Instance(string self, char separator, int count, StringSplitOptions options = StringSplitOptions.None) =>
        SplitCore(self, separator, null, count, options);

    public static string[] Split_Instance(string self, string? separator, StringSplitOptions options = StringSplitOptions.None) =>
        SplitCore(self, default, separator ?? string.Empty, int.MaxValue, options);

    public static string[] Split_Instance(string self, string? separator, int count, StringSplitOptions options = StringSplitOptions.None) =>
        SplitCore(self, default, separator ?? string.Empty, count, options);

    // The TrimEntries bit does not exist on old hosts. In the bounded case,
    // skipped empty entries do not consume the final slot or the useful tail.
    private static string[] SplitCore(string source, char single, string? separator, int count, StringSplitOptions options)
    {
        return Scan(source, count, options, (int pos, out int width) =>
        {
            width = separator?.Length ?? 1;
            return width == 0 ? -1 : separator is null ? source.IndexOf(single, pos) : source.IndexOf(separator, pos, StringComparison.Ordinal);
        });
    }

    public static string[] Split_Instance(string self, params char[]? separator) =>
        self.Split(separator);

    public static string[] Split_Instance(string self, char[]? separator, int count) =>
        self.Split(separator, count);

    public static string[] Split_Instance(string self, char[]? separator, StringSplitOptions options) =>
        Split_Instance(self, separator, int.MaxValue, options);

    public static string[] Split_Instance(string self, char[]? separator, int count, StringSplitOptions options)
    {
        if (((int)options & 2) == 0) return self.Split(separator, count, options);
        return Scan(self, count, options, (int pos, out int width) =>
        {
            width = 1;
            if (separator is { Length: > 0 }) return self.IndexOfAny(separator, pos);
            for (int i = pos; i < self.Length; i++) if (char.IsWhiteSpace(self[i])) return i;
            return -1;
        });
    }

    public static string[] Split_Instance(string self, string?[]? separator, StringSplitOptions options) =>
        Split_Instance(self, separator, int.MaxValue, options);

    public static string[] Split_Instance(string self, string?[]? separator, int count, StringSplitOptions options)
    {
        if (((int)options & 2) == 0) return self.Split(separator!, count, options);
        if (separator == null || separator.Length == 0) return Split_Instance(self, (char[]?)null, count, options);
        return Scan(self, count, options, (int pos, out int width) =>
        {
            for (int i = pos; i < self.Length; i++)
                foreach (string? term in separator)
                    if (!string.IsNullOrEmpty(term) && term!.Length <= self.Length - i &&
                        string.CompareOrdinal(self, i, term, 0, term.Length) == 0)
                    {
                        width = term.Length;
                        return i;
                    }

            width = 0;
            return -1;
        });
    }

    private delegate int FindSeparator(int start, out int width);

    private static string[] Scan(string source, int count, StringSplitOptions options, FindSeparator find)
    {
        const StringSplitOptions trimEntries = (StringSplitOptions)2;
        PortableArgumentGuard.Check(count, nameof(count), includeZero: false);
        if ((options & ~(StringSplitOptions.RemoveEmptyEntries | trimEntries)) != 0)
            throw new ArgumentException("Value of flags is invalid.", nameof(options));
        if (count == 0) return Array.Empty<string>();

        bool trim = (options & trimEntries) != 0;
        bool remove = (options & StringSplitOptions.RemoveEmptyEntries) != 0;
        var result = new List<string>(Math.Min(count, 8));
        int pos = 0;
        while (count > 1 && pos < source.Length)
        {
            int next = find(pos, out int width);
            if (next < 0) break;
            var item = Part(source, pos, next - pos, trim);
            if (result.Count == count - 1)
            {
                if (!remove || item.Length != 0) break;
            }
            else if (!remove || item.Length != 0) result.Add(item);
            pos = next + width;
        }

        var tail = Part(source, pos, source.Length - pos, trim);
        if (!remove || tail.Length != 0) result.Add(tail);
        return result.ToArray();
    }

    private static string Part(string value, int start, int length, bool trim)
    {
        if (trim)
        {
            int end = start + length;
            while (start < end && char.IsWhiteSpace(value[start])) start++;
            while (end > start && char.IsWhiteSpace(value[end - 1])) end--;
            length = end - start;
        }
        return value.Substring(start, length);
    }
}

internal static class PortableEncodingOverloads
{
    public static unsafe int GetByteCount_Instance(Encoding self, string s, int index, int count)
    {
        Validate(s, index, count);
        fixed (char* input = s)
            return self.GetByteCount(input + index, count);
    }

    public static unsafe byte[] GetBytes_Instance(Encoding self, string s, int index, int count)
    {
        Validate(s, index, count);
        fixed (char* input = s)
        {
            int required = self.GetByteCount(input + index, count);
            if (required == 0) return Array.Empty<byte>();
            byte[] result = new byte[required];
            fixed (byte* output = result)
                self.GetBytes(input + index, count, output, required);
            return result;
        }
    }

    private static void Validate(string s, int index, int count)
    {
        if (s is null) throw new ArgumentNullException(nameof(s));
        PortableArgumentGuard.Check(index, nameof(index), includeZero: false);
        PortableArgumentGuard.Check(count, nameof(count), includeZero: false);
        if (index > s.Length - count)
            throw new ArgumentOutOfRangeException(nameof(index), index, $"index ('{index}') must be less than or equal to '{s.Length - count}'.");
    }
}

internal static class PortableDateTimeOverloads
{
    public static DateTime Construct(int year, int month, int day, int hour, int minute, int second, int millisecond, int microsecond) =>
        Construct(year, month, day, hour, minute, second, millisecond, microsecond, DateTimeKind.Unspecified);

    public static DateTime Construct(int year, int month, int day, int hour, int minute, int second, int millisecond, int microsecond, DateTimeKind kind)
    {
        var basis = new DateTime(year, month, day, hour, minute, second, millisecond, kind);
        return basis.AddTicks(MicrosecondTicks(microsecond));
    }

    internal static int MicrosecondTicks(int microsecond)
    {
        if ((uint)microsecond >= 1000)
            throw new ArgumentOutOfRangeException(nameof(microsecond), "Valid values are between 0 and 999, inclusive.");
        return microsecond * 10;
    }
}

internal static class PortableDateTimeOffsetOverloads
{
    public static DateTimeOffset Construct(int year, int month, int day, int hour, int minute, int second, int millisecond, int microsecond, TimeSpan offset)
    {
        var basis = new DateTimeOffset(year, month, day, hour, minute, second, millisecond, offset);
        return basis.AddTicks(PortableDateTimeOverloads.MicrosecondTicks(microsecond));
    }
}

internal static class PortableEndianOverloads
{
    public static nint ReverseEndianness(nint value) => IntPtr.Size == 4
        ? (nint)BinaryPrimitives.ReverseEndianness((int)value) : (nint)BinaryPrimitives.ReverseEndianness((long)value);

    public static nuint ReverseEndianness(nuint value) => UIntPtr.Size == 4
        ? (nuint)BinaryPrimitives.ReverseEndianness((uint)value) : (nuint)BinaryPrimitives.ReverseEndianness((ulong)value);

#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_WIDE_STORAGE
    public static PortableInt128 ReverseEndianness(PortableInt128 value) =>
        new(BinaryPrimitives.ReverseEndianness(value.Low), BinaryPrimitives.ReverseEndianness(value.High));

    public static PortableUInt128 ReverseEndianness(PortableUInt128 value) =>
        new(BinaryPrimitives.ReverseEndianness(value.Low), BinaryPrimitives.ReverseEndianness(value.High));
#else
    public static Int128 ReverseEndianness(Int128 value) => unchecked((Int128)ReverseEndianness((UInt128)value));

    public static UInt128 ReverseEndianness(UInt128 value) => new(
        BinaryPrimitives.ReverseEndianness(unchecked((ulong)value)),
        BinaryPrimitives.ReverseEndianness((ulong)(value >> 64)));
#endif
}
