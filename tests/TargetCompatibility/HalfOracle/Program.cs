using ManagedILInterpreter;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;

if (Marshal.SizeOf<PortableHalf>() != 2)
    throw new Exception("Portable half must occupy two bytes.");
int comparisons = 0;

(string, Func<Half, Half>, Func<PortableHalf, PortableHalf>)[] unaryMath =
[
    ("Sqrt", Half.Sqrt, PortableHalf.Sqrt), ("Cbrt", Half.Cbrt, PortableHalf.Cbrt),
    ("Asin", Half.Asin, PortableHalf.Asin), ("Acos", Half.Acos, PortableHalf.Acos),
    ("Atan", Half.Atan, PortableHalf.Atan), ("Sin", Half.Sin, PortableHalf.Sin),
    ("Cos", Half.Cos, PortableHalf.Cos), ("Tan", Half.Tan, PortableHalf.Tan),
    ("Sinh", Half.Sinh, PortableHalf.Sinh), ("Cosh", Half.Cosh, PortableHalf.Cosh),
    ("Tanh", Half.Tanh, PortableHalf.Tanh), ("Exp", Half.Exp, PortableHalf.Exp), ("ReciprocalEstimate", Half.ReciprocalEstimate, PortableHalf.ReciprocalEstimate), ("ReciprocalSqrtEstimate", Half.ReciprocalSqrtEstimate, PortableHalf.ReciprocalSqrtEstimate), ("ExpM1", Half.ExpM1, PortableHalf.ExpM1),
    ("Exp2", Half.Exp2, PortableHalf.Exp2),
    ("Exp2M1", Half.Exp2M1, PortableHalf.Exp2M1), ("Exp10", Half.Exp10, PortableHalf.Exp10),
    ("Exp10M1", Half.Exp10M1, PortableHalf.Exp10M1), ("Log", Half.Log, PortableHalf.Log),
    ("Log10", Half.Log10, PortableHalf.Log10), ("LogP1", Half.LogP1, PortableHalf.LogP1),
    ("Log10P1", Half.Log10P1, PortableHalf.Log10P1),
    ("DegreesToRadians", Half.DegreesToRadians, PortableHalf.DegreesToRadians),
    ("RadiansToDegrees", Half.RadiansToDegrees, PortableHalf.RadiansToDegrees),
    ("AcosPi", Half.AcosPi, PortableHalf.AcosPi),
    ("AsinPi", Half.AsinPi, PortableHalf.AsinPi),
    ("AtanPi", Half.AtanPi, PortableHalf.AtanPi),
    ("Acosh", Half.Acosh, PortableHalf.Acosh),
    ("Asinh", Half.Asinh, PortableHalf.Asinh),
    ("Atanh", Half.Atanh, PortableHalf.Atanh),
    ("Log2", Half.Log2, PortableHalf.Log2),
    ("Log2P1", Half.Log2P1, PortableHalf.Log2P1),
    ("SinPi", Half.SinPi, PortableHalf.SinPi),
    ("CosPi", Half.CosPi, PortableHalf.CosPi),
    ("TanPi", Half.TanPi, PortableHalf.TanPi)
];

