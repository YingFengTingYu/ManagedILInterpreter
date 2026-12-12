using System.Globalization;
using System.Numerics;
using System.Text;
using ManagedILInterpreter;
using P = ManagedILInterpreter.PortableWideParsing;

int compared = 0, failures = 0;
var random = new Random(22817);
var corpus = new List<string?> { null, "", " ", "+0", "-0", "-0.00", "-1", "1.50", "1.000", "0.1", "10e-2", "10e-1",
    "1e20", "1 234,00", "1 234,00", "1e-20", "1e100", "1.01e-12", "1.5e+2", "0e999", "-1,234.00", "(42)", "1\0", "1\0 ",
    "-170141183460469231731687303715884105729", "-170141183460469231731687303715884105728", "-170141183460469231731687303715884105727",
    "170141183460469231731687303715884105727", "170141183460469231731687303715884105728", "340282366920938463463374607431768211455",
    "340282366920938463463374607431768211456", "ffff", "F00D", "0x1", "0b11", "hello", "１２", "\u2003", new string('1',128),
    new string('1',129), new string('f', 32), new string('f', 33), "0" + new string('f', 32), " 1 \0\0", "1\0\0" };
for (int i = 0; i < 400; i++)
{
    int length = random.Next(0, 90);
    corpus.Add(new string(Enumerable.Range(0, length).Select(_ => "123456789ABCDEF0"[random.Next(16)]).ToArray()));
    corpus.Add(new string(Enumerable.Range(0, length).Select(_ => "0123456789"[random.Next(10)]).ToArray()));
    corpus.Add(new string(Enumerable.Range(0, 2 * length).Select(_ => "01"[random.Next(2)]).ToArray()));
}
foreach (bool signed in new[] { true, false })
foreach (IFormatProvider provider in new[] { CultureInfo.InvariantCulture, CultureInfo.GetCultureInfo("fr-FR") })
foreach (var value in corpus)
foreach (var style in new[] { NumberStyles.Integer, NumberStyles.None, NumberStyles.Number, NumberStyles.Any, NumberStyles.HexNumber, NumberStyles.BinaryNumber,
    NumberStyles.AllowHexSpecifier | NumberStyles.AllowLeadingSign, NumberStyles.AllowBinarySpecifier | NumberStyles.AllowLeadingSign, (NumberStyles)(-1) })
{
    string label = $"'{value}' / {style} / {(signed ? "signed" : "unsigned")}";
    Same(label + " parse", () => signed ? (object)Int128.Parse(value!, style, provider) : UInt128.Parse(value!, style, provider),
        () => { P.Parse(value, style, provider, signed, false, out var result); return result; });
    Same(label + " try", () => signed ?
        (Int128.TryParse(value, style, provider, out var i), (object)i) : (UInt128.TryParse(value, style, provider, out var u), u),
        () => (P.Parse(value, style, provider, signed, true, out var r), r));
    if (value is null) continue;
    byte[] data = Encoding.UTF8.GetBytes(value);
    Same(label + " UTF8 parse", () => signed ? (object)Int128.Parse(data, style, provider) : UInt128.Parse(data, style, provider),
        () => { P.ParseUtf8(data, style, provider, signed, false, out var result); return result; });
}

for (int i = 0; i < 3000; i++)
{
    long bits = random.NextInt64();
    Create((sbyte)bits); Create((byte)bits); Create((short)bits); Create((ushort)bits);
    Create((char)bits); Create((int)bits); Create((uint)bits); Create(bits); Create((ulong)bits);
    Create((nint)bits); Create((nuint)bits);
    Create(BitConverter.Int32BitsToSingle((int)bits)); Create(BitConverter.Int64BitsToDouble(bits));
    Create(BitConverter.UInt16BitsToHalf((ushort)bits), PortableHalf.FromBits((ushort)bits));
    Create(new decimal((int)bits, (int)(bits >> 32), (int)random.NextInt64(), (bits & 1) != 0, (byte)(bits % 29)));
    var si = new Int128((ulong)random.NextInt64() | (i % 2 == 0 ? 1UL << 63 : 0), (ulong)bits);
    Create(si, new PortableInt128(unchecked((ulong)(si >> 64)), unchecked((ulong)si)));
    var ui = new UInt128((ulong)random.NextInt64() | (i % 2 == 0 ? 1UL << 63 : 0), (ulong)bits);
    Create(ui, new PortableUInt128((ulong)(ui >> 64), (ulong)ui));
    Create(new BigInteger(bits) << (int)(bits & 127));
}
foreach (double n in new[] { -0.5, -1.5, 0, double.NaN, double.PositiveInfinity, double.NegativeInfinity, Math.Pow(2, 127), Math.Pow(2, 128),
    -Math.Pow(2, 127), Math.BitDecrement(Math.Pow(2, 128)), Math.BitDecrement(Math.Pow(2, 127)) })
    Create(n);
Console.WriteLine($"Wide parse/create oracle: {compared} comparisons, {failures} failures.");
return failures == 0 ? 0 : 1;

void Create<T>(T value, object? wrapped = null) where T : INumberBase<T>
{
    wrapped ??= value;
    Same("i128 checked " + typeof(T).Name, () => Int128.CreateChecked(value), () => P.Create(true, "CreateChecked", wrapped));
    Same("i128 saturating " + typeof(T).Name, () => Int128.CreateSaturating(value), () => P.Create(true, "CreateSaturating", wrapped));
    Same("i128 truncating " + typeof(T).Name, () => Int128.CreateTruncating(value), () => P.Create(true, "CreateTruncating", wrapped));
    Same("u128 checked " + typeof(T).Name, () => UInt128.CreateChecked(value), () => P.Create(false, "CreateChecked", wrapped));
    Same("u128 saturating " + typeof(T).Name, () => UInt128.CreateSaturating(value), () => P.Create(false, "CreateSaturating", wrapped));
    Same("u128 truncating " + typeof(T).Name, () => UInt128.CreateTruncating(value), () => P.Create(false, "CreateTruncating", wrapped));
}
void Same(string label, Func<object?> framework, Func<object?> portable)
{
    compared++;
    var a = Outcome(framework);
    var b = Outcome(portable);
    if (!Equals(a, b) && ++failures <= 50) Console.Error.WriteLine(label + ": " + a + " != " + b);
}
static object? Outcome(Func<object?> run)
{
    try { return Normalize(run()); }
    catch (Exception e) { return (e.GetType(), (e as ArgumentException)?.ParamName); }
}
static object? Normalize(object? value) => value switch
{
    Int128 n => (BigInteger)n,
    UInt128 n => (BigInteger)n,
    PortableInt128 n => n.Value,
    PortableUInt128 n => n.Value,
    ValueTuple<bool, object> p => (p.Item1, Normalize(p.Item2)),
    _ => value
};
