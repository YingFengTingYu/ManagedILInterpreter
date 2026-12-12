using System.Text;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const string BinaryWriterName = "System.IO.BinaryWriter", BinaryReaderName = "System.IO.BinaryReader";
        private sealed record BinaryOutput(TypeReference Type, MemoryBuffer Buffer, BinaryWriter Writer, Encoding Encoding) : IFrameworkValue;
        private sealed record BinaryInput(TypeReference Type, MemoryBuffer Buffer, BinaryReader Reader) : IFrameworkValue;

        // BinaryReader/Writer provide the actual .NET wire format. All access stays on the VM's
        // memory stream; enforcing limits here includes prefix bytes, decoder reads and sparse writes.
        private sealed class MeteredStream(ManagedVm vm, Stream stream) : Stream
        {
            private int? remainingReadBytes;

            internal string? ReadText(Func<string?> read)
            {
                int? remaining = remainingReadBytes;
                remainingReadBytes = ManagedVm.MaxBlockBytes;
                try { return read(); }
                finally { remainingReadBytes = remaining; }
            }

            public override bool CanRead => stream.CanRead;
            public override bool CanWrite => stream.CanWrite;
            public override bool CanSeek => stream.CanSeek;
            public override long Length => stream.Length;
            public override long Position { get => stream.Position; set => stream.Position = value; }
            public override long Seek(long offset, SeekOrigin origin) => stream.Seek(offset, origin);
            public override void Flush() => stream.Flush();
            public override void SetLength(long value)
            {
                if (stream is MemoryStream && value > MaxCollectionLength)
                {
                    throw new VmLimitException("Memory stream exceeds the mod size limit.");
                }

                stream.SetLength(value);
            }
            public override int Read(byte[] buffer, int offset, int count)
            {
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_HOST
                PortableHostIO.ValidateBufferArguments(buffer, offset, count);
#else
                ValidateBufferArguments(buffer, offset, count);
#endif
                return Read(buffer.AsSpan(offset, count));
            }
#if NETSTANDARD2_0
            public int Read(Span<byte> buffer)
#else
            public override int Read(Span<byte> buffer)
#endif
            {
                if (buffer.Length > ManagedVm.MaxBlockBytes)
                {
                    throw new VmLimitException("Stream read exceeds the guest block limit.");
                }
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_HOST
                int used = PortableHostIO.Read(stream, buffer);
#else
                int used = stream.Read(buffer);
#endif
                if (remainingReadBytes is { } remaining)
                {
                    if (used > remaining)
                    {
                        throw new VmLimitException("Text stream read exceeds the guest block limit.");
                    }

                    remainingReadBytes = remaining - used;
                }
                vm.ChargeBlock(used);
                return used;
            }
            public override int ReadByte() { vm.Tick(); return stream.ReadByte(); }
            public override void Write(byte[] buffer, int offset, int count)
            {
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_HOST
                PortableHostIO.ValidateBufferArguments(buffer, offset, count);
#else
                ValidateBufferArguments(buffer, offset, count);
#endif
                Write(buffer.AsSpan(offset, count));
            }
#if NETSTANDARD2_0
            public void Write(ReadOnlySpan<byte> buffer)
#else
            public override void Write(ReadOnlySpan<byte> buffer)
#endif
            {
                if (stream is MemoryStream memory) CheckWrite(memory, buffer.Length);
                vm.ChargeBlock(buffer.Length);
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_HOST
                PortableHostIO.Write(stream, buffer);
#else
                stream.Write(buffer);
#endif
            }
            public override void WriteByte(byte value)
            {
                if (stream is MemoryStream memory) CheckWrite(memory, 1);
                vm.Tick();
                stream.WriteByte(value);
            }
            protected override void Dispose(bool disposing) { if (disposing) { stream.Dispose(); } base.Dispose(disposing); }
        }

        private static bool IsBinaryIO(MethodReference site)
        {
            if (!site.HasThis || !ValidScalarSignature(site))
            {
                return false;
            }

            var owner = site.DeclaringType.FullName;
            if (owner is not (BinaryReaderName or BinaryWriterName))
            {
                return false;
            }

            var p = site.Parameters;
            var returns = site.ReturnType.FullName;
            if (site.Name == ".ctor")
            {
                return returns == "System.Void" && p.Count is >= 1 and <= 3 &&
                p[0].ParameterType.FullName == "System.IO.Stream" && (p.Count < 2 || p[1].ParameterType.FullName == "System.Text.Encoding") &&
                (p.Count < 3 || p[2].ParameterType.MetadataType == MetadataType.Boolean);
            }

            if (site.Name == "get_BaseStream")
            {
                return p.Count == 0 && returns == "System.IO.Stream";
            }

            if (site.Name is "Close" or "Dispose" || owner == BinaryWriterName && site.Name == "Flush")
            {
                return p.Count == 0 && returns == "System.Void";
            }

            if (site.Name == "Write7BitEncodedInt" || site.Name == "Write7BitEncodedInt64")
            {
                return owner == BinaryWriterName &&
                            p.Count == 1 && returns == "System.Void" && p[0].ParameterType.FullName == (site.Name == "Write7BitEncodedInt64" ? "System.Int64" : "System.Int32");
            }

            if (p.Count == 3 && site.Name is "Write" or "Read")
            {
                return p[0].ParameterType.FullName is "System.Byte[]" or "System.Char[]" &&
                            p[1].ParameterType.MetadataType == MetadataType.Int32 && p[2].ParameterType.MetadataType == MetadataType.Int32 &&
                            (owner == BinaryWriterName && site.Name == "Write" && returns == "System.Void" ||
                             owner == BinaryReaderName && site.Name == "Read" && returns == "System.Int32");
            }

            if (owner == BinaryWriterName)
            {
                return site.Name == "Write" && returns == "System.Void" && p.Count == 1 &&
                            p[0].ParameterType.FullName is "System.Boolean" or "System.Byte" or "System.SByte" or "System.Char" or "System.Int16" or "System.UInt16" or
                                "System.Int32" or "System.UInt32" or "System.Int64" or "System.UInt64" or "System.Single" or "System.Double" or "System.Decimal" or
                                "System.String" or "System.Byte[]" or "System.Char[]";
            }

            if (site.Name is "ReadBytes" or "ReadChars")
            {
                return p is [{ ParameterType.MetadataType: MetadataType.Int32 }] &&
                            returns == (site.Name == "ReadBytes" ? "System.Byte[]" : "System.Char[]");
            }

            if (p.Count != 0)
            {
                return false;
            }

            return (site.Name, returns) switch
            {
                ("PeekChar" or "Read" or "Read7BitEncodedInt", "System.Int32") or ("Read7BitEncodedInt64", "System.Int64") => true,
                _ => returns is "System.Boolean" or "System.Byte" or "System.SByte" or "System.Char" or "System.Int16" or "System.UInt16" or
                    "System.Int32" or "System.UInt32" or "System.Int64" or "System.UInt64" or "System.Single" or "System.Double" or "System.Decimal" or "System.String" &&
                    site.Name.AsSpan().StartsWith("Read") && site.Name.AsSpan(4).SequenceEqual(returns.AsSpan(7))
            };
        }

        private static bool TryBinaryIO(ManagedVm vm, MethodReference site, object? target, object?[] args, bool construct, out object? result)
        {
            result = null;
            if (site.FullName == "System.Void System.IDisposable::Dispose()" && site.HasThis && target is BinaryInput or BinaryOutput)
            {
                if (target is BinaryInput input)
                {
                    input.Reader.Dispose();
                }
                else
                {
                    ((BinaryOutput)target).Writer.Dispose();
                }

                return true;
            }
            if (!IsBinaryIO(site))
            {
                return false;
            }

            bool write = site.DeclaringType.FullName == BinaryWriterName;
            if (construct && site.Name == ".ctor")
            {
                PortableHostGuards.ThrowIfNull(args[0], write ? "output" : "input");
                if (args[0] is not MemoryBuffer buffer)
                {
                    throw new VmFaultException("Binary I/O requires a mod memory stream.");
                }

                var stream = new MeteredStream(vm, buffer.Stream);
                var encoding = args.Length > 1 ? (Encoding?)args[1] ?? throw new ArgumentNullException("encoding") : null;
                bool leaveOpen = args.Length == 3 && (bool)args[2]!;
                result = write ? new BinaryOutput(site.DeclaringType, buffer, encoding == null ? new BinaryWriter(stream) : new BinaryWriter(stream, encoding, leaveOpen),
                    encoding ?? Encoding.UTF8) :
                    new BinaryInput(site.DeclaringType, buffer, encoding == null ? new BinaryReader(stream) : new BinaryReader(stream, encoding, leaveOpen));
                return true;
            }
            if (target is BinaryOutput output && write)
            {
                var writer = output.Writer;
                switch (site.Name)
                {
                    case "get_BaseStream": _ = writer.BaseStream; result = output.Buffer; return true;
                    case "Close": case "Dispose": writer.Dispose(); return true;
                    case "Flush": writer.Flush(); return true;
                    case "Write7BitEncodedInt": PortableHostTextIO.Write7BitInt(writer, (int)args[0]!); return true;
                    case "Write7BitEncodedInt64": PortableHostTextIO.Write7BitInt64(writer, (long)args[0]!); return true;
                    case "Write" when args.Length == 3:
                        if (site.Parameters[0].ParameterType.FullName == "System.Byte[]")
                        {
                            writer.Write((byte[])args[0]!, (int)args[1]!, (int)args[2]!);
                        }
                        else
                        {
                            var chars = (char[])args[0]!;
                            int offset = (int)args[1]!, count = (int)args[2]!;
                            CheckWrite(output.Buffer.Stream, output.Encoding.GetByteCount(chars, offset, count));
                            writer.Write(chars, offset, count);
                        }
                        return true;
                    case "Write":
                        switch (site.Parameters[0].ParameterType.FullName)
                        {
                            case "System.Boolean": writer.Write((bool)args[0]!); break;
                            case "System.Byte": writer.Write((byte)args[0]!); break;
                            case "System.SByte": writer.Write((sbyte)args[0]!); break;
                            case "System.Int16": writer.Write((short)args[0]!); break;
                            case "System.UInt16": writer.Write((ushort)args[0]!); break;
                            case "System.Int32": writer.Write((int)args[0]!); break;
                            case "System.UInt32": writer.Write((uint)args[0]!); break;
                            case "System.Int64": writer.Write((long)args[0]!); break;
                            case "System.UInt64": writer.Write((ulong)args[0]!); break;
                            case "System.Single": writer.Write((float)args[0]!); break;
                            case "System.Double": writer.Write((double)args[0]!); break;
                            case "System.Decimal": writer.Write((decimal)args[0]!); break;
                            case "System.Char": writer.Write((char)args[0]!); break;
                            case "System.String":
                                var text = (string)args[0]!;
                                CheckWrite(output.Buffer.Stream, output.Encoding.GetByteCount(text));
                                writer.Write(text); break;
                            case "System.Byte[]": writer.Write((byte[])args[0]!); break;
                            case "System.Char[]":
                                var chars = (char[])args[0]!;
                                CheckWrite(output.Buffer.Stream, output.Encoding.GetByteCount(chars));
                                writer.Write(chars); break;
                            default: return false;
                        }
                        return true;
                }
            }
            if (target is not BinaryInput source || write)
            {
                return false;
            }

            var reader = source.Reader;
            switch (site.Name)
            {
                case "get_BaseStream": _ = reader.BaseStream; result = source.Buffer; return true;
                case "Close": case "Dispose": reader.Dispose(); return true;
                case "Read" when args.Length == 3:
                    result = site.Parameters[0].ParameterType.FullName == "System.Byte[]" ? reader.Read((byte[])args[0]!, (int)args[1]!, (int)args[2]!) :
                        reader.Read((char[])args[0]!, (int)args[1]!, (int)args[2]!); return true;
                case "ReadBytes":
                case "ReadChars":
                    int count = (int)args[0]!;
                    CheckLength(count);
                    result = vm.TrackScalarArray((ArrayType)site.ReturnType, site.Name == "ReadBytes" ? reader.ReadBytes(count) : reader.ReadChars(count)); return true;
                case "ReadString":
                    var backing = source.Buffer.Stream;
                    long start = backing.Position;
                    int byteCount = PortableHostTextIO.Read7BitInt(reader);
                    if (byteCount > MaxCollectionLength)
                    {
                        throw new VmLimitException("Encoded string exceeds the mod size limit.");
                    }

                    backing.Position = start;
                    result = reader.ReadString(); return true;
                case "Read": result = reader.Read(); return true;
                case "PeekChar": result = reader.PeekChar(); return true;
                case "ReadChar": result = reader.ReadChar(); return true;
                case "ReadBoolean": result = reader.ReadBoolean(); return true;
                case "ReadByte": result = reader.ReadByte(); return true;
                case "ReadSByte": result = reader.ReadSByte(); return true;
                case "ReadInt16": result = reader.ReadInt16(); return true;
                case "ReadUInt16": result = reader.ReadUInt16(); return true;
                case "ReadInt32": result = reader.ReadInt32(); return true;
                case "ReadUInt32": result = reader.ReadUInt32(); return true;
                case "ReadInt64": result = reader.ReadInt64(); return true;
                case "ReadUInt64": result = reader.ReadUInt64(); return true;
                case "ReadSingle": result = reader.ReadSingle(); return true;
                case "ReadDouble": result = reader.ReadDouble(); return true;
                case "ReadDecimal": result = reader.ReadDecimal(); return true;
                case "Read7BitEncodedInt": result = PortableHostTextIO.Read7BitInt(reader); return true;
                case "Read7BitEncodedInt64": result = PortableHostTextIO.Read7BitInt64(reader); return true;
                default: return false;
            }
        }
    }
}
