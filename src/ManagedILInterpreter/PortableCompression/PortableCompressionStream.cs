using System;
using System.Buffers.Binary;
using System.IO;
using ICSharpCode.SharpZipLib;
using ICSharpCode.SharpZipLib.Zip.Compression;

namespace ManagedILInterpreter;

internal sealed class PortableCompressionOptions
{
    private int level = -1, strategy;
    public int CompressionLevel
    {
        get => level;
        set
        {
            if (value < -1 || value > 9) throw new ArgumentOutOfRangeException(nameof(value), value, "Compression level must be between -1 and 9.");
            level = value;
        }
    }

    public int CompressionStrategy
    {
        get => strategy;
        set
        {
            if (value < Z_DEFAULT_STRATEGY || value > Z_FIXED) throw new ArgumentOutOfRangeException(nameof(value), value, "Invalid compression strategy.");
            strategy = value;
        }
    }
}

internal enum PortableCompressionFormat { Raw, Zlib, Gzip }

internal sealed class PortableCompressionStream : Stream
{
    private readonly PortableCompressionFormat format;
    private readonly bool leaveOpen, writing;
    private readonly PortableDeflater? compressor;
    private readonly Inflater? inflater;
    private readonly byte[] buffer = new byte[8192];
    private Stream? stream;
    private bool hasWritten, finished;
    private uint crc = uint.MaxValue, size;
    private readonly int level, strategy;
    private static readonly uint[] CrcTable = BuildCrcTable();

    // The compatibility writer handles all three formats and all compression strategies.
    // The reader is used for the zlib wrapper, which does not exist in the old framework.
    public PortableCompressionStream(Stream stream, PortableCompressionFormat format, bool writing, bool leaveOpen, int level = -1, int strategy = 0)
    {
        PortableHostGuards.ThrowIfNull(stream);
        if (writing ? !stream.CanWrite : !stream.CanRead)
            throw new ArgumentException(writing ? "Stream does not support writing." : "Stream does not support reading.", nameof(stream));
        if (!writing && format != PortableCompressionFormat.Zlib) throw new ArgumentOutOfRangeException(nameof(format));
        this.stream = stream;
        this.format = format;
        this.writing = writing;
        this.leaveOpen = leaveOpen;
        this.level = level;
        this.strategy = strategy;
        if (writing) compressor = new PortableDeflater(format == PortableCompressionFormat.Zlib, level, strategy);
        else inflater = new Inflater(noHeader: false);
    }

    public Stream? BaseStream => stream;
    public override bool CanRead => !writing && (stream?.CanRead ?? false);
    public override bool CanWrite => writing && (stream?.CanWrite ?? false);
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    private Stream Open => stream ?? throw new ObjectDisposedException(format switch
    {
        PortableCompressionFormat.Raw => "System.IO.Compression.DeflateStream",
        PortableCompressionFormat.Gzip => "System.IO.Compression.GZipStream",
        _ => "System.IO.Compression.ZLibStream"
    });

    public override int Read(byte[] buffer, int offset, int count)
    {
        PortableHostIO.ValidateBufferArguments(buffer, offset, count);
        if (writing) throw new InvalidOperationException("Reading from the compression stream is not supported.");
        Stream source = Open;
        if (finished) return 0;
        try
        {
            Inflater codec = inflater!;
            while (true)
            {
                int n = codec.Inflate(buffer, offset, count);
                if (codec.IsFinished) finished = true;
                if (n != 0 || finished) return n;
                if (codec.IsNeedingDictionary) throw new InvalidDataException("A preset zlib dictionary is not supported.");
                if (!codec.IsNeedingInput)
                {
                    if (count == 0) return 0;
                    throw new InvalidDataException("Zlib decompression could not make progress.");
                }
                // Match the .NET 10 default: a stream with no more input does not throw just
                // for failing to reach its trailer; an available bad checksum still throws.
                int got = source.Read(this.buffer, 0, this.buffer.Length);
                if (got <= 0) return 0;
                if (got > this.buffer.Length) throw new InvalidDataException("Invalid compressed stream read length.");
                codec.SetInput(this.buffer, 0, got);
                if (count == 0) return 0;
            }
        }
        catch (SharpZipBaseException) { throw new InvalidDataException("The archive contains invalid zlib data."); }
    }

    private void BeginGzip(Stream target)
    {
        byte flags = level == 9 ? (byte)2 : level is 0 or 1 || strategy >= Z_HUFFMAN_ONLY ? (byte)4 : (byte)0;
        byte[] header = [0x1f, 0x8b, 8, 0, 0, 0, 0, 0, flags, 3];
        target.Write(header, 0, header.Length);
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        PortableHostIO.ValidateBufferArguments(buffer, offset, count);
        if (!writing) throw new InvalidOperationException("Writing to the decompression stream is not supported.");
        Stream target = Open;
        if (count == 0) return;
        ReadOnlySpan<byte> bytes = buffer.AsSpan(offset, count);
        if (format == PortableCompressionFormat.Gzip)
        {
            if (!hasWritten) BeginGzip(target);
            foreach (byte value in bytes) crc = (crc >> 8) ^ CrcTable[(byte)(crc ^ value)];
            size = unchecked(size + (uint)bytes.Length);
        }
        hasWritten = true;
        while (!bytes.IsEmpty)
        {
            compressor!.Step(bytes, this.buffer, Z_NO_FLUSH, out int consumed, out int written);
            if (written != 0) target.Write(this.buffer, 0, written);
            if (consumed == 0 && written == 0) throw new InvalidDataException("Deflate encoder could not make progress.");
            bytes = bytes[consumed..];
        }
    }

    public override void Flush()
    {
        Stream target = Open;
        if (!writing) return;
        if (hasWritten)
        {
            int written;
            do
            {
                compressor!.Step(default, buffer, Z_SYNC_FLUSH, out _, out written);
                if (written != 0) target.Write(buffer, 0, written);
            } while (written == buffer.Length);
        }
        target.Flush();
    }

    protected override void Dispose(bool disposing)
    {
        try
        {
            if (!disposing || stream is not { } target) return;
            try
            {
                if (writing && hasWritten)
                {
                    bool done;
                    do
                    {
                        done = compressor!.Step(default, buffer, Z_FINISH, out _, out int written);
                        if (written != 0) target.Write(buffer, 0, written);
                        if (!done && written == 0) throw new InvalidDataException("Deflate encoder could not finish.");
                    } while (!done);
                    if (format == PortableCompressionFormat.Gzip)
                    {
                        BinaryPrimitives.WriteUInt32LittleEndian(buffer, ~crc);
                        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(4), size);
                        target.Write(buffer, 0, 8);
                    }
                }
            }
            finally
            {
                stream = null;
                compressor?.Dispose();
                if (!leaveOpen) target.Dispose();
            }
        }
        finally { base.Dispose(disposing); }
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint value = i;
            for (int j = 0; j < 8; j++) value = (value >> 1) ^ ((value & 1) == 0 ? 0u : 0xedb88320u);
            table[i] = value;
        }
        return table;
    }
}
