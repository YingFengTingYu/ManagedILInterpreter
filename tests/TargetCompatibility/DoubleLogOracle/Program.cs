using ManagedILInterpreter;
int total = 0, fusedDiff = 0, splitDiff = 0;
long maxFused = 0, maxSplit = 0;
var random = new Random(2910);
for (int i = 0; i < 1_700_000; i++)
{
    ulong word = (ulong)random.NextInt64();
    if ((i & 31) == 0) word |= 0x8000000000000000;
    Check(BitConverter.UInt64BitsToDouble(word));
    if (i < 250_000) Check(random.NextDouble() * 2);
}
foreach (ulong word in new ulong[] { 0, 0x000fffffffffffffUL, 0x0010000000000000UL, 0x3fe6000000000000UL,
    0x3ff0000000000000UL, 0x7fefffffffffffffUL, 0x7ff0000000000000UL, 0x8000000000000000UL, 0xfff0000000000000UL })
for (long n = -2048; n <= 2048; n++)
    Check(BitConverter.UInt64BitsToDouble(unchecked(word + (ulong)n)));
for (int i = -1074; i <= 1023; i++)
{
    double value = Math.ScaleB(1, i);
    Check(value); Check(Math.BitIncrement(value)); Check(Math.BitDecrement(value));
}
Console.WriteLine($"Double log2 oracle: {total} inputs; fused {fusedDiff} (max {maxFused}); split {splitDiff} (max {maxSplit}).");
return fusedDiff == 0 || splitDiff == 0 ? 0 : 1;

void Check(double x)
{
    total++;
    double expected = Math.Log2(x);
    Same(x, expected, PortableDoubleLog2.Evaluate(x), ref fusedDiff, ref maxFused, "fused");
    Same(x, expected, PortableDoubleLog2.Evaluate(x, fusedReduction: false), ref splitDiff, ref maxSplit, "split");
}
static void Same(double x, double expected, double result, ref int differences, ref long maximum, string label)
{
    if (double.IsNaN(expected) && double.IsNaN(result)) return;
    long a = BitConverter.DoubleToInt64Bits(expected), b = BitConverter.DoubleToInt64Bits(result);
    if (a == b) return;
    ulong absDelta = a >= b ? unchecked((ulong)(a-b)) : unchecked((ulong)(b-a));
    maximum = Math.Max(maximum, (long)Math.Min((ulong)long.MaxValue, absDelta));
    if (++differences < 8) Console.Error.WriteLine($"{label} {x:R}: {a:X16} != {b:X16}");
}