for (int i = 0; i <= ushort.MaxValue; i++)
{
    ushort raw = (ushort)i;
    var h = BitConverter.UInt16BitsToHalf(raw);
    var p = PortableHalf.FromBits(raw);
    Compare("bits", raw, raw, p.Bits);
    Compare("single", raw, BitConverter.SingleToUInt32Bits((float)h), BitConverter.SingleToUInt32Bits((float)p));
    Compare("double", raw, BitConverter.DoubleToUInt64Bits((double)h), BitConverter.DoubleToUInt64Bits((double)p));
    Compare("narrow single", raw, Bits(FromSingle((float)h)), ((PortableHalf)(float)p).Bits);
    Compare("narrow double", raw, Bits(FromDouble((double)h)), ((PortableHalf)(double)p).Bits);
    Compare("Abs", raw, Bits(Half.Abs(h)), PortableHalf.Abs(p).Bits);
    Compare("Increment", raw, Bits(Half.BitIncrement(h)), PortableHalf.BitIncrement(p).Bits);
    Compare("Decrement", raw, Bits(Half.BitDecrement(h)), PortableHalf.BitDecrement(p).Bits);
    Compare("Ceiling", raw, Bits(Half.Ceiling(h)), PortableHalf.Ceiling(p).Bits);
    Compare("Floor", raw, Bits(Half.Floor(h)), PortableHalf.Floor(p).Bits);
    Compare("Truncate", raw, Bits(Half.Truncate(h)), PortableHalf.Truncate(p).Bits);
    Compare("ILogB", raw, Half.ILogB(h), PortableHalf.ILogB(p));
    foreach (var n in new[] { int.MinValue, -128, -80, -40, -25, -24, -14, -1, 0, 1, 15, 16, 24, 126, 128, int.MaxValue })
        Compare("ScaleB", raw, Bits(Half.ScaleB(h, n)), PortableHalf.ScaleB(p, n).Bits);
    foreach (var (name, native, compat) in unaryMath)
        Arithmetic(name, raw, native(h), compat(p));
    foreach (int n in new[] { int.MinValue, -16_777_217, -127, -6, -5, -3, -2, -1, 0, 1, 2, 3, 4, 5, 6, 127, 16_777_217, int.MaxValue })
        Arithmetic("RootN" + n, raw, Half.RootN(h, n), PortableHalf.RootN(p, n));
    var pair = Half.SinCosPi(h);
    var portablePair = PortableHalf.SinCosPi(p);
    Arithmetic("SinCosPi.sin", raw, pair.SinPi, portablePair.SinPi);
    Arithmetic("SinCosPi.cos", raw, pair.CosPi, portablePair.CosPi);
    var pair2 = Half.SinCos(h);
    var portablePair2 = PortableHalf.SinCos(p);
    Arithmetic("SinCos.sin", raw, pair2.Sin, portablePair2.Sin);
    Arithmetic("SinCos.cos", raw, pair2.Cos, portablePair2.Cos);
    Compare("ClampNaN", raw, Bits(Half.Clamp(h, Half.MinValue, Half.MaxValue)),
        PortableHalf.Clamp(p, PortableHalf.MinValue, PortableHalf.MaxValue).Bits);
    for (int digits = 0; digits <= 6; digits++)
    for (int roundingMode = 0; roundingMode <= 4; roundingMode++)
        Arithmetic("round", raw, Half.Round(h, digits, (MidpointRounding)roundingMode),
            PortableHalf.Round(p, digits, (MidpointRounding)roundingMode));
    Compare("Hash", raw, h.GetHashCode(), p.GetHashCode());
    Compare("IsFinite", raw, Half.IsFinite(h), PortableHalf.IsFinite(p));
    Compare("IsInfinity", raw, Half.IsInfinity(h), PortableHalf.IsInfinity(p));
    Compare("IsNaN", raw, Half.IsNaN(h), PortableHalf.IsNaN(p));
    Compare("IsNegative", raw, Half.IsNegative(h), PortableHalf.IsNegative(p));
    Compare("IsNegativeInfinity", raw, Half.IsNegativeInfinity(h), PortableHalf.IsNegativeInfinity(p));
    Compare("IsNormal", raw, Half.IsNormal(h), PortableHalf.IsNormal(p));
    Compare("IsPositive", raw, Half.IsPositive(h), PortableHalf.IsPositive(p));
    Compare("IsPositiveInfinity", raw, Half.IsPositiveInfinity(h), PortableHalf.IsPositiveInfinity(p));
    Compare("IsRealNumber", raw, Half.IsRealNumber(h), PortableHalf.IsRealNumber(p));
    Compare("IsSubnormal", raw, Half.IsSubnormal(h), PortableHalf.IsSubnormal(p));
    Compare("IsInteger", raw, Half.IsInteger(h), PortableHalf.IsInteger(p));
    Compare("IsEvenInteger", raw, Half.IsEvenInteger(h), PortableHalf.IsEvenInteger(p));
    Compare("IsOddInteger", raw, Half.IsOddInteger(h), PortableHalf.IsOddInteger(p));
    Compare("IsPow2", raw, Half.IsPow2(h), PortableHalf.IsPow2(p));
    Compare("unary minus", raw, Bits(-h), (-p).Bits);
    Compare("unary plus", raw, Bits(+h), (+p).Bits);
}

