using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using ManagedILInterpreter;
using S = ManagedILInterpreter.PortableStringOverloads;
using E = ManagedILInterpreter.PortableEncodingOverloads;

int comparisons = 0, failures = 0;
var random = new Random(4027);
char[] alphabet = ['a', 'A', 'c', 'e', 'é', '\u0301', 'I', 'i', 'İ', 'ı', ',', '-', '\t', '\r', '\n', '\u2003', '\u00a0', ' ', '\0', '\ud800', '\udc00'];
string[] corpus = ["", "  ", ",a,, ,b,c,", "a-a--a--", "\u2003 {dd} ", "ikiİ", "\0", "e\u0301", "é", "a\ud800\udc00b",
    .. Enumerable.Range(0, 210).Select(_ => new string(Enumerable.Range(0, random.Next(0, 60)).Select(_ => alphabet[random.Next(alphabet.Length)]).ToArray()))];
foreach (var culture in new[] { "en-US", "tr-TR", "zh-CN" })
{
    CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
    foreach (string text in corpus)
    {
        Same("TrimStart()", () => text.TrimStart(), () => S.TrimStart_Instance(text));
        Same("TrimEnd()", () => text.TrimEnd(), () => S.TrimEnd_Instance(text));
        foreach (char c in alphabet)
        {
            Same("Contains(char)", () => text.Contains(c), () => S.Contains_Instance(text, c));
            Same("StartsWith(char)", () => text.StartsWith(c), () => S.StartsWith_Instance(text, c));
            Same("EndsWith(char)", () => text.EndsWith(c), () => S.EndsWith_Instance(text, c));
            Same("Trim(char)", () => text.Trim(c), () => S.Trim_Instance(text, c));
            Same("TrimStart(char)", () => text.TrimStart(c), () => S.TrimStart_Instance(text, c));
            Same("TrimEnd(char)", () => text.TrimEnd(c), () => S.TrimEnd_Instance(text, c));
            foreach (var mode in Enum.GetValues<StringComparison>().Append((StringComparison)9))
            {
                Same($"IndexOf(char, comparison {mode})", () => text.IndexOf(c, mode), () => S.IndexOf_Instance(text, c, mode));
                Same("Contains(char, comparison)", () => text.Contains(c, mode), () => S.Contains_Instance(text, c, mode));
                string term = c.ToString();
                Same("Contains(string, comparison)", () => text.Contains(term, mode), () => S.Contains_Instance(text, term, mode));
            }
        }

        foreach (var options in new[] { StringSplitOptions.None, StringSplitOptions.RemoveEmptyEntries, StringSplitOptions.TrimEntries,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries, (StringSplitOptions)4, (StringSplitOptions)6 })
        {
            foreach (int count in new[] { -1, 0, 1, 2, 3, 4, 22, int.MaxValue })
            {
                foreach (char c in new[] { ',', '-', ' ', '\0', 'c' })
                    Same("Split(char, count, options)", () => text.Split(c, count, options), () => S.Split_Instance(text, c, count, options));
                foreach (string? s in new[] { null, "", ",", "--", "aa", "\0", "é", "e\u0301" })
                    Same("Split(string, count, options)", () => text.Split(s, count, options), () => S.Split_Instance(text, s, count, options));
                foreach (char[]? cs in new char[]?[] { null, [], [',', 'a', ' '], ['-'], ['\0'], ['\ud800', '\udc00'] })
                    Same("Split(char[], count, options)", () => text.Split(cs, count, options), () => S.Split_Instance(text, cs, count, options));
                foreach (string?[]? ss in new string?[]?[] { null, [], [null, ""], ["a", "aa"], ["aa", "a"], ["-", "--"], ["--", "-"],
                    ["a", ",", "é"], ["é", "\0", "e\u0301"] })
                    Same("Split(string[], count, options)", () => text.Split(ss, count, options), () => S.Split_Instance(text, ss, count, options));
            }
        }
    }
}

Encoding[] encodings = [Encoding.UTF8, Encoding.Unicode, Encoding.BigEndianUnicode, Encoding.ASCII, Encoding.Latin1,
    Encoding.UTF32, new UTF8Encoding(false, true), new UnicodeEncoding(true, false, true), new UTF32Encoding(true, false, true),
    Encoding.GetEncoding(20127, new EncoderReplacementFallback("<fallback>"), DecoderFallback.ExceptionFallback)];
