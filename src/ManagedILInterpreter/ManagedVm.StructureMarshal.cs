using System.Buffers.Binary;
using System.Text;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal partial class ManagedVm
    {
        private enum NativeValueKind { Raw, Boolean, Character, Text, StringPointer, Array, Tuple, Nullable, Fields }
        private sealed record NativeValue(TypeReference Type, int Size, NativeValueKind Kind)
        {
            internal bool VariantBool, Wide;
            internal NativeType StringFormat;
            internal int Count;
            internal int ValueOffset;
            internal NativeValue? Element;
            internal (MarshaledFieldInfo Member, NativeValue Value)[] Fields = [];
        }
        private readonly AssemblyTypeCache<string, NativeValue> nativeValues = new();
        private NativeValue NativeValueFor(TypeReference type)
        {
            string key = TypeKey(type);
            var plans = nativeValues.For(type);
            if (!plans.TryGetValue(key, out var plan))
            {
                plans.Add(key, plan = NativeValueFor(type, null, false, MarshaledSize(type, forStructure: true), 0));
            }

            return plan;
        }

        private NativeValue NativeValueFor(TypeReference type, MarshalInfo? descriptor, bool wide, int size, int depth)
        {
            Tick();
            if (depth > 64 || size < 0 || size > MaxBlockBytes)
            {
                throw new VmLimitException("Guest marshalling layout exceeds the size limit.");
            }

            var hint = descriptor?.NativeType ?? NativeType.None;
            if (descriptor is FixedSysStringMarshalInfo text && type.MetadataType == MetadataType.String)
            {
                return new(type, size, NativeValueKind.Text) { Wide = wide, Count = text.Size };
            }

            if (type.MetadataType == MetadataType.String && size == IntPtr.Size &&
                            hint is NativeType.None or NativeType.LPStr or NativeType.LPWStr or NativeType.LPTStr or Utf8StringHint or NativeType.BStr)
            {
                var format = hint is NativeType.None ? (wide ? NativeType.LPWStr : NativeType.LPStr) :
                    hint == NativeType.LPTStr ? (PortableHostPlatform.IsWindows() ? NativeType.LPWStr : Utf8StringHint) : hint;
                return new(type, size, NativeValueKind.StringPointer) { StringFormat = format };
            }
            if (descriptor is FixedArrayMarshalInfo array && type is ArrayType vector && vector.IsVector && array.Size > 0)
            {
                var item = array.ElementType is NativeType.None or NativeType.Max ? null : new MarshalInfo(array.ElementType);
                return new(type, size, NativeValueKind.Array)
                {
                    Count = array.Size,
                    Element = NativeValueFor(vector.ElementType, item, wide, size / array.Size, depth + 1)
                };
            }
            if (type.MetadataType == MetadataType.Boolean && hint is NativeType.None or NativeType.I1 or NativeType.U1 or NativeType.Boolean or NativeType.VariantBool)
            {
                return new(type, size, NativeValueKind.Boolean) { VariantBool = hint == NativeType.VariantBool };
            }

            if (type.MetadataType == MetadataType.Char && hint is NativeType.None or NativeType.I1 or NativeType.U1 or NativeType.I2 or NativeType.U2)
            {
                return new(type, size, NativeValueKind.Character) { Wide = size == 2 };
            }

            if (hint is NativeType.None or NativeType.Struct && ManagedBcl.TupleFields(type) is { } tuple)
            {
                if (tuple.Length == 0)
                {
                    return new(type, size, NativeValueKind.Raw);
                }

                var member = MarshaledLayout(type, forStructure: true).Fields.Single();
                return new(type, size, NativeValueKind.Tuple)
                {
                    Element = NativeValueForTupleField(member.Type, member.Size, depth + 1)
                };
            }

            bool scalar = type.IsPrimitive || type.MetadataType is MetadataType.IntPtr or MetadataType.UIntPtr ||
                IsDecimalStorage(type) || ManagedBcl.IsWideNumericType(type) || FindGuestType(type)?.IsEnum == true;
            if (scalar && size == MemorySize(type) && hint is NativeType.None or NativeType.I1 or NativeType.U1 or NativeType.I2 or
                NativeType.U2 or NativeType.I4 or NativeType.U4 or NativeType.I8 or NativeType.U8 or NativeType.Int or NativeType.UInt or NativeType.R4 or NativeType.R8)
            {
                return new(type, size, NativeValueKind.Raw);
            }

            if (hint is not (NativeType.None or NativeType.Struct) || FindGuestType(type) is not { IsEnum: false } definition)
            {
                throw new VmFaultException($"Unsupported Marshal field representation '{type.FullName}' ({hint}).");
            }

            var layout = MarshaledLayout(type);
            var fields = layout.Fields.Select(member => (Member: member, Value: NativeValueFor(member.Type, member.Field.MarshalInfo,
                member.WideChars, member.Size, depth + 1))).ToArray();
            if (definition.IsValueType && fields.All(f => f.Value.Kind == NativeValueKind.Raw) && size == MemorySize(type))
            {
                return new(type, size, NativeValueKind.Raw);
            }

            if (definition.IsExplicitLayout)
            {
                var ordered = fields.OrderBy(f => f.Member.Offset);
                int end = 0;
                foreach (var (member, _) in ordered)
                {
                    if (member.Offset < end)
                    {
                        throw new ArgumentException("Overlapping fields requiring native conversion are unsupported.");
                    }

                    end = checked(member.Offset + member.Size);
                }
            }
            return new(type, size, NativeValueKind.Fields) { Fields = fields };
        }

        private NativeValue NativeValueForTupleField(TypeReference type, int size, int depth)
        {
            if (NullableElement(type) is { } element)
            {
                var layout = MarshaledTupleFieldLayout(element, depth + 1);
                return new(type, size, NativeValueKind.Nullable)
                {
                    ValueOffset = Align(sizeof(int), layout.Alignment),
                    Element = NativeValueForTupleField(element, layout.Size, depth + 1)
                };
            }

            return IsFrameworkStorage(type, "System.Guid") || IsFrameworkStorage(type, "System.TimeSpan") ||
                ManagedBcl.FrameworkTypeDefinition(type)?.IsEnum == true
                ? new(type, size, NativeValueKind.Raw)
                : NativeValueFor(type, null, false, size, depth);
        }

        internal object? ReadMarshalValue(TypeReference type, Span<byte> bytes, object? value) =>
            TransferMarshalValue(NativeValueFor(type), bytes, value, false);

        private object? TransferMarshalValue(NativeValue plan, Span<byte> bytes, object? value, bool write,
            List<MarshalChild>? children = null, int offset = 0)
        {
            Tick();
            switch (plan.Kind)
            {
                case NativeValueKind.Raw:
                    if (!write)
                    {
                        return Decode(bytes, plan.Type);
                    }

                    Encode(value, plan.Type).CopyTo(bytes); return null;
                case NativeValueKind.Boolean:
                    if (!write)
                    {
                        return bytes.IndexOfAnyExcept((byte)0) >= 0;
                    }

                    if ((bool)value!)
                    {
                        if (plan.VariantBool)
                        {
                            bytes.Fill(255);
                        }
                        else
                        {
                            bytes[0] = 1;
                        }
                    }
                    return null;
                case NativeValueKind.Character:
                    if (plan.Wide)
                    {
                        if (!write)
                        {
                            return (char)BinaryPrimitives.ReadUInt16LittleEndian(bytes);
                        }

                        BinaryPrimitives.WriteUInt16LittleEndian(bytes, (char)value!); return null;
                    }
                    if (!write)
                    {
                        return AnsiMarshalEncoding.GetString(bytes)[0];
                    }

                    var encoded = AnsiMarshalEncoding.GetBytes(new string((char)value!, 1));
                    bytes[0] = encoded.Length == 1 ? encoded[0] : (byte)'?'; return null;
                case NativeValueKind.Text:
                    return TransferInlineText(plan, bytes, (string?)value, write);
                case NativeValueKind.StringPointer:
                    if (!write)
                    {
                        return ReadMarshalString(plan.StringFormat, bytes);
                    }

                    if (value is string s)
                    {
                        WriteMarshalString(plan.StringFormat, s, bytes, children!, offset);
                    }

                    return null;
                case NativeValueKind.Array:
                    var element = plan.Element!;
                    var array = write ? (Array?)value : NewArray(element.Type, GenericContext.Empty, plan.Count);
                    if (array != null && array.Length < plan.Count)
                    {
                        throw new ArgumentException("Inline array is shorter than SizeConst.");
                    }

                    for (int i = 0; i < plan.Count; i++)
                    {
                        var data = bytes.Slice(i * element.Size, element.Size);
                        if (write && array != null)
                        {
                            TransferMarshalValue(element, data, array.GetValue(i), true, children, offset + i * element.Size);
                        }

                        if (!write)
                        {
                            array!.SetValue(TransferMarshalValue(element, data, null, false), i);
                        }
                    }
                    return array;
                case NativeValueKind.Tuple:
                    var item = plan.Element!;
                    var tuple = (ManagedBcl.GuestTuple)(value ?? ManagedBcl.DefaultTuple(this, plan.Type)!);
                    var field = bytes[..item.Size];
                    if (write)
                    {
                        TransferMarshalValue(item, field, tuple.GetItem(0), true, children, offset);
                        return null;
                    }

                    tuple.SetItem(0, TransferMarshalValue(item, field, null, false));
                    return tuple;
                case NativeValueKind.Nullable:
                    var payload = plan.Element!;
                    var payloadBytes = bytes.Slice(plan.ValueOffset, payload.Size);
                    if (write)
                    {
                        if (value != null)
                        {
                            bytes[0] = 1;
                            TransferMarshalValue(payload, payloadBytes, value, true, children, offset + plan.ValueOffset);
                        }
                        return null;
                    }

                    return BinaryPrimitives.ReadInt32LittleEndian(bytes) == 0 ? null :
                        TransferMarshalValue(payload, payloadBytes, null, false);
                default:
                    var target = (GuestObject?)value ?? new GuestObject(plan.Type, plan.Type.IsValueType);
                    foreach (var (member, child) in plan.Fields)
                    {
                        var data = bytes.Slice(member.Offset, member.Size);
                        if (write)
                        {
                            TransferMarshalValue(child, data, ReadField(member.Field, GenericContext.Empty, target), true, children, offset + member.Offset);
                        }
                        else
                        {
                            WriteField(member.Field, GenericContext.Empty, target, TransferMarshalValue(child, data, null, false));
                        }
                    }
                    return target;
            }
        }

        private static Encoding AnsiMarshalEncoding => PortableHostPlatform.IsWindows()
            ? CodePagesEncodingProvider.Instance.GetEncoding(0) ?? Encoding.UTF8 : Encoding.UTF8;
        private static string? TransferInlineText(NativeValue plan, Span<byte> bytes, string? text, bool write)
        {
            if (plan.Wide)
            {
                var chars = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, char>(bytes);
                if (!write)
                {
                    int terminator = chars.IndexOf('\0');
                    return PortableHostUtilities.StringFromSpan(terminator < 0 ? chars : chars[..terminator]);
                }
                text.AsSpan()[..Math.Min(text?.Length ?? 0, plan.Count - 1)].CopyTo(chars); return null;
            }
            if (!write)
            {
                int terminator = bytes.IndexOf((byte)0);
                return AnsiMarshalEncoding.GetString(terminator < 0 ? bytes : bytes[..terminator]);
            }
            if (!string.IsNullOrEmpty(text) && bytes.Length > 1)
            {
                AnsiMarshalEncoding.GetEncoder().Convert(text.AsSpan(), bytes[..^1], true, out _, out _, out _);
            }

            return null;
        }
    }
}
