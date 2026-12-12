using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        // The namespace identifier used by CoreCLR's CorGuidFromNameW.
        private static readonly byte[] TypeGuidNamespace = PortableHostTextIO.GuidBytes(new Guid("69f9cbc9-da05-11d1-9408-0000f8083460"), bigEndian: true);

        private static bool TryTypeGuid(ManagedVm vm, TypeReference type, TypeDefinition? definition, out Guid guid)
        {
            guid = Guid.Empty;
            if (type is ArrayType or PointerType or ByReferenceType or FunctionPointerType or GenericParameter)
            {
                return true;
            }

            if (definition == null)
            {
                return false;
            }
            if (definition.FullName == "System.__ComObject" && IsFrameworkMetadata(definition))
            {
                return true;
            }

            guid = ReadMetadataGuid(vm, definition);
            if (guid != Guid.Empty)
            {
                return true;
            }

            using var input = new MemoryStream();
            input.Write(TypeGuidNamespace);
            input.Write(Encoding.Unicode.GetBytes(NestedGuidName(vm, definition, 0)));
            if (definition.IsInterface)
            {
                WriteGuidInterface(vm, input, definition);
            }
            else
            {
                WriteGuidAssembly(vm, input, definition.Module.Assembly);
            }

            if ((input.Length & 1) != 0) input.WriteByte(0);
            Span<byte> digest = stackalloc byte[16];
            PortableHostHash.Md5(input.GetBuffer().AsSpan(0, (int)input.Length), digest);
            digest[6] = (byte)((digest[6] & 0x0F) | 0x30);
            digest[8] = (byte)((digest[8] & 0x3F) | 0x80);
            guid = PortableHostTextIO.NewGuid(digest, bigEndian: true);
            return true;
        }

        private static string NestedGuidName(ManagedVm vm, TypeDefinition type, int depth)
        {
            if (depth >= 64) throw new VmLimitException("Nested type name exceeds the mod depth limit.");
            var name = type.DeclaringType == null ? type.Name : NestedGuidName(vm, type.DeclaringType, depth + 1) + "+" + type.Name;
            if (type.Namespace.Length != 0) name = type.Namespace + "." + name;
            CheckLength(name.Length);
            vm.Tick();
            return name;
        }

        private static void WriteGuidAssembly(ManagedVm vm, Stream output, AssemblyDefinition assembly)
        {
            var name = assembly.Name;
            var version = name.Version;
            ushort major = (ushort)version.Major;
            ushort minor = (ushort)version.Minor;
            ushort build = (ushort)version.Build;
            ushort revision = (ushort)version.Revision;
            if (TypeGuidAttribute(vm, assembly, "System.Runtime.InteropServices.ComCompatibleVersionAttribute") is { Length: >= 18 } bytes)
            {
                if (bytes[0] != 1 || bytes[1] != 0) throw new ArgumentException("Invalid COM version attribute metadata.");
                major = ComVersionPart(bytes.AsSpan(2));
                minor = ComVersionPart(bytes.AsSpan(6));
                build = ComVersionPart(bytes.AsSpan(10));
                revision = ComVersionPart(bytes.AsSpan(14));
            }

            output.Write(Encoding.Unicode.GetBytes(name.Name.ToLowerInvariant().Replace('.', '_').Replace(' ', '_')));
            output.Write("TypeLib"u8);
            // The historical format has two slots for the major and appends a nonzero minor.
            using var writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);
            writer.Write(major);
            writer.Write(major);
            writer.Write(build);
            writer.Write(revision);
            if (minor != 0) writer.Write(minor);
            writer.Write(name.PublicKey);
        }

        private static ushort ComVersionPart(ReadOnlySpan<byte> bytes)
        {
            uint value = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
            return value <= ushort.MaxValue ? (ushort)value : (ushort)0;
        }

        private static void WriteGuidInterface(ManagedVm vm, MemoryStream output, TypeDefinition definition)
        {
            foreach (var method in definition.Methods)
            {
                vm.Tick();
                if (!method.IsPublic || method.HasGenericParameters || !ComGuidMemberVisible(vm, method)) continue;
                var signature = new StringBuilder();
                WriteGuidMethodSignature(vm, signature, method, 0);
                output.Write(Encoding.UTF8.GetBytes(signature.ToString()));
                foreach (var parameter in method.Parameters)
                {
                    vm.Tick();
                    if ((FrameworkMetadataToken(parameter) & 0x00FF_FFFF) != 0) output.WriteByte((byte)parameter.Attributes);
                }
                CheckLength((int)output.Length);
            }

            foreach (var field in definition.Fields)
            {
                vm.Tick();
                if (!field.IsPublic || !ComGuidMemberVisible(vm, field)) continue;
                var signature = new StringBuilder();
                WriteGuidSignatureType(vm, signature, field.FieldType, 0);
                var text = Encoding.UTF8.GetBytes(signature.ToString());
                // The field printer omits the NUL that the caller normally removes.
                output.Write(text.AsSpan(0, text.Length - 1));
                CheckLength((int)output.Length);
            }
        }

        private static bool ComGuidMemberVisible(ManagedVm vm, ICustomAttributeProvider member) =>
            TypeGuidAttribute(vm, member, "System.Runtime.InteropServices.ComVisibleAttribute") is not { } bytes ||
            bytes.Length >= 3 && bytes[0] == 1 && bytes[1] == 0 && bytes[2] != 0;

        private static void WriteGuidMethodSignature(ManagedVm vm, StringBuilder output, IMethodSignature method, int depth)
        {
            if (method.HasThis) output.Append("instance ");
            output.Append(method.CallingConvention switch
            {
                MethodCallingConvention.C => "unmanaged cdecl ",
                MethodCallingConvention.StdCall => "unmanaged stdcall ",
                MethodCallingConvention.ThisCall => "unmanaged thiscall ",
                MethodCallingConvention.FastCall => "unmanaged fastcall ",
                MethodCallingConvention.VarArg => "vararg ",
                _ => ""
            });
            WriteGuidSignatureType(vm, output, method.ReturnType, depth + 1);
            output.Append('(');
            for (int i = 0; i < method.Parameters.Count; i++)
            {
                if (i > 0) output.Append(',');
                WriteGuidSignatureType(vm, output, method.Parameters[i].ParameterType, depth + 1);
            }
            output.Append(')');
        }

        private static void WriteGuidSignatureType(ManagedVm vm, StringBuilder output, TypeReference type, int depth)
        {
            if (depth >= 64) throw new VmLimitException("Type signature exceeds the mod depth limit.");
            vm.Tick();
            switch (type)
            {
                case GenericParameter parameter:
                    output.Append(parameter.Type == GenericParameterType.Method ? "!!" : "!");
                    output.Append(parameter.Position.ToString(CultureInfo.InvariantCulture));
                    break;
                case GenericInstanceType generic:
                    WriteGuidSignatureType(vm, output, generic.ElementType, depth + 1);
                    output.Append('<');
                    for (int i = 0; i < generic.GenericArguments.Count; i++)
                    {
                        if (i > 0) output.Append(',');
                        WriteGuidSignatureType(vm, output, generic.GenericArguments[i], depth + 1);
                    }
                    output.Append('>');
                    break;
                case ArrayType array:
                    WriteGuidSignatureType(vm, output, array.ElementType, depth + 1);
                    output.Append('[');
                    for (int i = 0; i < array.Rank; i++)
                    {
                        if (i > 0) output.Append(',');
                        var dimension = array.Dimensions[i];
                        if (dimension.LowerBound is int lower && lower != 0 && dimension.UpperBound is int upper)
                        {
                            // The legacy formatter reads the compressed signed lower bound as unsigned.
                            int width = lower is >= -64 and <= 63 ? 6 : lower is >= -8192 and <= 8191 ? 13 : 28;
                            int encoded = ((lower & ((1 << width) - 1)) << 1) | (lower < 0 ? 1 : 0);
                            output.Append(encoded.ToString(CultureInfo.InvariantCulture));
                            output.Append("...");
                            output.Append((encoded + upper - lower + 2).ToString(CultureInfo.InvariantCulture));
                        }
                    }
                    output.Append(']');
                    break;
                case RequiredModifierType required:
                    output.Append("required_modifier ");
                    WriteGuidSignatureName(output, required.ModifierType);
                    output.Append(' ');
                    WriteGuidSignatureType(vm, output, required.ElementType, depth + 1);
                    break;
                case OptionalModifierType optional:
                    output.Append("optional_modifier ");
                    WriteGuidSignatureName(output, optional.ModifierType);
                    output.Append(' ');
                    WriteGuidSignatureType(vm, output, optional.ElementType, depth + 1);
                    break;
                case FunctionPointerType function:
                    output.Append("fnptr ");
                    WriteGuidMethodSignature(vm, output, function, depth + 1);
                    break;
                case PointerType or ByReferenceType or PinnedType:
                    WriteGuidSignatureType(vm, output, ((TypeSpecification)type).ElementType, depth + 1);
                    output.Append(type is PointerType ? "*" : type is ByReferenceType ? "&" : " pinned");
                    break;
                default:
                    var primitive = type.MetadataType switch
                    {
                        MetadataType.Void => "void", MetadataType.Boolean => "bool", MetadataType.Char => "wchar",
                        MetadataType.SByte => "int8", MetadataType.Byte => "unsigned int8",
                        MetadataType.Int16 => "int16", MetadataType.UInt16 => "unsigned int16",
                        MetadataType.Int32 => "int32", MetadataType.UInt32 => "unsigned int32",
                        MetadataType.Int64 => "int64", MetadataType.UInt64 => "unsigned int64",
                        MetadataType.Single => "float32", MetadataType.Double => "float64",
                        MetadataType.IntPtr => "int", MetadataType.UIntPtr => "unsigned int", MetadataType.TypedByReference => "refany",
                        _ => null
                    };
                    if (primitive != null)
                    {
                        output.Append(primitive);
                    }
                    else
                    {
                        output.Append(type.IsValueType ? "value class " : "class ");
                        WriteGuidSignatureName(output, type);
                    }
                    break;
            }
            CheckLength(output.Length);
        }

        private static void WriteGuidSignatureName(StringBuilder output, TypeReference type)
        {
            if (type.Namespace.Length != 0) output.Append(type.Namespace).Append('.');
            output.Append(type.Name);
        }

        private static Guid ReadMetadataGuid(ManagedVm vm, ICustomAttributeProvider owner)
        {
            if (TypeGuidAttribute(vm, owner, "System.Runtime.InteropServices.GuidAttribute") is not { } bytes) return Guid.Empty;

            // CoreCLR's metadata query expects the fixed argument as a 36-byte D-format string.
            if (bytes.Length != 41 || bytes[0] != 1 || bytes[1] != 0)
            {
                throw new ArgumentException("Invalid GUID attribute metadata.");
            }

            if (!Guid.TryParseExact(Encoding.ASCII.GetString(bytes.AsSpan(3, 36)), "D", out var guid))
            {
                throw new COMException("Invalid GUID attribute text.", unchecked((int)0x80004005));
            }

            return guid;
        }

        private static byte[]? TypeGuidAttribute(ManagedVm vm, ICustomAttributeProvider owner, string name)
        {
            foreach (var attribute in owner.CustomAttributes)
            {
                vm.Tick();
                if (attribute.AttributeType.FullName == name) return attribute.GetBlob();
            }

            return null;
        }
    }
}
