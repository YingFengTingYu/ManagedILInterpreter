using ManagedILInterpreter;
int compared = 0, difference = 0, halfDifference = 0, maximum = 0;
var random = new Random(2741);
for (int i = 0; i <= ushort.MaxValue; i++)
{
    var native = BitConverter.UInt16BitsToHalf((ushort)i);
    var compat = PortableHalf.FromBits((ushort)i);
    ushort a = BitConverter.HalfToUInt16Bits(Half.ExpM1(native)), b = ((PortableHalf)(PortableSingleExp.Exp((float)compat) - 1f)).Bits;
    if (a != b && !(Half.IsNaN(BitConverter.UInt16BitsToHalf(a)) && PortableHalf.IsNaN(PortableHalf.FromBits(b))))
    {
        if (++halfDifference <= 16) Console.Error.WriteLine($"Half input 0x{i:X4}: {a:X4} != {b:X4}");
    }
}
for (int i = 0; i < 1_000_000; i++)
{
    uint raw = (uint)random.NextInt64();
    Check(BitConverter.UInt32BitsToSingle(raw));
    Check((float)(random.NextDouble() * 208 - 110));
}
foreach (float endpoint in new[] { -104f, -103.972084f, -88f, -2f, -.01f, 0f, 0.01f, 2f, 88f, 88.72283f,
    float.PositiveInfinity, float.NegativeInfinity, float.NaN })
{
    uint bits = BitConverter.SingleToUInt32Bits(endpoint);
    for (int i = -2048; i <= 2048; i++) Check(BitConverter.UInt32BitsToSingle(unchecked(bits + (uint)i)));
}
Console.WriteLine($"Single exp: {compared} comparisons, {difference} non-identical, max bit delta {maximum}; Half ExpM1: {halfDifference}/65536 differed.");
return difference == 0 && halfDifference == 0 ? 0 : 1;

void Check(float x)
{
    compared++;
    var a = MathF.Exp(x);
    var b = PortableSingleExp.Exp(x);
    if (float.IsNaN(a) && float.IsNaN(b)) return;
    uint aBits = BitConverter.SingleToUInt32Bits(a), bBits = BitConverter.SingleToUInt32Bits(b);
    if (aBits != bBits)
    {
        int delta = checked((int)Math.Abs((long)aBits - bBits));
        maximum = Math.Max(maximum, delta);
        if (++difference <= 16) Console.Error.WriteLine($"Single input {x:R} [0x{BitConverter.SingleToUInt32Bits(x):X8}]: 0x{aBits:X8} != 0x{bBits:X8}");
    }
}
