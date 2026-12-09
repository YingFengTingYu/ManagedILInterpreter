extern alias compat;
using System.IO.Compression;
using PortableCompressionFormat = compat::ManagedILInterpreter.PortableCompressionFormat;
using PortableCompressionOptions = compat::ManagedILInterpreter.PortableCompressionOptions;
using PortableCompressionStream = compat::ManagedILInterpreter.PortableCompressionStream;

var random = new Random(47828);
int crossChecks = 0, exactPayloads = 0;
var options = new PortableCompressionOptions();
if (options.CompressionLevel != -1 || options.CompressionStrategy != 0)
    throw new Exception("Unexpected default options.");
foreach (int invalid in new[] { int.MinValue, -2, 10, int.MaxValue })
    SameException(() => options.CompressionLevel = invalid, () => new ZLibCompressionOptions { CompressionLevel = invalid });
foreach (int invalid in new[] { int.MinValue, -1, 5, int.MaxValue })
    SameException(() => options.CompressionStrategy = invalid, () => new ZLibCompressionOptions { CompressionStrategy = (ZLibCompressionStrategy)invalid });

foreach (PortableCompressionFormat format in Enum.GetValues<PortableCompressionFormat>())
foreach (int level in Enumerable.Range(-1, 11))
foreach (int strategy in Enumerable.Range(0, 5))
foreach (int length in new[] { 0, 1, 31, 323, 3079, 71321 })
foreach (int chunk in new[] { 1, 7, 1777 })
{
    byte[] input = new byte[length];
    random.NextBytes(input);
    input.AsSpan(length / 4, length / 2).Fill(19);
    var stockBytes = MakePortableOrStock(format, level, strategy, input, chunk, usePortable: false);
    var portableBytes = MakePortableOrStock(format, level, strategy, input, chunk, usePortable: true);
    if (stockBytes.SequenceEqual(portableBytes)) exactPayloads++;
    try
    {
        using var backing = new SegmentedStream(portableBytes, chunk);
        using var stockReader = StockReader(format, backing);
        VerifyOutput(stockReader, input, 1 + chunk % 333);

        if (format == PortableCompressionFormat.Zlib)
        {
            using var stockInput = new SegmentedStream(stockBytes, chunk);
            using var portableInput = new SegmentedStream(portableBytes, chunk);
            using var reader1 = new PortableCompressionStream(stockInput, format, writing: false, leaveOpen: true);
            using var reader2 = new PortableCompressionStream(portableInput, format, writing: false, leaveOpen: true);
            VerifyOutput(reader1, input, 1 + chunk % 333);
            VerifyOutput(reader2, input, 1 + chunk % 333);
        }
    }
    catch (Exception ex)
    {
        throw new Exception($"Format={format}, level={level}, strategy={strategy}, size={length}, chunk={chunk}.", ex);
    }
    crossChecks++;
}

// Independent side effects: a sync flush makes the expected prefix visible (without an end marker).
foreach (PortableCompressionFormat format in Enum.GetValues<PortableCompressionFormat>())
{
    using var data = new MemoryStream();
    var writer = new PortableCompressionStream(data, format, writing: true, leaveOpen: true);
    byte[] prefix = Enumerable.Repeat((byte)119, 3000).ToArray();
    writer.Write(prefix, 0, prefix.Length);
    writer.Flush();
    using var partial = StockReader(format, new MemoryStream(data.ToArray()));
    VerifyOutput(partial, prefix, 167);
    writer.Dispose();
    if (writer.BaseStream is not null || !data.CanRead || writer.CanWrite)
        throw new Exception("Disposed portable stream ownership mismatch.");
    using var full = StockReader(format, new MemoryStream(data.ToArray()));
    VerifyOutput(full, prefix, 167);
}
{
    var sink = new MemoryStream();
    using (var writer = new PortableCompressionStream(sink, PortableCompressionFormat.Zlib, writing: true, leaveOpen: false))
        writer.WriteByte(17);
    if (sink.CanRead) throw new Exception("Compressed stream did not own its backing stream.");

    var raw = Enumerable.Repeat((byte)73, 5017).ToArray();
    var bytes = MakePortableOrStock(PortableCompressionFormat.Zlib, -1, 0, raw, 17, usePortable: false);
    bytes[^1] ^= 0x01;
    using var a = new ZLibStream(new MemoryStream(bytes), CompressionMode.Decompress);
    using var b = new PortableCompressionStream(new MemoryStream(bytes), PortableCompressionFormat.Zlib, writing: false, leaveOpen: false);
    var stockError = Capture(() => a.CopyTo(Stream.Null));
    var portableError = Capture(() => b.CopyTo(Stream.Null));
    if (stockError != portableError || stockError.Item1 != typeof(InvalidDataException))
        throw new Exception("Invalid checksum did not fail.");
}
Console.WriteLine($"Portable compression: {crossChecks} format/level/strategy/chunk cases passed; {exactPayloads} compressed byte sequences identical to pinned .NET 10.");

static byte[] MakePortableOrStock(PortableCompressionFormat format, int level, int strategy, byte[] input, int chunk, bool usePortable)
{
    using var data = new MemoryStream();
    var options = new ZLibCompressionOptions { CompressionLevel = level, CompressionStrategy = (ZLibCompressionStrategy)strategy };
    using (Stream stream = usePortable ? new PortableCompressionStream(data, format, writing: true, leaveOpen: true, level, strategy) :
        format switch
        {
            PortableCompressionFormat.Raw => new DeflateStream(data, options, true),
            PortableCompressionFormat.Zlib => new ZLibStream(data, options, true),
            _ => new GZipStream(data, options, true)
        })
    {
        stream.Flush();
        for (int pos = 0; pos < input.Length; pos += chunk)
        {
            stream.Write(input, pos, Math.Min(chunk, input.Length - pos));
            if (pos == (input.Length / 2 / chunk) * chunk) stream.Flush();
        }
        stream.Flush();
    }
    return data.ToArray();
}

static Stream StockReader(PortableCompressionFormat format, Stream backing) => format switch
{
    PortableCompressionFormat.Raw => new DeflateStream(backing, CompressionMode.Decompress),
    PortableCompressionFormat.Zlib => new ZLibStream(backing, CompressionMode.Decompress),
    _ => new GZipStream(backing, CompressionMode.Decompress)
};

static void VerifyOutput(Stream stream, byte[] expected, int chunk)
{
    using var output = new MemoryStream();
    byte[] buffer = new byte[chunk + 6];
    while (true)
    {
        int n = stream.Read(buffer, 3, chunk);
        if (n == 0) break;
        output.Write(buffer, 3, n);
    }
    if (!output.ToArray().SequenceEqual(expected))
        throw new Exception($"Inflation mismatch: wanted {expected.Length}, got {output.Length}.");
}

static (Type?, string?) Capture(Action action)
{
    try { action(); return default; }
    catch (Exception ex) { return (ex.GetType(), (ex as ArgumentException)?.ParamName); }
}

static void SameException(Action portable, Action stock)
{
    if (Capture(portable) != Capture(stock)) throw new Exception("Exception mismatch.");
}

sealed class SegmentedStream(byte[] bytes, int segment) : MemoryStream(bytes)
{
    public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, segment));
    public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(buffer.Length, segment)]);
}
