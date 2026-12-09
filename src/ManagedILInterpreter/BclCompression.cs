using System.IO.Compression;
using Mono.Cecil;
#if NETSTANDARD2_0
using ZLibCompressionOptions = ManagedILInterpreter.PortableCompressionOptions;
#endif

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const string CompressionAssemblyName = "System.IO.Compression";
        private const string GZipStreamName = "System.IO.Compression.GZipStream";
        private const string ZLibStreamName = "System.IO.Compression.ZLibStream";
        private const string DeflateStreamName = "System.IO.Compression.DeflateStream";
        private const string CompressionModeName = "System.IO.Compression.CompressionMode";
        private const string CompressionLevelName = "System.IO.Compression.CompressionLevel";
        private const string CompressionOptionsName = "System.IO.Compression.ZLibCompressionOptions";
        private const string CompressionStrategyName = "System.IO.Compression.ZLibCompressionStrategy";

        private sealed record CompressionBuffer(TypeReference Type, Stream Archive, MeteredStream Stream,
            IFrameworkValue BaseStream) : IFrameworkValue;
        private sealed record CompressionOptions(TypeReference Type, ZLibCompressionOptions Options) : IFrameworkValue;

        private static bool IsCompressionApi(MethodReference method)
        {
            var owner = method.DeclaringType;
            if (owner.FullName is not (GZipStreamName or ZLibStreamName or DeflateStreamName or CompressionOptionsName) ||
                !CapabilityType(owner, owner.FullName, CompressionAssemblyName) || !method.HasThis || method.ExplicitThis ||
                method.CallingConvention != MethodCallingConvention.Default || method is MethodSpecification ||
                method.HasGenericParameters)
            {
                return false;
            }

            if (owner.FullName == CompressionOptionsName)
            {
                var parameters = method.Parameters;
                var returns = method.ReturnType;
                return method.Name switch
                {
                    ".ctor" => parameters.Count == 0 && CapabilityType(returns, "System.Void"),
                    "get_CompressionLevel" => parameters.Count == 0 && CapabilityType(returns, "System.Int32"),
                    "get_CompressionStrategy" => parameters.Count == 0 && CapabilityType(returns, CompressionStrategyName, CompressionAssemblyName),
                    "set_CompressionLevel" => parameters is [var level] && CapabilityType(returns, "System.Void") &&
                        CapabilityType(level.ParameterType, "System.Int32"),
                    "set_CompressionStrategy" => parameters is [var strategy] && CapabilityType(returns, "System.Void") &&
                        CapabilityType(strategy.ParameterType, CompressionStrategyName, CompressionAssemblyName),
                    _ => false
                };
            }

            if (method.Name == ".ctor")
            {
                var p = method.Parameters;
                return CapabilityType(method.ReturnType, "System.Void") && p.Count is 2 or 3 &&
                    CapabilityType(p[0].ParameterType, "System.IO.Stream", "System.IO") &&
                    (CapabilityType(p[1].ParameterType, CompressionModeName, CompressionAssemblyName) ||
                    CapabilityType(p[1].ParameterType, CompressionLevelName, CompressionAssemblyName) ||
                    p.Count == 3 && CapabilityType(p[1].ParameterType, CompressionOptionsName, CompressionAssemblyName)) &&
                    (p.Count == 2 || CapabilityType(p[2].ParameterType, "System.Boolean"));
            }

            if (method.Name == "get_BaseStream")
            {
                return !method.HasParameters && CapabilityType(method.ReturnType, "System.IO.Stream", "System.IO");
            }

            return ScalarPlatformType(method.ReturnType) && method.Parameters.All(p => ScalarPlatformType(p.ParameterType)) &&
                IsStreamOperation(IoSignature(method));
        }

        private static MeteredStream OpenMeteredStream(ManagedVm vm, object? input, string parameter = "stream") => input switch
        {
            MemoryBuffer buffer => new MeteredStream(vm, buffer.Stream),
            CompressionBuffer buffer => buffer.Stream,
            ConsoleBuffer buffer => buffer.Stream,
            null => throw new ArgumentNullException(parameter),
            _ => throw new NotSupportedException("The stream is not managed by the mod interpreter.")
        };

        private static Stream CreateCompressionStream(string owner, Stream baseStream, string settingType, object? setting, bool leaveOpen)
        {
#if NETSTANDARD2_0
            PortableCompressionFormat format = owner switch
            {
                GZipStreamName => PortableCompressionFormat.Gzip,
                ZLibStreamName => PortableCompressionFormat.Zlib,
                DeflateStreamName => PortableCompressionFormat.Raw,
                _ => throw new InvalidOperationException(owner)
            };
            if (settingType == CompressionOptionsName)
            {
                var options = ((CompressionOptions?)setting)?.Options ?? throw new ArgumentNullException("compressionOptions");
                return new PortableCompressionStream(baseStream, format, writing: true, leaveOpen, options.CompressionLevel, options.CompressionStrategy);
            }
            int number = Convert.ToInt32(setting is GuestEnum item ? item.Value : setting);
            if (settingType == CompressionModeName)
            {
                return number switch
                {
                    (int)CompressionMode.Compress => new PortableCompressionStream(baseStream, format, writing: true, leaveOpen),
                    (int)CompressionMode.Decompress => format switch
                    {
                        PortableCompressionFormat.Gzip => new GZipStream(baseStream, CompressionMode.Decompress, leaveOpen),
                        PortableCompressionFormat.Raw => new DeflateStream(baseStream, CompressionMode.Decompress, leaveOpen),
                        _ => new PortableCompressionStream(baseStream, format, writing: false, leaveOpen)
                    },
                    _ => throw new ArgumentException("The value is not valid for the compression mode.", "mode")
                };
            }
            int level = number switch
            {
                0 => -1, // Optimal
                1 => 1,  // Fastest
                2 => 0,  // NoCompression
                3 => 9,  // SmallestSize
                _ => throw new ArgumentOutOfRangeException("compressionLevel")
            };
            return new PortableCompressionStream(baseStream, format, writing: true, leaveOpen, level);
#else
            if (settingType == CompressionOptionsName)
            {
                var options = ((CompressionOptions?)setting)?.Options;
                return owner switch
                {
                    GZipStreamName => new GZipStream(baseStream, options!, leaveOpen),
                    ZLibStreamName => new ZLibStream(baseStream, options!, leaveOpen),
                    DeflateStreamName => new DeflateStream(baseStream, options!, leaveOpen),
                    _ => throw new InvalidOperationException(owner)
                };
            }

            int value = Convert.ToInt32(setting is GuestEnum item ? item.Value : setting);
            return (owner, settingType) switch
            {
                (GZipStreamName, CompressionModeName) => new GZipStream(baseStream, (CompressionMode)value, leaveOpen),
                (ZLibStreamName, CompressionModeName) => new ZLibStream(baseStream, (CompressionMode)value, leaveOpen),
                (DeflateStreamName, CompressionModeName) => new DeflateStream(baseStream, (CompressionMode)value, leaveOpen),
                (GZipStreamName, CompressionLevelName) => new GZipStream(baseStream, (CompressionLevel)value, leaveOpen),
                (ZLibStreamName, CompressionLevelName) => new ZLibStream(baseStream, (CompressionLevel)value, leaveOpen),
                (DeflateStreamName, CompressionLevelName) => new DeflateStream(baseStream, (CompressionLevel)value, leaveOpen),
                _ => throw new InvalidOperationException(owner)
            };
#endif
        }

        private static bool TryCompression(ManagedVm vm, MethodReference method, object? target, object?[] args, bool construct, out object? result)
        {
            result = null;
            if (construct ? method.DeclaringType.Namespace != CompressionAssemblyName : target is not (CompressionBuffer or CompressionOptions))
                return false;
            if (method.DeclaringType.FullName == CompressionOptionsName && IsCompressionApi(method))
            {
                if (construct && method.Name == ".ctor")
                {
                    result = new CompressionOptions(method.DeclaringType, new ZLibCompressionOptions());
                    return true;
                }
                if (target is not CompressionOptions settings) return false;
                switch (method.Name)
                {
                    case "get_CompressionLevel": result = settings.Options.CompressionLevel; return true;
                    case "set_CompressionLevel": settings.Options.CompressionLevel = (int)args[0]!; return true;
                    case "get_CompressionStrategy": result = (int)settings.Options.CompressionStrategy; return true;
                    case "set_CompressionStrategy":
#if NETSTANDARD2_0
                        settings.Options.CompressionStrategy = Convert.ToInt32(args[0] is GuestEnum value ? value.Value : args[0]);
#else
                        settings.Options.CompressionStrategy = (ZLibCompressionStrategy)Convert.ToInt32(args[0] is GuestEnum value ? value.Value : args[0]);
#endif
                        return true;
                    default: return false;
                }
            }
            if (construct && method.Name == ".ctor" && IsCompressionApi(method))
            {
                var stream = OpenMeteredStream(vm, args[0]);
                bool leaveOpen = args.Length == 3 && (bool)args[2]!;
                var archive = CreateCompressionStream(method.DeclaringType.FullName, stream, method.Parameters[1].ParameterType.FullName, args[1], leaveOpen);
                result = new CompressionBuffer(method.DeclaringType, archive, new MeteredStream(vm, archive), (IFrameworkValue)args[0]!);
                return true;
            }

            if (target is not CompressionBuffer compression)
            {
                return false;
            }

            if (method.Name == "Dispose" && method.HasThis && method.FullName == "System.Void System.IDisposable::Dispose()")
            {
                compression.Stream.Dispose();
                return true;
            }
            if (!(Matches(method.DeclaringType, compression.Type) && IsCompressionApi(method)) &&
                !(method.DeclaringType.FullName == "System.IO.Stream" && IsMemoryIO(method)))
            {
                return false;
            }

            if (method.Name == "get_BaseStream")
            {
                var stream = compression.Archive switch
                {
                    GZipStream gzip => gzip.BaseStream,
#if NETSTANDARD2_0
                    PortableCompressionStream portable => portable.BaseStream,
#else
                    ZLibStream zlib => zlib.BaseStream,
#endif
                    DeflateStream deflate => deflate.BaseStream,
                    _ => throw new InvalidOperationException()
                };
                result = stream == null ? null : compression.BaseStream;
                return true;
            }

            return TryBoundStream(vm, method, compression.Stream, args, out result);
        }

        private static bool TryBoundStream(ManagedVm vm, MethodReference method, MeteredStream buffer, object?[] args, out object? result)
        {
            result = null;
            switch (method.Name)
            {
                case "get_CanRead": result = buffer.CanRead; return true;
                case "get_CanWrite": result = buffer.CanWrite; return true;
                case "get_CanSeek": result = buffer.CanSeek; return true;
                case "get_Length": result = buffer.Length; return true;
                case "get_Position": result = buffer.Position; return true;
                case "set_Position": buffer.Position = (long)args[0]!; return true;
                case "Seek": result = buffer.Seek((long)args[0]!, (SeekOrigin)(int)args[1]!); return true;
                case "SetLength": buffer.SetLength((long)args[0]!); return true;
                case "ReadByte": result = buffer.ReadByte(); return true;
                case "WriteByte": buffer.WriteByte((byte)args[0]!); return true;
                case "Read" or "Write" when args is [BclSpan bytes] && Matches(method.Parameters[0].ParameterType, bytes.Type):
                    result = TransferStreamSpan(vm, buffer, bytes, method.Name == "Write"); return true;
                case "Read": result = buffer.Read((byte[])args[0]!, (int)args[1]!, (int)args[2]!); return true;
                case "Write": buffer.Write((byte[])args[0]!, (int)args[1]!, (int)args[2]!); return true;
                case "CopyTo": CopyStream(vm, buffer, args); return true;
                case "Flush": buffer.Flush(); return true;
                case "Close" or "Dispose": buffer.Dispose(); return true;
                default: return false;
            }
        }

        private static void CopyStream(ManagedVm vm, Stream source, object?[] args)
        {
            var destination = OpenMeteredStream(vm, args[0], "destination");
            if (args.Length == 1)
            {
                source.CopyTo(destination);
                return;
            }

            int size = (int)args[1]!;
            if (size > ManagedVm.MaxBlockBytes)
            {
                throw new VmLimitException("Stream copy exceeds the guest block limit.");
            }
            source.CopyTo(destination, size);
        }
    }
}
