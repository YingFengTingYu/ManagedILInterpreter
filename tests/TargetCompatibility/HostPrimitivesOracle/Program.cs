using System.Runtime.InteropServices;
using System.Security.Cryptography;
using ManagedILInterpreter;
var random = new Random(737);
int cases = 0, failures = 0;
Host(null);
Host("");
Host(" ");
Host("ok");
char[] alphabet = "0123456789abcdefABCDEFxyé\0 ".ToCharArray();
var seed = new List<string> { "", "0", "g", "0G", "G0", "01A", "0gA", "01aB", "ABgg", "ABCDEF0" };
for (int i = 0; i < 1800; i++)
{
    var bytes = new byte[random.Next(1, 40)];
    random.NextBytes(bytes);
    string hex = Convert.ToHexString(bytes);
    Same("encode", hex, PortableHostHex.ToHexString(bytes));
    Same("encode lower", Convert.ToHexStringLower(bytes), PortableHostHex.ToHexStringLower(bytes));
    Same("decode", hex, Convert.ToHexString(PortableHostHex.FromHexString(hex.ToLowerInvariant())));
    Same("sha256", Convert.ToHexString(SHA256.HashData(bytes)), Convert.ToHexString(PortableHostHash.Sha256(bytes)));
    Same("md5", Convert.ToHexString(MD5.HashData(bytes)), Convert.ToHexString(PortableHostHash.Md5(bytes)));
    seed.Add(new string(Enumerable.Range(0, random.Next(0, 15)).Select(_ => alphabet[random.Next(alphabet.Length)]).ToArray()));
    seed.Add(hex + (i % 2 == 0 ? "A" : ""));
    decimal d = new((int)random.NextInt64(), (int)random.NextInt64(), (int)random.NextInt64(), i % 2 == 0, (byte)(i % 29));
    var cast = PortableHostBits.BitCast<decimal, Words>(d);
    Same("bitcast decimal", string.Join(",", decimal.GetBits(d)), string.Join(",", decimal.GetBits(PortableHostBits.BitCast<Words, decimal>(cast))));
    long example = random.NextInt64();
    Same("negative", Outcome(() => ArgumentOutOfRangeException.ThrowIfNegative(example)), Outcome(() => PortableHostGuards.ThrowIfNegative(example)));
    Same("positive", Outcome(() => ArgumentOutOfRangeException.ThrowIfNegativeOrZero(example)), Outcome(() => PortableHostGuards.ThrowIfNegativeOrZero(example)));
    Same("greater", Outcome(() => ArgumentOutOfRangeException.ThrowIfGreaterThan(example, 0)), Outcome(() => PortableHostGuards.ThrowIfGreaterThan(example, 0L)));
}

foreach (string value in seed)
for (int size = 0; size < 42; size++)
{
    var host = Enumerable.Repeat((byte)0xA5, size).ToArray();
    var port = host.ToArray();
    var a = Convert.FromHexString(value.AsSpan(), host, out int hc, out int hw);
    var b = PortableHostHex.FromHexString(value.AsSpan(), port, out int pc, out int pw);
    Same("decode status '" + value + "'/" + size, (a, hc, hw, Convert.ToHexString(host)), (b, pc, pw, Convert.ToHexString(port)));
}
Console.WriteLine($"Portable host primitives oracle: {cases} comparisons; {failures} differences.");
return failures == 0 ? 0 : 1;

void Host(string? value)
{
    Same("null guard", Outcome(() => ArgumentNullException.ThrowIfNull(value)), Outcome(() => PortableHostGuards.ThrowIfNull(value)));
    Same("empty guard", Outcome(() => ArgumentException.ThrowIfNullOrEmpty(value)), Outcome(() => PortableHostGuards.ThrowIfNullOrEmpty(value)));
    Same("whitespace guard", Outcome(() => ArgumentException.ThrowIfNullOrWhiteSpace(value)), Outcome(() => PortableHostGuards.ThrowIfNullOrWhiteSpace(value)));
    Same("disposed", Outcome(() => ObjectDisposedException.ThrowIf(value is not null, new MemoryStream())),
        Outcome(() => PortableHostGuards.ThrowIfDisposed(value is not null, new MemoryStream())));
}

void Same(string key, object? a, object? b)
{
    cases++;
    if (!Equals(a, b) && ++failures <= 32) Console.Error.WriteLine($"{key}: {a} != {b}");
}
static object? Outcome(Action call)
{
    try { call(); return null; }
    catch (ArgumentException ex) { return (ex.GetType(), ex.ParamName, (ex as ArgumentOutOfRangeException)?.ActualValue); }
    catch (ObjectDisposedException ex) { return (ex.GetType(), ex.ObjectName); }
}
[StructLayout(LayoutKind.Sequential)]
readonly record struct Words(uint A, uint B, uint C, uint D);