foreach (string name in new[] { "E", "Epsilon", "MaxValue", "MinValue", "MultiplicativeIdentity", "NaN",
    "NegativeInfinity", "NegativeOne", "NegativeZero", "One", "Pi", "PositiveInfinity", "Tau", "Zero" })
{
    var native = typeof(Half).GetProperty(name) is { } property ? (Half)property.GetValue(null)! :
        (Half)typeof(Half).GetField(name)!.GetValue(null)!;
    var portable = (PortableHalf)typeof(PortableHalf).GetProperty(name)!.GetValue(null)!;
    Compare(name, 0, Bits(native), portable.Bits);
}

for (ushort raw = 0; raw < 0x7bff; raw++)
{
    double a = (double)BitConverter.UInt16BitsToHalf(raw);
    double b = (double)BitConverter.UInt16BitsToHalf((ushort)(raw + 1));
    double midpoint = (a + b) / 2;
    foreach (var x in new[] { midpoint, Math.BitDecrement(midpoint), Math.BitIncrement(midpoint) })
    {
        Compare("midpoint double", raw, Bits(FromDouble(x)), ((PortableHalf)x).Bits);
        Compare("negative midpoint double", raw, Bits(FromDouble(-x)), ((PortableHalf)(-x)).Bits);
    }
    float m = (float)midpoint;
    foreach (var x in new[] { m, MathF.BitDecrement(m), MathF.BitIncrement(m) })
    {
        Compare("midpoint single", raw, Bits(FromSingle(x)), ((PortableHalf)x).Bits);
        Compare("negative midpoint single", raw, Bits(FromSingle(-x)), ((PortableHalf)(-x)).Bits);
    }
}

foreach (double d in new[] { 65520.0, Math.BitDecrement(65520.0), Math.BitIncrement(65520.0),
    0.0, -0.0, double.PositiveInfinity, double.NegativeInfinity, double.NaN })
    Compare("overflow boundary", 0, Bits(FromDouble(d)), ((PortableHalf)d).Bits);

