using System.Globalization;
using System.Numerics;
using ManagedILInterpreter;

int compared = 0, failures = 0;
var random = new Random(727);
var numbers = new List<BigInteger>();
for (int width = 0; width <= 1060; width++)
{
    BigInteger value = BigInteger.One << width;
    numbers.AddRange([value, -value, value + 1, -value - 1, value - 1, -value + 1]);
}
for (int i = 0; i < 3500; i++)
{
    byte[] bytes = new byte[random.Next(0, 128)];
    random.NextBytes(bytes);
    numbers.Add(new BigInteger(bytes));
}
foreach (BigInteger number in numbers)
{
    Same("length", number.GetBitLength(), PortableBigInteger.GetBitLength(number));
    Same("leading", BigInteger.LeadingZeroCount(number), PortableBigInteger.LeadingZeroCount(number));
    Same("trailing", BigInteger.TrailingZeroCount(number), PortableBigInteger.TrailingZeroCount(number));
    Same("pop", BigInteger.PopCount(number), PortableBigInteger.PopCount(number));
    Same("log", Outcome(() => BigInteger.Log2(number)), Outcome(() => PortableBigInteger.Log2(number)));
    Same("generic length", GenericBytes(number), PortableBigInteger.GenericByteCount(number));
    Same("shortest bits", ShortestBits(number), (int)PortableBigInteger.GetBitLength(number) + (number.Sign < 0 ? 1 : 0));
    foreach (bool big in new[] { false, true })
    {
        foreach (bool unsigned in new[] { false, true })
        {
            var bytes = number.Sign < 0 && unsigned ? (-number).ToByteArray(unsigned, big) : number.ToByteArray(unsigned, big);
            Same("read", new BigInteger(bytes, unsigned, big), PortableBigInteger.Read(bytes, unsigned, big));
            Same("write simple", Outcome(() => Convert.ToHexString(number.ToByteArray(unsigned, big))),
                Outcome(() => Convert.ToHexString(PortableBigInteger.ToByteArray(number, unsigned, big))));
        }
        foreach (int length in new[] { GenericBytes(number) - 1, GenericBytes(number), GenericBytes(number) + 1 })
        {
            byte[] expected = Enumerable.Repeat((byte)0xA5, length).ToArray();
            byte[] actual = (byte[])expected.Clone();
            bool e = GenericWrite(number, expected, big, out var expectedCount);
            bool a = PortableBigInteger.TryWriteGeneric(number, actual, big, out var actualCount);
            Same("write status", (e, expectedCount), (a, actualCount));
            Same("write bytes", Convert.ToHexString(expected), Convert.ToHexString(actual));
        }
    }

    foreach (int shift in new[] { int.MinValue, -(int)number.GetBitLength(), -130, -64, -33, -32, -31, -1, 0, 1, 2, 31, 32, 33, 64, 130,
        (int)number.GetBitLength(), int.MaxValue })
    {
        Same("rotate left " + shift, BigInteger.RotateLeft(number, shift), PortableBigInteger.Rotate(number, shift, false));
        Same("rotate right " + shift, BigInteger.RotateRight(number, shift), PortableBigInteger.Rotate(number, shift, true));
        if (shift != int.MinValue) Same("unsigned shift " + shift, number >>> shift, PortableBigInteger.UnsignedShift(number, shift));
    }
}

var parsing = new List<string?> { null, "", "0", "1", " 111 \0", "111\0 bad", "0000000000000001",
    "0b1001", "+111", "-111", "11\0\0", " 111\0", "\0", "  " };
for (int i = 0; i < 900; i++)
{
    var cs = new char[i % 380 + 1];
    for (int j = 0; j < cs.Length; j++) cs[j] = random.Next(2) == 0 ? '0' : '1';
    parsing.Add(new string(cs));
}
foreach (string? text in parsing)
foreach (var style in new[] { NumberStyles.BinaryNumber, NumberStyles.AllowBinarySpecifier,
    NumberStyles.BinaryNumber | NumberStyles.AllowLeadingSign, (NumberStyles)int.MaxValue })
{
    var format = CultureInfo.InvariantCulture;
    Same("parse " + text, Outcome(() => BigInteger.Parse(text!, style, format)),
        Outcome(() => { PortableBigInteger.Parse(text, style, format, false, out var result); return result; }));
    Same("try parse " + text, Outcome(() => (BigInteger.TryParse(text, style, format, out var number), number)),
        Outcome(() => (PortableBigInteger.Parse(text, style, format, true, out var result), result)));
}

static int ShortestBits<T>(T value) where T : IBinaryInteger<T> => value.GetShortestBitLength();
static int GenericBytes<T>(T value) where T : IBinaryInteger<T> => value.GetByteCount();
static bool GenericWrite<T>(T value, byte[] bytes, bool big, out int count) where T : IBinaryInteger<T> =>
    big ? value.TryWriteBigEndian(bytes, out count) : value.TryWriteLittleEndian(bytes, out count);
void Same<T>(string label, T a, T b)
{
    compared++;
    if (!Equals(a, b) && ++failures <= 20) Console.Error.WriteLine($"{label}: {a} != {b}");
}
static object Outcome(Func<object> run)
{
    try { return run(); }
    catch (Exception e) { return (e.GetType(), (e as ArgumentException)?.ParamName); }
}
Console.WriteLine($"Portable BigInteger oracle: {compared} comparisons, {failures} failures.");
return failures == 0 ? 0 : 1;
