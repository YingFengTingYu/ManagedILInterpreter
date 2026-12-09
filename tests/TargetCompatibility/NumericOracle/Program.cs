using TargetCompatibility;

Int128[] edges = [Int128.MinValue, Int128.MinValue + 1, long.MinValue, -1, 0,
    1, long.MaxValue, ulong.MaxValue, (Int128)ulong.MaxValue + 1, Int128.MaxValue - 1, Int128.MaxValue];

int checks = 0;
foreach (var left in edges)
foreach (var right in edges)
    TestPair(left, right);

Random random = new(0x128);
byte[] bytes = new byte[16];
for (int i = 0; i < 10_000; i++)
    TestPair(RandomWide(), RandomWide());

Console.WriteLine($"PASS {checks} checked and unchecked additions against .NET Int128");

Int128 RandomWide()
{
    random.NextBytes(bytes);
    return unchecked((Int128)(((UInt128)BitConverter.ToUInt64(bytes, 8) << 64) |
        BitConverter.ToUInt64(bytes, 0)));
}

void TestPair(Int128 left, Int128 right)
{
    foreach (bool checkOverflow in new[] { false, true })
    {
        var expected = Observe(() => checkOverflow ? checked(left + right) : unchecked(left + right));
        var actual = Observe(() =>
        {
            var sum = PortableProbe.AddWide(unchecked((ulong)(left >> 64)), unchecked((ulong)left),
                unchecked((ulong)(right >> 64)), unchecked((ulong)right), checkOverflow);
            return unchecked((Int128)(((UInt128)sum.High << 64) | sum.Low));
        });
        if (actual != expected)
            throw new InvalidOperationException($"{left} + {right}, checked={checkOverflow}: {actual} != {expected}");
        checks++;
    }
}

static (bool Overflow, Int128 Result) Observe(Func<Int128> add)
{
    try { return (false, add()); }
    catch (OverflowException) { return (true, 0); }
}
