using System;
using System.IO;
using ManagedILInterpreter.ZlibPort;
using ManagedILInterpreter.ZlibPort.Deflate;

namespace ManagedILInterpreter;

// Keep only heap state and scalar counters. The ref struct and its spans are created anew for each call.
internal sealed class PortableDeflater : IDisposable
{
    private DeflateState? state;
    private uint totalIn, totalOut, adler;
    private int dataType;

    public PortableDeflater(bool zlib, int level, int strategy)
    {
        var stream = new ZStream();
        int code = Deflater.DeflateInit(ref stream, level, Z_DEFLATED, zlib ? 15 : -15, level == 0 ? 7 : 8, strategy);
        if (code != Z_OK) throw new InvalidDataException("Unable to initialize the deflate encoder: " + stream.Message);
        Save(ref stream);
    }

    private void Save(ref ZStream stream)
    {
        state = stream.deflateState;
        totalIn = stream.total_in;
        totalOut = stream.total_out;
        adler = stream.Adler;
        dataType = stream.data_type;
    }

    private ZStream Restore() => new()
    {
        deflateState = state,
        total_in = totalIn,
        total_out = totalOut,
        Adler = adler,
        data_type = dataType
    };

    public bool Step(ReadOnlySpan<byte> input, Span<byte> output, int flush, out int consumed, out int written)
    {
        if (state is null) throw new ObjectDisposedException(nameof(PortableDeflater));
        var stream = Restore();
        stream.Input = input;
        stream.Output = output;
        int code = Deflater.Deflate(ref stream, flush);
        consumed = stream.NextIn;
        written = stream.NextOut;
        Save(ref stream);
        if (code < 0 && code != Z_BUF_ERROR) throw new InvalidDataException("Deflate failed: " + stream.Message);
        return code == Z_STREAM_END;
    }

    public void Dispose()
    {
        if (state is null) return;
        var stream = Restore();
        state = null;
        Deflater.DeflateEnd(ref stream);
    }
}