var random = new Random(327901);
byte[] bytes = new byte[8];
for (int i = 0; i < 120_000; i++)
{
    random.NextBytes(bytes);
    ulong d = BitConverter.ToUInt64(bytes);
    double inputD = BitConverter.UInt64BitsToDouble(d);
    float inputF = BitConverter.UInt32BitsToSingle((uint)d);
    Compare("random double", d, Bits(FromDouble(inputD)), ((PortableHalf)inputD).Bits);
    Compare("random single", (uint)d, Bits(FromSingle(inputF)), ((PortableHalf)inputF).Bits);
    ushort a = (ushort)(d >> 32), b = (ushort)(d >> 48);
    var h = BitConverter.UInt16BitsToHalf(a);
    var k = BitConverter.UInt16BitsToHalf(b);
    var p = PortableHalf.FromBits(a);
    var q = PortableHalf.FromBits(b);
    Compare("==", d, h == k, p == q);
    Compare("!=", d, h != k, p != q);
    Compare("<", d, h < k, p < q);
    Compare(">", d, h > k, p > q);
    Compare("<=", d, h <= k, p <= q);
    Compare(">=", d, h >= k, p >= q);
    Compare("Equals", d, h.Equals(k), p.Equals(q));
    Compare("CompareTo", d, h.CompareTo(k), p.CompareTo(q));
    Compare("CopySign", d, Bits(Half.CopySign(h, k)), PortableHalf.CopySign(p, q).Bits);
    if (Half.IsNaN(h) && Half.IsNaN(k))
        Arithmetic("Max", d, Half.Max(h, k), PortableHalf.Max(p, q));
    else
        Compare("Max", d, Bits(Half.Max(h, k)), PortableHalf.Max(p, q).Bits);
    if (Half.IsNaN(h) && Half.IsNaN(k))
        Arithmetic("Min", d, Half.Min(h, k), PortableHalf.Min(p, q));
    else
        Compare("Min", d, Bits(Half.Min(h, k)), PortableHalf.Min(p, q).Bits);
    Compare("MaxNative", d, Bits(Half.MaxNative(h, k)), PortableHalf.MaxNative(p, q).Bits);
    Compare("MinNative", d, Bits(Half.MinNative(h, k)), PortableHalf.MinNative(p, q).Bits);
    Compare("MaxNumber", d, Bits(Half.MaxNumber(h, k)), PortableHalf.MaxNumber(p, q).Bits);
    Compare("MinNumber", d, Bits(Half.MinNumber(h, k)), PortableHalf.MinNumber(p, q).Bits);
    if (Half.IsNaN(h) && Half.IsNaN(k))
        Arithmetic("MaxMagnitude", d, Half.MaxMagnitude(h, k), PortableHalf.MaxMagnitude(p, q));
    else
        Compare("MaxMagnitude", d, Bits(Half.MaxMagnitude(h, k)), PortableHalf.MaxMagnitude(p, q).Bits);
    if (Half.IsNaN(h) && Half.IsNaN(k))
        Arithmetic("MinMagnitude", d, Half.MinMagnitude(h, k), PortableHalf.MinMagnitude(p, q));
    else
        Compare("MinMagnitude", d, Bits(Half.MinMagnitude(h, k)), PortableHalf.MinMagnitude(p, q).Bits);
    Compare("MaxMagnitudeNumber", d, Bits(Half.MaxMagnitudeNumber(h, k)), PortableHalf.MaxMagnitudeNumber(p, q).Bits);
    Compare("MinMagnitudeNumber", d, Bits(Half.MinMagnitudeNumber(h, k)), PortableHalf.MinMagnitudeNumber(p, q).Bits);
    Arithmetic("Atan2", d, Half.Atan2(h, k), PortableHalf.Atan2(p, q));
    Arithmetic("Atan2Pi", d, Half.Atan2Pi(h, k), PortableHalf.Atan2Pi(p, q));
    Arithmetic("Pow", d, Half.Pow(h, k), PortableHalf.Pow(p, q));
    Arithmetic("Log with base", d, Half.Log(h, k), PortableHalf.Log(p, q));
    Arithmetic("Hypot", d, Half.Hypot(h, k), PortableHalf.Hypot(p, q));
    Arithmetic("IEEERemainder", d, Half.Ieee754Remainder(h, k), PortableHalf.Ieee754Remainder(p, q));
    var z = BitConverter.UInt16BitsToHalf((ushort)d);
    Arithmetic("Estimate", d, Half.MultiplyAddEstimate(h, k, z), PortableHalf.MultiplyAddEstimate(p, q, PortableHalf.FromBits((ushort)d)));
    Arithmetic("Lerp", d, Half.Lerp(h, k, z), PortableHalf.Lerp(p, q, PortableHalf.FromBits((ushort)d)));
    Arithmetic("FMA", d, Half.FusedMultiplyAdd(h, k, z), PortableHalf.FusedMultiplyAdd(p, q, PortableHalf.FromBits((ushort)d)));
    Arithmetic("+", d, h + k, p + q);
    Arithmetic("-", d, h - k, p - q);
    Arithmetic("*", d, h * k, p * q);
    Arithmetic("/", d, h / k, p / q);
    Arithmetic("%", d, h % k, p % q);
}
Console.WriteLine($"PASS {comparisons} exact binary16 oracle comparisons (arithmetic NaN class; otherwise exact)");

[MethodImpl(MethodImplOptions.NoInlining)]
static Half FromSingle(float x) => (Half)x;

[MethodImpl(MethodImplOptions.NoInlining)]
static Half FromDouble(double x) => (Half)x;

static ushort Bits(Half h) => BitConverter.HalfToUInt16Bits(h);

void Compare<T>(string name, ulong raw, T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new Exception($"{name}: for {raw:x}, native {expected} != portable {actual}");
    comparisons++;
}

void Arithmetic(string name, ulong raw, Half expected, PortableHalf actual)
{
    if (Half.IsNaN(expected) && PortableHalf.IsNaN(actual))
        comparisons++;
    else
        Compare(name, raw, Bits(expected), actual.Bits);
}
