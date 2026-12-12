using System.Globalization;
using System.Text;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        internal static bool IsUnsafeUnbox(MethodReference method) =>
            method is GenericInstanceMethod { Name: "Unbox", HasThis: false, ExplicitThis: false,
                GenericArguments.Count: 1, ElementMethod.GenericParameters.Count: 1, CallingConvention: MethodCallingConvention.Generic } site &&
            CapabilityType(site.DeclaringType, "System.Runtime.CompilerServices.Unsafe", "System.Runtime.CompilerServices.Unsafe") &&
            site.Parameters is [{ ParameterType: var input }] && CapabilityType(input, "System.Object") &&
            site.ReturnType is ByReferenceType { ElementType: GenericParameter { Type: GenericParameterType.Method, Position: 0 } slot } &&
            slot.Owner == site.ElementMethod;

        private sealed record MemoryBuffer(TypeReference Type, MemoryStream Stream) : IFrameworkValue;
        private sealed record TextBuffer(TypeReference Type, TextWriter Writer, object? Provider, IFrameworkValue? BaseStream = null) : IFrameworkValue;
        private sealed record ReaderBuffer(TypeReference Type, TextReader Reader, IFrameworkValue? BaseStream = null) : IFrameworkValue;

        // The verifier and runtime share this list. Calls through Stream or TextWriter
        // are implemented only when the receiver is a buffer created by this VM.
        internal static bool IsMemoryIO(MethodReference method)
        {
            if (IsCompressionApi(method)) return true;

            var owner = method.DeclaringType.FullName;
            if (owner is BinaryReaderName or BinaryWriterName)
            {
                return IsBinaryIO(method);
            }

            if (owner is not ("System.IO.MemoryStream" or "System.IO.Stream" or "System.IO.StringWriter" or "System.IO.TextWriter" or
                            "System.IO.StringReader" or "System.IO.TextReader" or "System.IO.StreamReader" or "System.IO.StreamWriter") ||
                            !method.HasThis || !ValidScalarSignature(method))
            {
                return false;
            }

            var signature = IoSignature(method);
            if (owner is "System.IO.StreamReader" or "System.IO.StreamWriter" && IsTextStreamMember(owner, signature))
            {
                return true;
            }
            if (owner is "System.IO.StringReader" or "System.IO.TextReader" or "System.IO.StreamReader")
            {
                return owner == "System.IO.StringReader" && signature == "System.Void .ctor(System.String)" ||
                                owner == "System.IO.TextReader" && signature is "System.Void .ctor()" or "System.Void Dispose(System.Boolean)" ||
                                signature is "System.Void Close()" or "System.Void Dispose()" or "System.Int32 Peek()" or "System.Int32 Read()"
                                or "System.String ReadLine()" or "System.String ReadToEnd()" or "System.Int32 Read(System.Char[],System.Int32,System.Int32)"
                                or "System.Int32 ReadBlock(System.Char[],System.Int32,System.Int32)";
            }

            bool stream = owner is "System.IO.Stream" or "System.IO.MemoryStream";
            if (signature is "System.Void Dispose()" or "System.Void Close()" or "System.Void Flush()")
            {
                return true;
            }

            if (stream)
            {
                if (owner == "System.IO.Stream" && signature == "System.Void .ctor()")
                {
                    return true;
                }

                if (owner == "System.IO.MemoryStream" && signature is "System.Void .ctor()" or "System.Void .ctor(System.Int32)" or
                                    "System.Void .ctor(System.Byte[])" or "System.Void .ctor(System.Byte[],System.Boolean)" or
                                    "System.Void .ctor(System.Byte[],System.Int32,System.Int32)" or "System.Void .ctor(System.Byte[],System.Int32,System.Int32,System.Boolean)" or
                                    "System.Void .ctor(System.Byte[],System.Int32,System.Int32,System.Boolean,System.Boolean)" or
                                    "System.Byte[] ToArray()" or "System.Byte[] GetBuffer()" or "System.Int32 get_Capacity()" or "System.Void set_Capacity(System.Int32)")
                {
                    return true;
                }

                return IsStreamOperation(signature);
            }
            if (owner == "System.IO.StringWriter" && signature is "System.Void .ctor()" or "System.Void .ctor(System.IFormatProvider)" or
                "System.String ToString()")
            {
                return true;
            }

            if (signature is "System.String get_NewLine()" or "System.Void set_NewLine(System.String)" or
                            "System.IFormatProvider get_FormatProvider()" or "System.Void WriteLine()" or
                            "System.Text.Encoding get_Encoding()")
            {
                return true;
            }

            return IsTextWrite(method);
        }

        private static string IoSignature(MethodReference method)
        {
            var fullName = method.FullName;
            return fullName[..fullName.IndexOf(' ')] + " " + fullName[(fullName.IndexOf("::", StringComparison.Ordinal) + 2)..];
        }

        private static bool IsStreamOperation(string signature) => signature is
            "System.Int64 get_Length()" or "System.Int64 get_Position()" or "System.Void set_Position(System.Int64)" or
            "System.Boolean get_CanRead()" or "System.Boolean get_CanWrite()" or "System.Boolean get_CanSeek()" or
            "System.Int32 ReadByte()" or "System.Void WriteByte(System.Byte)" or "System.Int64 Seek(System.Int64,System.IO.SeekOrigin)" or
            "System.Void SetLength(System.Int64)" or "System.Int32 Read(System.Byte[],System.Int32,System.Int32)" or
            "System.Int32 Read(System.Span`1<System.Byte>)" or "System.Void Write(System.ReadOnlySpan`1<System.Byte>)" or
            "System.Void Write(System.Byte[],System.Int32,System.Int32)" or "System.Void CopyTo(System.IO.Stream)" or
            "System.Void CopyTo(System.IO.Stream,System.Int32)" or "System.Void Dispose()" or "System.Void Close()" or "System.Void Flush()";

        private static bool IsTextWrite(MethodReference method)
        {
            if (method.Name is not ("Write" or "WriteLine") || method.ReturnType.MetadataType != MetadataType.Void)
            {
                return false;
            }

            var p = method.Parameters;
            if (p.Count == 0)
            {
                return method.Name == "WriteLine";
            }

            if (p.Count == 1)
            {
                return p[0].ParameterType.FullName is "System.String" or "System.Char" or "System.Char[]" or
                            "System.Object" or "System.Int32" or "System.UInt32" or "System.Int64" or "System.UInt64" or "System.Boolean" or
                            "System.Single" or "System.Double" or "System.Decimal";
            }

            if (p.Count == 3 && p[0].ParameterType.FullName == "System.Char[]" && p[1].ParameterType.MetadataType == MetadataType.Int32 &&
                            p[2].ParameterType.MetadataType == MetadataType.Int32)
            {
                return true;
            }

            return p.Count is >= 2 and <= 4 && p[0].ParameterType.MetadataType == MetadataType.String &&
                            (p.Skip(1).All(parameter => parameter.ParameterType.MetadataType == MetadataType.Object) ||
                             p.Count == 2 && p[1].ParameterType.FullName == "System.Object[]");
        }

        private static bool TryMemory(ManagedVm vm, MethodReference method, object? target, object?[] args, bool construct, out object? result)
        {
            if (method.DeclaringType.FullName is BinaryReaderName or BinaryWriterName || target is BinaryOutput or BinaryInput)
            {
                return TryBinaryIO(vm, method, target, args, construct, out result);
            }

            result = null;
            if (TryCompression(vm, method, target, args, construct, out result)) return true;
            if (target is ConsoleBuffer console && (method.DeclaringType.FullName == "System.IO.Stream" && IsMemoryIO(method) ||
                method.HasThis && method.FullName == "System.Void System.IDisposable::Dispose()"))
            {
                return TryBoundStream(vm, method, console.Stream, args, out result);
            }

            if (construct && method.DeclaringType.FullName == "System.String" && method.HasThis && ValidScalarSignature(method))
            {
                switch (method.FullName)
                {
                    case "System.Void System.String::.ctor(System.Char*)":
                    case "System.Void System.String::.ctor(System.Char*,System.Int32,System.Int32)":
                    case "System.Void System.String::.ctor(System.SByte*)":
                    case "System.Void System.String::.ctor(System.SByte*,System.Int32,System.Int32)":
                    case "System.Void System.String::.ctor(System.SByte*,System.Int32,System.Int32,System.Text.Encoding)":
                        return vm.TryMemoryString(method, args, out result);
                }
            }
            if (method.DeclaringType.FullName == "System.Buffer" && !method.HasThis && ValidScalarSignature(method))
            {
                static Array Storage(object? value) => value is GuestRectangularArray matrix ? matrix.Storage : (Array)value!;
                switch (method.FullName)
                {
                    case "System.Int32 System.Buffer::ByteLength(System.Array)":
                        result = Buffer.ByteLength(Storage(args[0])); return true;
                    case "System.Byte System.Buffer::GetByte(System.Array,System.Int32)":
                        result = Buffer.GetByte(Storage(args[0]), (int)args[1]!); return true;
                    case "System.Void System.Buffer::SetByte(System.Array,System.Int32,System.Byte)":
                        Buffer.SetByte(Storage(args[0]), (int)args[1]!, (byte)args[2]!); return true;
                    case "System.Void System.Buffer::BlockCopy(System.Array,System.Int32,System.Array,System.Int32,System.Int32)":
                        Buffer.BlockCopy(Storage(args[0]), (int)args[1]!, Storage(args[2]), (int)args[3]!, (int)args[4]!); return true;
                    case "System.Void System.Buffer::MemoryCopy(System.Void*,System.Void*,System.Int64,System.Int64)":
                    case "System.Void System.Buffer::MemoryCopy(System.Void*,System.Void*,System.UInt64,System.UInt64)":
                        if (args[2] is long capacity && args[3] is long count && count > capacity ||
                            args[2] is ulong ucapacity && args[3] is ulong ucount && ucount > ucapacity)
                        {
                            throw new ArgumentOutOfRangeException("sourceBytesToCopy");
                        }

                        ulong length = Convert.ToUInt64(args[3]);
                        if (length > ManagedVm.MaxBlockBytes)
                        {
                            throw new VmLimitException("Memory copy exceeds the guest block limit.");
                        }

                        vm.ChargeBlock((int)length);
                        if (length == 0)
                        {
                            return true;
                        }

                        var bytes = new byte[(int)length];
                        vm.AsPointer(args[0]).Access(bytes, write: false);
                        vm.AsPointer(args[1]).Access(bytes, write: true);
                        return true;
                }
            }
            if (target is GuestObject guest && TryGuestIoDispose(vm, method, guest))
            {
                return true;
            }
            if (method.HasThis && target is (MemoryBuffer or TextBuffer or ReaderBuffer) &&
                method.FullName == "System.Void System.IDisposable::Dispose()")
            {
                if (target is MemoryBuffer disposable)
                {
                    disposable.Stream.Dispose();
                }
                else if (target is ReaderBuffer reader)
                {
                    reader.Reader.Dispose();
                }
                else
                {
                    ((TextBuffer)target).Writer.Dispose();
                }

                return true;
            }
            if (target is TextBuffer formatted && method.FullName == "System.String System.Object::ToString()" && method.HasThis)
            {
                result = formatted.Writer.ToString(); return true;
            }
            if (!IsMemoryIO(method))
            {
                return false;
            }

            if (method.FullName == "System.Void System.IO.TextReader::.ctor()")
            {
                return !construct && target is GuestObject;
            }
            if (!construct && target is GuestObject && method.FullName == "System.Void System.IO.Stream::.ctor()")
            {
                return true;
            }
            if (construct && method.Name == ".ctor")
            {
                if (method.DeclaringType.FullName is "System.IO.StreamReader" or "System.IO.StreamWriter")
                {
                    result = OpenTextStream(vm, method, args);
                    return true;
                }
                if (method.DeclaringType.FullName == "System.IO.MemoryStream")
                {
                    if (args is [int size])
                    {
                        CheckLength(size);
                    }

                    var stream = args.Length switch
                    {
                        0 => new MemoryStream(),
                        1 when args[0] is int capacity => new MemoryStream(capacity),
                        1 => new MemoryStream((byte[])args[0]!),
                        2 => new MemoryStream((byte[])args[0]!, (bool)args[1]!),
                        3 => new MemoryStream((byte[])args[0]!, (int)args[1]!, (int)args[2]!),
                        4 => new MemoryStream((byte[])args[0]!, (int)args[1]!, (int)args[2]!, (bool)args[3]!),
                        _ => new MemoryStream((byte[])args[0]!, (int)args[1]!, (int)args[2]!, (bool)args[3]!, (bool)args[4]!)
                    };
                    result = new MemoryBuffer(method.DeclaringType, stream);
                }
                else if (method.DeclaringType.FullName == "System.IO.StringReader")
                {
                    result = new ReaderBuffer(method.DeclaringType, new StringReader((string)args[0]!));
                }
                else
                {
                    var provider = args.Length == 0 ? vm.Profile.CurrentCulture : args[0] ?? vm.Profile.CurrentCulture;
                    var writer = new StringWriter(new StringBuilder(16, MaxCollectionLength), provider as CultureInfo);
                    result = new TextBuffer(method.DeclaringType, writer, provider);
                }
                return true;
            }
            if (target is MemoryBuffer memory && method.DeclaringType.FullName is "System.IO.MemoryStream" or "System.IO.Stream")
            {
                var stream = memory.Stream;
                switch (method.Name)
                {
                    case "get_CanRead": result = stream.CanRead; return true;
                    case "get_CanWrite": result = stream.CanWrite; return true;
                    case "get_CanSeek": result = stream.CanSeek; return true;
                    case "get_Length": result = stream.Length; return true;
                    case "get_Position": result = stream.Position; return true;
                    case "set_Position": stream.Position = (long)args[0]!; return true;
                    case "get_Capacity": result = stream.Capacity; return true;
                    case "set_Capacity": CheckLength((int)args[0]!); stream.Capacity = (int)args[0]!; return true;
                    case "Seek": result = stream.Seek((long)args[0]!, (SeekOrigin)(int)args[1]!); return true;
                    case "SetLength":
                        long length = (long)args[0]!;
                        if (length > MaxCollectionLength)
                        {
                            throw new VmLimitException("Memory stream exceeds the mod size limit.");
                        }

                        stream.SetLength(length); return true;
                    case "ReadByte": result = stream.ReadByte(); return true;
                    case "Read" or "Write" when args is [BclSpan bytes] && Matches(method.Parameters[0].ParameterType, bytes.Type):
                        result = TransferStreamSpan(vm, new MeteredStream(vm, stream), bytes, method.Name == "Write"); return true;
                    case "Read": result = stream.Read((byte[])args[0]!, (int)args[1]!, (int)args[2]!); return true;
                    case "WriteByte":
                        CheckWrite(stream, 1); stream.WriteByte((byte)args[0]!); return true;
                    case "Write":
                        CheckWrite(stream, (int)args[2]!);
                        stream.Write((byte[])args[0]!, (int)args[1]!, (int)args[2]!); return true;
                    case "CopyTo": CopyStream(vm, stream, args); return true;
                    case "ToArray": result = vm.TrackScalarArray((ArrayType)method.ReturnType, stream.ToArray()); return true;
                    case "GetBuffer": result = vm.TrackScalarArray((ArrayType)method.ReturnType, stream.GetBuffer()); return true;
                    case "Flush": stream.Flush(); return true;
                    case "Dispose": case "Close": stream.Dispose(); return true;
                }
            }
            if (target is ReaderBuffer input && method.DeclaringType.FullName is "System.IO.StringReader" or "System.IO.TextReader" or "System.IO.StreamReader")
            {
                var source = input.Reader;
                switch (method.Name)
                {
                    case "get_EndOfStream" when input.Reader is StreamReader sr: result = sr.EndOfStream; return true;
                    case "get_CurrentEncoding" when input.Reader is StreamReader sr: result = sr.CurrentEncoding; return true;
                    case "get_BaseStream": result = input.BaseStream; return true;
                    case "Peek": result = source.Peek(); return true;
                    case "Read" when args.Length == 0: result = source.Read(); return true;
                    case "Read": result = source.Read((char[])args[0]!, (int)args[1]!, (int)args[2]!); return true;
                    case "ReadBlock": result = source.ReadBlock((char[])args[0]!, (int)args[1]!, (int)args[2]!); return true;
                    case "ReadLine": result = input.BaseStream is CompressionBuffer lineStream ? lineStream.Stream.ReadText(source.ReadLine) : source.ReadLine(); return true;
                    case "ReadToEnd": result = input.BaseStream is CompressionBuffer textStream ? textStream.Stream.ReadText(source.ReadToEnd) : source.ReadToEnd(); return true;
                    case "Close" or "Dispose" when args.Length == 0: source.Dispose(); return true;
                }
            }
            if (target is not TextBuffer text || method.DeclaringType.FullName is not ("System.IO.StringWriter" or "System.IO.TextWriter" or "System.IO.StreamWriter"))
            {
                return false;
            }

            var sink = text.Writer;
            switch (method.Name)
            {
                case "get_BaseStream": result = text.BaseStream; return true;
                case "get_Encoding": result = sink.Encoding; return true;
                case "get_FormatProvider": result = text.Provider ?? vm.Profile.CurrentCulture; return true;
                case "get_NewLine": result = sink.NewLine; return true;
                case "set_NewLine": sink.NewLine = (string?)args[0]!; return true;
                case "ToString": result = sink.ToString(); return true;
                case "Flush": sink.Flush(); return true;
                case "Close": case "Dispose": sink.Dispose(); return true;
                case "Write": case "WriteLine": return WriteText(vm, method, text, args);
            }
            return false;
        }

        private static object? TransferStreamSpan(ManagedVm vm, Stream stream, BclSpan bytes, bool writing)
        {
            CheckLength(bytes.Length);
            if (bytes.Storage is byte[] array)
            {
#if NETSTANDARD2_0
                if (!writing) return stream.Read(array, bytes.Start, bytes.Length);
                stream.Write(array, bytes.Start, bytes.Length);
#else
                var slice = array.AsSpan(bytes.Start, bytes.Length);
                if (!writing) return stream.Read(slice);
                stream.Write(slice);
#endif
                return null;
            }

            var buffer = new byte[bytes.Length];
            if (writing)
            {
                for (int i = 0; i < buffer.Length; i++) buffer[i] = (byte)bytes.Address(vm, i).Value!;
#if NETSTANDARD2_0
                stream.Write(buffer, 0, buffer.Length);
#else
                stream.Write(buffer);
#endif
                return null;
            }

#if NETSTANDARD2_0
            int count = stream.Read(buffer, 0, buffer.Length);
#else
            int count = stream.Read(buffer);
#endif
            for (int i = 0; i < count; i++) bytes.Address(vm, i).Value = buffer[i];
            return count;
        }

        private static bool TryGuestIoDispose(ManagedVm vm, MethodReference method, GuestObject target)
        {
            string? baseName = method.FullName switch
            {
                "System.Void System.IO.Stream::Close()" or "System.Void System.IO.Stream::Dispose()" or
                    "System.Void System.IO.Stream::Dispose(System.Boolean)" => "Stream",
                "System.Void System.IO.TextReader::Close()" or "System.Void System.IO.TextReader::Dispose()" or
                    "System.Void System.IO.TextReader::Dispose(System.Boolean)" => "TextReader",
                _ => null
            };
            if (!method.HasThis || baseName == null && method.FullName != "System.Void System.IDisposable::Dispose()" ||
                !ValidScalarSignature(method))
            {
                return false;
            }

            var module = method.Module;
            var system = module.TypeSystem;
            TypeReference IoType(string name) => new("System.IO", name, module, system.CoreLibrary);
            var type = IoType(baseName ?? "Stream");
            if (!vm.IsGuestAssignable(target.Type, type))
            {
                type = IoType("TextReader");
                if (baseName != null || !vm.IsGuestAssignable(target.Type, type))
                {
                    return false;
                }
            }

            if (!method.HasParameters)
            {
                var dispose = new MethodReference("Dispose", system.Void, type) { HasThis = true };
                dispose.Parameters.Add(new(system.Boolean));
                if (vm.ResolveFunctionOverride(dispose, type, target) != null)
                {
                    vm.Call(dispose, GenericContext.Empty, target, [true], virtualCall: true);
                }
            }
            return true;
        }

        private static bool WriteText(ManagedVm vm, MethodReference method, TextBuffer text, object?[] args)
        {
            var sink = text.Writer;
            string? content;
            if (args.Length == 0)
            {
                content = "";
            }
            else if (method.Parameters[0].ParameterType.FullName == "System.Char[]")
            {
                var chars = (char[]?)args[0];
                content = args.Length == 1 ? (chars is null ? null : new string(chars)) : new string(chars!, (int)args[1]!, (int)args[2]!);
            }
            else if (args.Length == 1)
            {
                content = new ModFormatter(vm, method.Module, text.Provider).Format(null, args[0], null);
            }
            else if (FormatComposite(vm, method, args, 0, text.Provider, out var composite))
            {
                content = (string?)composite;
            }
            else
            {
                return false;
            }

            bool newline = method.Name == "WriteLine";
            int buffered = sink is StringWriter buffer ? buffer.GetStringBuilder().Length : 0;
            if ((long)buffered + (content?.Length ?? 0) + (newline ? sink.NewLine.Length : 0) > MaxCollectionLength)
            {
                throw new VmLimitException("Text buffer exceeds the mod size limit.");
            }

            if (newline)
            {
                sink.WriteLine(content);
            }
            else
            {
                sink.Write(content);
            }

            return true;
        }

        private static void CheckWrite(MemoryStream stream, int count)
        {
            if (stream.CanWrite && stream.Position + count > MaxCollectionLength)
            {
                throw new VmLimitException("Memory stream exceeds the mod size limit.");
            }
        }

    }
}