foreach (Encoding encoding in encodings)
    foreach (string? input in corpus.Take(50).Append(null))
    {
        int n = input?.Length ?? 4;
        foreach (int start in new[] { -1, 0, 1, n / 2, n - 1, n, n + 1, int.MaxValue })
        foreach (int count in new[] { -1, 0, 1, n / 2, n, n + 1, int.MaxValue })
        {
            Same("encoded count", () => encoding.GetByteCount(input!, start, count), () => E.GetByteCount_Instance(encoding, input!, start, count));
            Same("encoded bytes", () => encoding.GetBytes(input!, start, count), () => E.GetBytes_Instance(encoding, input!, start, count));
        }
    }

foreach (int year in new[] { 0, 1, 10, 1899, 1900, 2000, 2026, 9999, 10000 })
foreach (int month in new[] { 0, 1, 2, 12, 13 })
foreach (int day in new[] { 0, 1, 28, 29, 30, 31, 32 })
foreach (int hour in new[] { 0, 12, 23, 24 })
foreach (int ms in new[] { -1, 0, 563, 999, 1000 })
foreach (int us in new[] { -1, 0, 567, 999, 1000 })
{
    foreach (var kind in Enum.GetValues<DateTimeKind>().Append((DateTimeKind)3))
        Same("DateTime(kind)", () => Shape(new DateTime(year, month, day, hour, 59, 59, ms, us, kind)),
            () => Shape(PortableDateTimeOverloads.Construct(year, month, day, hour, 59, 59, ms, us, kind)));
    Same("DateTime", () => Shape(new DateTime(year, month, day, hour, 59, 59, ms, us)),
        () => Shape(PortableDateTimeOverloads.Construct(year, month, day, hour, 59, 59, ms, us)));
    foreach (TimeSpan offset in new[] { TimeSpan.Zero, TimeSpan.FromHours(-14), TimeSpan.FromHours(14), TimeSpan.FromHours(15), TimeSpan.FromSeconds(2) })
        Same("DateTimeOffset", () => ShapeOffset(new DateTimeOffset(year, month, day, hour, 59, 59, ms, us, offset)),
            () => ShapeOffset(PortableDateTimeOffsetOverloads.Construct(year, month, day, hour, 59, 59, ms, us, offset)));
}
for (int i = 0; i < 30_000; i++)
{
    ulong hi = (ulong)random.NextInt64(), lo = (ulong)random.NextInt64();
    if ((i & 1) != 0) hi |= 0x8000000000000000;
    if ((i & 2) != 0) lo |= 0x8000000000000000;
    UInt128 raw = new(hi, lo);
    Same("reverse UInt128", () => BinaryPrimitives.ReverseEndianness(raw),
        () => { var p = PortableEndianOverloads.ReverseEndianness(new PortableUInt128(hi, lo)); return new UInt128(p.High, p.Low); });
    Same("reverse Int128", () => BinaryPrimitives.ReverseEndianness(unchecked((Int128)raw)),
        () => { var p = PortableEndianOverloads.ReverseEndianness(new PortableInt128(hi, lo)); return unchecked((Int128)new UInt128(p.High, p.Low)); });
    Same("reverse native signed", () => BinaryPrimitives.ReverseEndianness(unchecked((nint)lo)),
        () => PortableEndianOverloads.ReverseEndianness(unchecked((nint)lo)));
    Same("reverse native unsigned", () => BinaryPrimitives.ReverseEndianness(unchecked((nuint)lo)),
        () => PortableEndianOverloads.ReverseEndianness(unchecked((nuint)lo)));
}
Console.WriteLine($"Portable scalar overload oracle: {comparisons} comparisons, {failures} failures.");
return failures == 0 ? 0 : 1;

static (long, DateTimeKind) Shape(DateTime value) => (value.Ticks, value.Kind);
static (long, long, long) ShapeOffset(DateTimeOffset value) => (value.Ticks, value.UtcTicks, value.Offset.Ticks);
void Same(string key, Func<object?> framework, Func<object?> portable)
{
    comparisons++;
    object? a = Outcome(framework), b = Outcome(portable);
    bool equal = (a, b) switch
    {
        (string[] x, string[] y) => x.SequenceEqual(y),
        (byte[] x, byte[] y) => x.AsSpan().SequenceEqual(y),
        _ => Equals(a, b)
    };
    if (!equal && ++failures <= 50)
        Console.Error.WriteLine($"{key}: {Describe(a)} != {Describe(b)}");
}
static string Describe(object? x) => x is string[] a ? "[" + string.Join("|", a.Select(i => i.Replace("\n", "\\n"))) + "]" : x?.ToString() ?? "null";
static object? Outcome(Func<object?> run)
{
    try { return run(); }
    catch (Exception e)
    {
        // Match both the validation precedence and argument name, independent
        // of the runtime's localizations and type-specific error wording.
        return (e.GetType(), (e as ArgumentException)?.ParamName);
    }
}
