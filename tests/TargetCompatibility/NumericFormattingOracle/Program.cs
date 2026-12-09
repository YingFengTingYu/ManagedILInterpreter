using System.Globalization;
using System.Numerics;
using System.Text;
using ManagedILInterpreter;
using P = ManagedILInterpreter.PortableNumericFormatting;

var formatErrors = new SortedDictionary<string, (int Count, string Example)>();
int total = 0;
var random = new Random(443);
var info = CultureInfo.InvariantCulture.NumberFormat;
var foreign = CultureInfo.GetCultureInfo("fr-FR").NumberFormat;
var custom = (NumberFormatInfo)info.Clone();
custom.NegativeSign = "−"; custom.PositiveSign = "＋"; custom.NumberDecimalSeparator = "٫";
custom.NumberGroupSeparator = "·"; custom.CurrencySymbol = "🧪"; custom.PercentSymbol = "pct";
custom.NaNSymbol = "n/a"; custom.PositiveInfinitySymbol = "∞"; custom.NegativeInfinitySymbol = "−∞";
string?[] standards = [null, "", "G", "G0", "g1", "G2", "G3", "g4", "G5", "G9", "G40", "R", "R1", "r3", "E", "e0", "E3",
    "e18", "F", "F0", "F6", "F30", "P", "p1", "N", "n0", "n2", "C", "c0", "D", "D1", "D12", "x", "X", "X2",
    "X36", "b", "B", "B1", "b7", "B150", "Q", "0", "#", "0.000000000", "#,##0.###", "0.000E+000",
    "0.00;(0.00);zero", "0.00%;neg 0.00%;zero", "'v='0.##########", "G2\0junk", "\0F"];

for (int i = 0; i <= ushort.MaxValue; i++)
{
    Half h = BitConverter.UInt16BitsToHalf((ushort)i);
    PortableHalf p = PortableHalf.FromBits((ushort)i);
    foreach (string? format in standards)
        Same("Half", i.ToString("X4"), format, () => h.ToString(format, info), () => P.FormatHalf(p, format, info));
    if ((i & 31) == 0)
    {
        foreach (string? format in standards)
        {
            Same("Half fr", i.ToString("X4"), format, () => h.ToString(format, foreign), () => P.FormatHalf(p, format, foreign));
            Same("Half custom", i.ToString("X4"), format, () => h.ToString(format, custom), () => P.FormatHalf(p, format, custom));
        }
    }
}

BigInteger[] edges = [0, 1, -1, 2, -2, 3, 7, 8, 9, -8, -9, 15, 16, -16, -17, 25, 35, 95, 9995, -9995,
    int.MaxValue, int.MinValue, uint.MaxValue, long.MinValue, long.MaxValue, ulong.MaxValue,
    (BigInteger)Int128.MinValue, (BigInteger)Int128.MaxValue, (BigInteger)UInt128.MaxValue];
for (int i = 0; i < 2100; i++)
{
    ulong low = unchecked((ulong)random.NextInt64()), high = unchecked((ulong)random.NextInt64());
    if ((i & 1) == 0) low |= 1UL << 63;
    if ((i & 2) == 0) high |= 1UL << 63;
    BigInteger unsigned = ((BigInteger)high << 64) | low;
    BigInteger signed = ((BigInteger)unchecked((long)high) << 64) | low;
    BigInteger big = signed << (i & 511);
    if (i < edges.Length)
    {
        signed = edges[i] <= (BigInteger)Int128.MaxValue ? edges[i] : -1;
        unsigned = BigInteger.Abs(edges[i]);
        big = edges[i];
    }

    var culture = i % 3 == 0 ? foreign : i % 3 == 1 ? custom : info;
    foreach (string? format in standards)
    {
        Same("Int128", signed.ToString("D"), format, () => ((Int128)signed).ToString(format, culture), () => P.FormatWide(signed, format, culture));
        Same("UInt128", unsigned.ToString("D"), format, () => ((UInt128)unsigned).ToString(format, culture), () => P.FormatWide(unsigned, format, culture));
        Same("BigInteger", big.ToString("D"), format, () => big.ToString(format, culture), () => P.FormatBigInteger(big, format, culture));
    }

    if (i >= 1000) continue;
    foreach (string format in new[] { "", "G4", "D5", "b18", "X10", "C0", "C2", "P1", "Q" })
    foreach (int length in new[] { 0, 1, 2, 3, 5, 11, 40, 200 })
    {
        Same("BigInteger UTF8 write", big.ToString("D"), format, () => NativeUtf8(big, format, culture, length),
            () => PortableUtf8(() => P.FormatBigInteger(big, format, culture), length, preserve: true));
        Same("Int128 UTF8 write", signed.ToString("D"), format, () => NativeUtf8((Int128)signed, format, culture, length),
            () => PortableUtf8(() => P.FormatWide(signed, format, culture), length, preserve: false));
        Same("BigInteger char write", big.ToString("D"), format, () => NativeChars(big, format, culture, length),
            () => PortableChars(() => P.FormatBigInteger(big, format, culture), length));
    }
}
foreach (var entry in formatErrors) Console.Error.WriteLine($"{entry.Key}: {entry.Value.Count} mismatches, e.g. {entry.Value.Example}");
Console.WriteLine($"Portable formatting oracle: {total} comparisons, {formatErrors.Values.Sum(e => e.Count)} failures.");
return formatErrors.Count == 0 ? 0 : 1;

static (bool, int, string) NativeUtf8<T>(T value, string format, IFormatProvider provider, int length) where T : IUtf8SpanFormattable
{
    byte[] bytes = Enumerable.Repeat((byte)0xA5, length).ToArray();
    bool success = value.TryFormat(bytes, out int written, format, provider);
    return (success, written, Convert.ToHexString(bytes));
}
static (bool, int, string) NativeChars<T>(T value, string format, IFormatProvider provider, int length) where T : ISpanFormattable
{
    char[] chars = Enumerable.Repeat('◇', length).ToArray();
    bool success = value.TryFormat(chars, out int written, format, provider);
    return (success, written, new string(chars));
}
static (bool, int, string) PortableUtf8(Func<string> formatter, int length, bool preserve)
{
    byte[] bytes = Enumerable.Repeat((byte)0xA5, length).ToArray();
    bool success = P.TryCopyUtf8(formatter(), bytes, preserve, out int written);
    return (success, written, Convert.ToHexString(bytes));
}
static (bool, int, string) PortableChars(Func<string> formatter, int length)
{
    char[] chars = Enumerable.Repeat('◇', length).ToArray();
    bool success = P.TryCopyChars(formatter(), chars, out int written);
    return (success, written, new string(chars));
}

void Same(string type, string input, string? format, Func<object> left, Func<object> right)
{
    total++;
    static object Evaluate(Func<object> f)
    {
        try { return f(); } catch (Exception e) { return (e.GetType(), (e as ArgumentException)?.ParamName); }
    }
    object a = Evaluate(left), b = Evaluate(right);
    if (!Equals(a, b))
    {
        var key = type + "/" + (format ?? "<default>");
        formatErrors[key] = formatErrors.TryGetValue(key, out var old) ? (old.Count + 1, old.Example) :
            (1, $"input {input}: [{a}] != [{b}]");
    }
}
