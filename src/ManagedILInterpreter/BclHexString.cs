using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private static bool TryHexString(ManagedVm vm, MethodReference method, object?[] args, out object? result)
        {
            result = null;
            if (method.HasThis || !ValidScalarSignature(method)) return false;
            if (method.Name == "FromHexString")
            {
                if (method.Parameters is [var inputParameter] && method.ReturnType is ArrayType bytesType &&
                    IsVectorParameter(bytesType, "System.Byte"))
                {
                    ReadOnlySpan<char> text;
                    if (CapabilityType(inputParameter.ParameterType, "System.String"))
                        text = (string?)args[0] ?? throw new ArgumentNullException("s");
                    else if (args[0] is BclSpan { ReadOnly: true, Element.MetadataType: MetadataType.Char } charsSpan &&
                        Matches(inputParameter.ParameterType, charsSpan.Type))
                        text = SpanInput<char>(vm, charsSpan);
                    else
                        return false;

                    CheckLength(text.Length / 2);
                    vm.ChargeBlock(text.Length);
                    result = text.IsEmpty ? vm.EmptyArray(bytesType.ElementType, GenericContext.Empty) :
                        vm.TrackScalarArray(bytesType, PortableHostHex.FromHexString(text));
                    return true;
                }
                if (args is not [BclSpan { ReadOnly: true, Element.MetadataType: MetadataType.Char } source,
                    BclSpan { ReadOnly: false, Element.MetadataType: MetadataType.Byte } destination,
                    var consumed, var written] || method.Parameters is not [var from, var to,
                    { ParameterType: ByReferenceType consumedType }, { ParameterType: ByReferenceType writtenType }] ||
                    !Matches(source.Type, from.ParameterType) || !Matches(destination.Type, to.ParameterType) ||
                    !CapabilityType(consumedType.ElementType, "System.Int32") || !CapabilityType(writtenType.ElementType, "System.Int32") ||
                    !CapabilityType(method.ReturnType, "System.Buffers.OperationStatus", "System.Memory"))
                    return false;

                var chars = SpanInput<char>(vm, source);
                CheckLength(destination.Length);
                var decoded = new byte[destination.Length];
                var status = PortableHostHex.FromHexString(chars, decoded, out int charsConsumed, out int bytesWritten);
                for (int i = 0; i < bytesWritten; i++)
                {
                    vm.Tick();
                    destination.Address(vm, i).Value = decoded[i];
                }
                ((VmReference?)consumed ?? throw new NullReferenceException()).Value = charsConsumed;
                ((VmReference?)written ?? throw new NullReferenceException()).Value = bytesWritten;
                result = (int)status;
                return true;
            }
            if (method.ReturnType.MetadataType != MetadataType.String) return false;

            ReadOnlySpan<byte> input;
            if (method.Parameters.Count is 1 or 3 && method.Parameters[0].ParameterType is ArrayType
                { IsVector: true, ElementType.MetadataType: MetadataType.Byte })
            {
                if (method.Parameters.Count == 3 && (method.Parameters[1].ParameterType.MetadataType != MetadataType.Int32 ||
                    method.Parameters[2].ParameterType.MetadataType != MetadataType.Int32)) return false;
                var bytes = (byte[]?)args[0] ?? throw new ArgumentNullException("inArray");
                int offset = args.Length == 3 ? (int)args[1]! : 0;
                int length = args.Length == 3 ? (int)args[2]! : bytes.Length;
                PortableHostGuards.ThrowIfNegative(offset);
                PortableHostGuards.ThrowIfNegative(length);
                if (offset > bytes.Length - length) throw new ArgumentOutOfRangeException(nameof(offset));
                CheckHexLength(length);
                vm.ChargeBlock(length);
                input = bytes.AsSpan(offset, length);
            }
            else if (args is [BclSpan { ReadOnly: true, Element.MetadataType: MetadataType.Byte } span] &&
                Matches(span.Type, method.Parameters[0].ParameterType))
            {
                CheckHexLength(span.Length);
                input = SpanInput<byte>(vm, span);
            }
            else
            {
                return false;
            }
            result = method.Name == "ToHexString" ? PortableHostHex.ToHexString(input) : PortableHostHex.ToHexStringLower(input);
            return true;
        }

        private static void CheckHexLength(int bytes)
        {
            if (bytes > MaxCollectionLength / 2) throw new VmLimitException("Hexadecimal text exceeds the mod size limit.");
        }
    }
}
