using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal partial class ManagedVm
    {
        // CoreCLR and NativeAOT place the first UTF-16 code unit after a method-table
        // pointer and the string length. Guest addresses expose only the character data.
        internal static int StringDataOffset => IntPtr.Size + sizeof(int);

        private readonly ConditionalWeakTable<string, StringConstruction> stringConstructions = new();

        // A few serializers fill a freshly allocated string through a fixed pointer.
        // Keep those writes in a guest buffer until the value is read or escapes.
        // Once published, even an outstanding guest pointer becomes read-only.
        private sealed class StringConstruction(string seed)
        {
            public char[]? Buffer;
            public string? Published;
            public string Seed => seed;
        }

        internal string TrackConstructedString(string text)
        {
            if (text.Length != 0)
            {
                stringConstructions.Add(text, new(text));
            }
            return text;
        }

        internal object? PublishedString(object? value) =>
            value is string text && stringConstructions.TryGetValue(text, out var construction)
                ? construction.Published ?? text : value;

        internal object? PublishString(object? value)
        {
            if (value is not string text || !stringConstructions.TryGetValue(text, out var construction))
            {
                return value;
            }
            if (construction.Published == null)
            {
                if (construction.Buffer is { } characters)
                {
                    ChargeBlock(checked(characters.Length * sizeof(char)));
                    var snapshot = new string(characters);
                    stringConstructions.Add(snapshot, construction);
                    construction.Published = snapshot;
                    construction.Buffer = null;
                }
                else
                {
                    construction.Published = text;
                }
            }
            return construction.Published;
        }

        internal VmPointer StringData(string text, bool readOnly = false)
        {
            if (!stringConstructions.TryGetValue(text, out var construction))
            {
                return ImmutableStringData(text);
            }
            return new(construction, 0, checked((text.Length + 1) * sizeof(char)), (offset, bytes, write) =>
            {
                if (write)
                {
                    if (readOnly)
                    {
                        throw new VmFaultException("Cannot write through a read-only span.");
                    }
                    if (construction.Published != null || bytes.Length > construction.Seed.Length * sizeof(char) - offset)
                    {
                        throw new VmFaultException("Cannot write to a published guest string or its terminator.");
                    }
                    if (construction.Buffer == null)
                    {
                        ChargeBlock(checked(construction.Seed.Length * sizeof(char)));
                        construction.Buffer = construction.Seed.ToCharArray();
                    }
                }
                string immutable = construction.Published ?? construction.Seed;
                for (int i = 0; i < bytes.Length; i++)
                {
                    int index = (offset + i) / 2;
                    int shift = 8 * ((offset + i) & 1);
                    int ch = index == immutable.Length ? 0 : construction.Buffer is { } characters ? characters[index] : immutable[index];
                    if (write)
                    {
                        construction.Buffer![index] = (char)((ch & ~(255 << shift)) | (bytes[i] << shift));
                    }
                    else
                    {
                        bytes[i] = (byte)(ch >> shift);
                    }
                }
            });
        }

        private static VmPointer ImmutableStringData(string text) =>
            new(text, 0, checked((text.Length + 1) * 2), (offset, bytes, write) =>
            {
                if (write)
                {
                    throw new VmFaultException("A pinned guest string is read-only.");
                }

                for (int i = 0; i < bytes.Length; i++)
                {
                    int index = (offset + i) / 2;
                    int ch = index < text.Length ? text[index] : 0;
                    bytes[i] = (byte)(ch >> (8 * ((offset + i) & 1)));
                }
            });

        internal bool TryMemoryString(MethodReference method, object?[] args, out object? result)
        {
            result = null;
            if (method.Name != ".ctor" || args.Length is not (1 or 3 or 4) ||
                method.Parameters[0].ParameterType is not PointerType pointer ||
                pointer.ElementType.MetadataType is not (MetadataType.Char or MetadataType.SByte))
            {
                return false;
            }

            bool chars = pointer.ElementType.MetadataType == MetadataType.Char;
            if (args.Length == 4 && (chars || args[3] is not (null or Encoding)))
            {
                return false;
            }

            int start = args.Length >= 3 ? (int)args[1]! : 0;
            int length = args.Length >= 3 ? (int)args[2]! : 0;
            PortableHostGuards.ThrowIfNegative(start);
            PortableHostGuards.ThrowIfNegative(length);
            if (args.Length >= 3 && length == 0 || args.Length == 1 && args[0] is nint n && n == 0)
            {
                result = string.Empty;
                return true;
            }
            if (args[0] is null || args[0] is nint zero && zero == 0)
            {
                throw new ArgumentNullException("value");
            }

            var source = AsPointer(args[0]).Add((long)start * (chars ? 2 : 1));
            if (args.Length == 1)
            {
                length = TerminatedLength(source, chars);
            }

            if (chars)
            {
                result = TrackConstructedString(ReadUtf16Memory(source, length));
            }
            else
            {
                ChargeBlock(length);
                var buffer = new byte[length];
                source.Access(buffer, false);
                var encoding = args.Length == 4 ? (Encoding?)args[3] : null;
                if (encoding == null && PortableHostPlatform.IsWindows())
                {
                    encoding = CodePagesEncodingProvider.Instance.GetEncoding(0);
                }

                result = (encoding ?? Encoding.UTF8).GetString(buffer);
            }
            return true;
        }

        internal string ReadUtf16Memory(VmPointer source, int length)
        {
            int byteCount = checked(length * sizeof(char));
            ChargeBlock(byteCount);
            var buffer = new byte[byteCount];
            source.Access(buffer, write: false);
            return PortableHostUtilities.CreateString(length, buffer, static (text, data) =>
            {
                for (int i = 0; i < text.Length; i++)
                {
                    text[i] = (char)BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(sizeof(char) * i));
                }
            });
        }

        private int TerminatedLength(VmPointer source, bool chars)
        {
            int width = chars ? 2 : 1;
            for (int offset = 0; offset <= MaxBlockBytes;)
            {
                long remaining = source.Length - (source.Offset + offset);
                int size = (int)Math.Min(256, Math.Max(0, remaining));
                size -= size % width;
                if (size == 0)
                {
                    throw new VmFaultException("Unterminated string in guest memory.");
                }

                Tick();
                var bytes = new byte[size];
                source.Add(offset).Access(bytes, false);
                for (int i = 0; i < size; i += width)
                {
                    if (bytes[i] == 0 && (!chars || bytes[i + 1] == 0))
                    {
                        return (offset + i) / width;
                    }
                }

                offset += size;
            }
            throw new VmLimitException("Guest string exceeds the byte budget.");
        }
    }
}
