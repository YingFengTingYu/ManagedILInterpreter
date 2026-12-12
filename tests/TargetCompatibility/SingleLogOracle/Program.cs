using ManagedILInterpreter;
var random = new Random(101231);
int compared = 0, differences = 0, maxDelta = 0;
for (int i = 0; i < 1_000_000; i++)
{
    uint raw = (uint)random.NextInt64();
    float x = BitConverter.UInt32BitsToSingle(raw & 0x7fffffff);
    float y = BitConverter.UInt32BitsToSingle(raw);
    Check(x, y);
}
for (uint i = 0; i <= ushort.MaxValue; i++)
{
    float a = (float)BitConverter.UInt16BitsToHalf((ushort)i);
    float b = (float)BitConverter.UInt16BitsToHalf((ushort)(i * 62741 + 2819));
    Check(a, b);
}
foreach (uint basis in new uint[] { 0, 0x00800000, 0x3f330000, 0x3f800000, 0x3f800000 - 12300, 0x7f800000, 0x80000000, 0xff800000 })
{
    for (int i = -8192; i <= 8192; i++)
    {
        float x = BitConverter.UInt32BitsToSingle(unchecked(basis + (uint)i));
        Check(x, BitConverter.UInt32BitsToSingle(unchecked(0x3f800000 + (uint)i)));
    }
}
Console.WriteLine($"Single log oracle: {compared} bit comparisons, {differences} non-identical, max delta {maxDelta}.");
return differences == 0 ? 0 : 1;

void Check(float x, float y)
{
    Same("log", x, y, MathF.Log(x), PortableSingleLog.Log(x));
    Same("log2", x, y, MathF.Log2(x), PortableSingleLog.Log2(x));
    Same("log with base", x, y, MathF.Log(x, y), PortableSingleLog.Log(x, y));
    Same("log reversed", y, x, MathF.Log(y), PortableSingleLog.Log(y));
}
void Same(string name, float x, float y, float expected, float got)
{
    compared++;
    if (float.IsNaN(expected) && float.IsNaN(got)) return;
    uint a = BitConverter.SingleToUInt32Bits(expected), b = BitConverter.SingleToUInt32Bits(got);
    if (a != b)
    {
        maxDelta = (int)Math.Min(int.MaxValue, Math.Max(maxDelta, Math.Abs((long)a - b)));
        if (++differences < 25) Console.Error.WriteLine($"{name}({x:R}, {y:R}): {a:X8} != {b:X8}");
    }
}
