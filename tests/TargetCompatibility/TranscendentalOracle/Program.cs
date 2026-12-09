using ManagedILInterpreter;
using ManagedILInterpreter.PortableScalar;

var random = new Random(504);
int exactCount = 0, exactFailures = 0, fallbackCount = 0, fallbackFailures = 0;
var maximums = new SortedDictionary<string, ulong>();
double[] seeds = [0d, -0d, double.NegativeInfinity, double.PositiveInfinity, double.NaN, double.Epsilon, -double.Epsilon,
    double.MaxValue, double.MinValue, 1d, -1d, 2d, -2d, Math.BitIncrement(1d), Math.BitDecrement(1d), 1e-10, -1e-10,
    1e307, -1e307, 1e-300, -1e-300];
foreach (double seed in seeds)
    Check(seed, (float)seed, (float)(-seed / 2));
for (int i = 0; i < 260_000; i++)
{
    ulong raw = (ulong)random.NextInt64() | ((ulong)(i & 1) << 63);
    double x = BitConverter.UInt64BitsToDouble(raw);
    if (i % 4 == 0) x = random.NextDouble() * 2 - 1;
    if (i % 4 == 1) x = random.NextDouble() * 4;
    Check(x, BitConverter.UInt32BitsToSingle((uint)raw), BitConverter.UInt32BitsToSingle((uint)(raw >> 32)));
}
for (int i = 0; i <= ushort.MaxValue; i++)
{
    var h = BitConverter.UInt16BitsToHalf((ushort)i);
    var p = PortableHalf.FromBits((ushort)i);
    var a = Half.ReciprocalEstimate(h);
    var b = PortableHalf.ReciprocalEstimate(p);
    var c = Half.ReciprocalSqrtEstimate(h);
    var d = PortableHalf.ReciprocalSqrtEstimate(p);
    if (!(Half.IsNaN(a) && PortableHalf.IsNaN(b))) Exact("half reciprocal", i, BitConverter.HalfToUInt16Bits(a), b.Bits);
    if (!(Half.IsNaN(c) && PortableHalf.IsNaN(d))) Exact("half rsqrt", i, BitConverter.HalfToUInt16Bits(c), d.Bits);
}
foreach (var (key, maximum) in maximums) Console.WriteLine($"Fallback {key}: max {maximum} ULP across finite comparisons.");
Console.WriteLine($"Transcendental oracle: {exactCount} strict comparisons, {exactFailures} failures; {fallbackCount} fallback checks, {fallbackFailures} failures.");
return exactFailures == 0 && fallbackFailures == 0 ? 0 : 1;

void Check(double x, float f, float g)
{
    Strict("Acosh", x, Math.Acosh(x), MathBits.Acosh(x));
    Strict("Asinh", x, Math.Asinh(x), MathBits.Asinh(x));
    Strict("Atanh", x, Math.Atanh(x), MathBits.Atanh(x));
    Strict("Cbrt", x, Math.Cbrt(x), MathBits.Cbrt(x));
    Strict("Log2", x, Math.Log2(x), MathBits.Log2(x));
    Strict("ReciprocalEstimate", x, Math.ReciprocalEstimate(x), MathBits.ReciprocalEstimate(x));
    Strict("ReciprocalSqrtEstimate", x, Math.ReciprocalSqrtEstimate(x), MathBits.ReciprocalSqrtEstimate(x));
    Strict("AcoshF", f, MathF.Acosh(f), MathFBits.Acosh(f));
    Strict("AsinhF", f, MathF.Asinh(f), MathFBits.Asinh(f));
    Strict("AtanhF", f, MathF.Atanh(f), MathFBits.Atanh(f));
    Strict("CbrtF", f, MathF.Cbrt(f), MathFBits.Cbrt(f));
    Strict("LogF", f, MathF.Log(f), MathFBits.Log(f));
    Strict("LogF base", f, MathF.Log(f, g), MathFBits.Log(f, g));
    Strict("Log2F", f, MathF.Log2(f), MathFBits.Log2(f));
    Strict("Log10F", f, MathF.Log10(f), MathFBits.Log10(f));
    Strict("AsinF", f, MathF.Asin(f), MathFBits.Asin(f));
    Strict("AtanF", f, MathF.Atan(f), MathFBits.Atan(f));
    Strict("Atan2F", f, MathF.Atan2(f, g), MathFBits.Atan2(f, g));
    Strict("CoshF", f, MathF.Cosh(f), MathFBits.Cosh(f));
    Strict("SinhF", f, MathF.Sinh(f), MathFBits.Sinh(f));
    Strict("TanhF", f, MathF.Tanh(f), MathFBits.Tanh(f));
    Strict("ReciprocalF", f, MathF.ReciprocalEstimate(f), MathFBits.ReciprocalEstimate(f));
    Strict("ReciprocalSqrtF", f, MathF.ReciprocalSqrtEstimate(f), MathFBits.ReciprocalSqrtEstimate(f));

    Fallback("Acosh", x, Math.Acosh(x), PortableTranscendental.Acosh(x), 4);
    Fallback("Asinh", x, Math.Asinh(x), PortableTranscendental.Asinh(x), 4);
    Fallback("Atanh", x, Math.Atanh(x), PortableTranscendental.Atanh(x), 4);
    Fallback("Cbrt", x, Math.Cbrt(x), PortableTranscendental.Cbrt(x), 4);
    Fallback("Log2", x, Math.Log2(x), PortableTranscendental.Log2(x), 2);

    // Estimates have hardware-dependent result bits. The fallback promises
    // the mathematical reciprocal or reciprocal root, not a processor's estimate.
    Fallback("Reciprocal exact policy", x, 1d / x, PortableTranscendental.ReciprocalEstimate(x), 0);
    Fallback("Rsqrt exact policy", x, 1d / Math.Sqrt(x), PortableTranscendental.ReciprocalSqrtEstimate(x), 0);
}
void Strict(string label, double x, double a, double b)
{
    if (double.IsNaN(a) && double.IsNaN(b)) return;
    Exact(label, x, BitConverter.DoubleToUInt64Bits(a), BitConverter.DoubleToUInt64Bits(b));
}
void Exact(string label, double x, ulong a, ulong b)
{
    exactCount++;
    if (a != b && ++exactFailures < 25)
        Console.Error.WriteLine($"{label}, input {x:R}: {a:X16} != {b:X16}");
}
void Fallback(string label, double x, double a, double b, ulong allowance)
{
    fallbackCount++;
    if (double.IsNaN(a) && double.IsNaN(b)) return;
    ulong bitsA = BitConverter.DoubleToUInt64Bits(a), bitsB = BitConverter.DoubleToUInt64Bits(b);
    if (bitsA == bitsB) return;
    ulong delta = bitsA > bitsB ? bitsA - bitsB : bitsB - bitsA;
    if (!maximums.TryGetValue(label, out ulong maximum) || delta > maximum) maximums[label] = delta;
    if (delta > allowance && ++fallbackFailures < 25)
        Console.Error.WriteLine($"Fallback {label}, input {x:R}: {a:R} != {b:R}, delta {delta}");
}
