using System.Globalization;
using System.Numerics;
using System.Text;
using ManagedILInterpreter;
using P = ManagedILInterpreter.PortableFloatParsing;

int comparisons = 0, failures = 0;
var random = new Random(3927);
Span<byte> bits = stackalloc byte[8];
var ci = CultureInfo.InvariantCulture;
string?[] text = [null, "", "-0", "-0e99999999999", "-0.000", "-.0", "2.5e-324", "2.4e-324", "2.2250738585072014e-308",
    "1.7976931348623157e308", "1.7976931348623159e308", "1e999999999", ".9e-999999999", "1.401298464324817e-45",
    "65504", "65519.9999999999999999", "65520", "\u202fInfinity\u00a0", "+Infinity", "-Infinity", "-NaN", "nAn", "+NaN",
    "∞", "-∞", " 1\0\0", " 1- ", "1e+2", "(2.5)", "1,234.00", "1.0000000000000000000001", "30.02-", "1,234e-2",
    "1 234,50", "1 234,50", "1,0e+999", "1.0e", "1ee+5", "x", "NAN\0", "NaN ", "É", "１２", "١٠٠"];
var custom = new NumberFormatInfo { NegativeSign = "−", PositiveSign = "⊕", NaNSymbol = "Not a number",
    PositiveInfinitySymbol = "Eternal", NegativeInfinitySymbol = "−Eternal", NumberDecimalSeparator = ",", NumberGroupSeparator = "\u00a0" };
foreach (IFormatProvider provider in new IFormatProvider[] { ci, CultureInfo.GetCultureInfo("fr-FR"), CultureInfo.GetCultureInfo("sv-SE"), custom })
foreach (var style in new[] { NumberStyles.None, NumberStyles.Float, NumberStyles.Any, NumberStyles.Currency, NumberStyles.Number,
    NumberStyles.Integer, NumberStyles.AllowHexSpecifier, NumberStyles.BinaryNumber, (NumberStyles)(-1) })
foreach (string? s in text.Concat(["−Not a number","⊕Not a number","−Eternal","⊕Eternal","-Not a number"]))
{
    Check(s, style, provider, utf8: true);
}

for (int i = 0; i <= ushort.MaxValue; i++)
{
    string roundTrip = BitConverter.UInt16BitsToHalf((ushort)i).ToString("R", ci);
    CheckTarget("System.Half", roundTrip, NumberStyles.Float, ci, utf8: false);
    if ((i & 63) == 0) CheckTarget("System.Half", roundTrip, NumberStyles.Float, ci, utf8: true);
}
for (int i = 0; i < 12000; i++)
{
    random.NextBytes(bits);
    ulong raw = BitConverter.ToUInt64(bits);
    CheckTarget("System.Double", BitConverter.UInt64BitsToDouble(raw).ToString("R", ci), NumberStyles.Float, ci, utf8: false);
    CheckTarget("System.Single", BitConverter.UInt32BitsToSingle((uint)raw).ToString("R", ci), NumberStyles.Float, ci, utf8: false);
    if (i < 4500)
    {
        int length = i < 4000 ? random.Next(1, 120) : random.Next(900, 1600);
        int scientific = random.Next(-350, 331);
        var digits = new char[length];
        for (int j = 0; j < digits.Length; j++) digits[j] = (char)('0' + random.Next(10));
        if (digits[0] == '0') digits[0] = '1';
        string prefix = (i & 1) == 0 ? "-" : "";
        Check(prefix + digits[0] + "." + new string(digits,1,digits.Length-1) + "e" + scientific.ToString(ci),
            NumberStyles.Float, ci, utf8: false);
    }
}

foreach (int denominatorBits in new[] { 0, 1, 20, 25, 150, 149, 151, 300, 1022, 1074, 1075 })
foreach (BigInteger numerator in new BigInteger[] { 1, 3, 9, 1023, 1025, 2047, 16777215, 16777217, 9007199254740991 })
{
    var decimalDigits = (numerator * BigInteger.Pow(5, denominatorBits)).ToString(ci);
    string exact = decimalDigits.Length <= denominatorBits ? "0." + new string('0', denominatorBits - decimalDigits.Length) + decimalDigits :
        decimalDigits.Insert(decimalDigits.Length - denominatorBits, ".");
    foreach (var candidate in new[] { exact, exact + "0000000000000000000000001", "-" + exact, exact + new string('0', 1400) + "1" })
        Check(candidate, NumberStyles.Float, ci, utf8: true);
}
Console.WriteLine($"Portable binary float parsing oracle: {comparisons} bit/exception comparisons; {failures} failures.");
return failures == 0 ? 0 : 1;

void Check(string? s, NumberStyles style, IFormatProvider provider, bool utf8)
{
    foreach (string type in new[] { "System.Half", "System.Single", "System.Double" })
        CheckTarget(type, s, style, provider, utf8);
}

void CheckTarget(string type, string? s, NumberStyles style, IFormatProvider provider, bool utf8)
{
    Same(type, s, style, () => type switch
    {
        "System.Half" => (ulong)BitConverter.HalfToUInt16Bits(Half.Parse(s!, style, provider)),
        "System.Single" => BitConverter.SingleToUInt32Bits(float.Parse(s!, style, provider)),
        _ => BitConverter.DoubleToUInt64Bits(double.Parse(s!, style, provider))
    }, () => { P.Parse(type, s, style, provider, false, out ulong value); return value; });

    Same(type + " Try", s, style, () => type switch
    {
        "System.Half" => (Half.TryParse(s, style, provider, out Half n), (ulong)BitConverter.HalfToUInt16Bits(n)),
        "System.Single" => (float.TryParse(s, style, provider, out float n), (ulong)BitConverter.SingleToUInt32Bits(n)),
        _ => (double.TryParse(s, style, provider, out double n), BitConverter.DoubleToUInt64Bits(n))
    }, () => (P.Parse(type, s, style, provider, true, out ulong value), value));

    if (!utf8 || s == null) return;
    byte[] data = Encoding.UTF8.GetBytes(s);
    Same(type + " UTF8", s, style, () => type switch
    {
        "System.Half" => (ulong)BitConverter.HalfToUInt16Bits(Half.Parse(data, style, provider)),
        "System.Single" => BitConverter.SingleToUInt32Bits(float.Parse(data, style, provider)),
        _ => BitConverter.DoubleToUInt64Bits(double.Parse(data, style, provider))
    }, () => { P.ParseUtf8(type, data, style, provider, false, out ulong value); return value; });
}

void Same(string type, string? s, NumberStyles style, Func<object?> framework, Func<object?> portable)
{
    comparisons++;
    var a = Outcome(framework);
    var b = Outcome(portable);
    if (!Equals(a, b) && ++failures <= 50)
        Console.Error.WriteLine($"{type} / {style} / '{(s?.Length > 85 ? s.Substring(0,85) : s)}': {a} != {b}");
}
static object? Outcome(Func<object?> run)
{
    try { return run(); }
    catch (Exception e) { return (e.GetType(), (e as ArgumentException)?.ParamName); }
}
