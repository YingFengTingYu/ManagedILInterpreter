using System.Runtime.CompilerServices;
using System.Text;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private sealed class GuestEncodingSettings(int codePage, object encoder, object decoder)
        {
            internal int CodePage { get; } = codePage;
            internal bool ReadOnly { get; set; } = true;
            internal object Encoder { get; set; } = encoder;
            internal object Decoder { get; set; } = decoder;
        }

        private static readonly ConditionalWeakTable<GuestObject, GuestEncodingSettings> GuestEncodings = new();

        internal static void CopyEncodingState(GuestObject source, GuestObject clone)
        {
            if (GuestEncodings.TryGetValue(source, out var settings))
                GuestEncodings.Add(clone, new(settings.CodePage, settings.Encoder, settings.Decoder) { ReadOnly = settings.ReadOnly });
        }

        private static bool TryGuestEncoding(ManagedVm vm, MethodReference method, object? target, object?[] args,
            bool construct, out object? result)
        {
            result = null;
            const string encodingName = "System.Text.Encoding";
            if (construct || method.DeclaringType.FullName is not (encodingName or "System.Text.EncoderFallback" or
                "System.Text.DecoderFallback" or "System.ICloneable") || !ValidScalarSignature(method)) return false;

            if (!method.HasThis)
            {
                switch (method.FullName)
                {
                    case "System.Text.EncoderFallback System.Text.EncoderFallback::get_ReplacementFallback()":
                        result = EncoderFallback.ReplacementFallback; return true;
                    case "System.Text.EncoderFallback System.Text.EncoderFallback::get_ExceptionFallback()":
                        result = EncoderFallback.ExceptionFallback; return true;
                    case "System.Text.DecoderFallback System.Text.DecoderFallback::get_ReplacementFallback()":
                        result = DecoderFallback.ReplacementFallback; return true;
                    case "System.Text.DecoderFallback System.Text.DecoderFallback::get_ExceptionFallback()":
                        result = DecoderFallback.ExceptionFallback; return true;
                    default: return false;
                }
            }

            if (target is GuestObject fallback && method.FullName is "System.Void System.Text.EncoderFallback::.ctor()" or
                "System.Void System.Text.DecoderFallback::.ctor()")
            {
                return vm.IsGuestAssignable(fallback.Type, method.DeclaringType);
            }
            bool cloneInterface = method.FullName == "System.Object System.ICloneable::Clone()";
            if (!cloneInterface && !CapabilityType(method.DeclaringType, encodingName, encodingName)) return false;
            if (target is Encoding encoding) return TryEncodingState(method, encoding, args, out result);
            if (target is not GuestObject guest) return false;

            if (cloneInterface && GuestEncodings.TryGetValue(guest, out _))
            {
                var type = new TypeReference("System.Text", "Encoding", method.Module, method.Module.TypeSystem.CoreLibrary);
                var slot = new MethodReference("Clone", method.ReturnType, type) { HasThis = true };
                result = vm.Call(slot, GenericContext.Empty, guest, [], virtualCall: true);
                return true;
            }
            if (!vm.IsGuestAssignable(guest.Type, method.DeclaringType)) return false;

            if (method.FullName is "System.Void System.Text.Encoding::.ctor()" or
                "System.Void System.Text.Encoding::.ctor(System.Int32)" or
                "System.Void System.Text.Encoding::.ctor(System.Int32,System.Text.EncoderFallback,System.Text.DecoderFallback)")
            {
                int codePage = args.Length == 0 ? 0 : (int)args[0]!;
                ArgumentOutOfRangeException.ThrowIfNegative(codePage);
                object? encoder = args.Length == 3 ? GetEncodingFallback(vm, method, args, 1) : null;
                object? decoder = args.Length == 3 ? GetEncodingFallback(vm, method, args, 2) : null;
                GuestEncodings.AddOrUpdate(guest, new GuestEncodingSettings(codePage, encoder ?? EncoderFallback.ReplacementFallback,
                    decoder ?? DecoderFallback.ReplacementFallback));
                return true;
            }
            if (!GuestEncodings.TryGetValue(guest, out var settings)) return false;
            switch (method.FullName)
            {
                case "System.Int32 System.Text.Encoding::get_CodePage()": result = settings.CodePage; return true;
                case "System.Boolean System.Text.Encoding::get_IsReadOnly()": result = settings.ReadOnly; return true;
                case "System.Byte[] System.Text.Encoding::GetPreamble()": result = vm.EmptyArray(method.Module.TypeSystem.Byte, GenericContext.Empty); return true;
                case "System.Text.EncoderFallback System.Text.Encoding::get_EncoderFallback()": result = settings.Encoder; return true;
                case "System.Text.DecoderFallback System.Text.Encoding::get_DecoderFallback()": result = settings.Decoder; return true;
                case "System.Void System.Text.Encoding::set_EncoderFallback(System.Text.EncoderFallback)":
                    if (settings.ReadOnly) throw new InvalidOperationException("Instance is read-only.");
                    settings.Encoder = GetEncodingFallback(vm, method, args, 0) ?? throw new ArgumentNullException("value");
                    return true;
                case "System.Void System.Text.Encoding::set_DecoderFallback(System.Text.DecoderFallback)":
                    if (settings.ReadOnly) throw new InvalidOperationException("Instance is read-only.");
                    settings.Decoder = GetEncodingFallback(vm, method, args, 0) ?? throw new ArgumentNullException("value");
                    return true;
                case "System.Object System.Text.Encoding::Clone()":
                    var clone = (GuestObject)vm.ShallowClone(guest);
                    GuestEncodings.GetValue(clone, static _ => throw new VmFaultException("An encoding clone lost its base state.")).ReadOnly = false;
                    result = clone;
                    return true;
            }
            return TryEncodingConversions(vm, method, guest, args, out result);
        }

        private static object? GetEncodingFallback(ManagedVm vm, MethodReference method, object?[] args, int index)
        {
            var fallback = args[index];
            if (fallback != null && !vm.IsInstance(fallback, method.Parameters[index].ParameterType, GenericContext.Empty))
                throw new InvalidCastException(method.Parameters[index].ParameterType.FullName);
            return fallback;
        }

        private static bool TryEncodingState(MethodReference method, Encoding target, object?[] args, out object? result)
        {
            result = null;
            switch (method.FullName)
            {
                case "System.Boolean System.Text.Encoding::get_IsReadOnly()": result = target.IsReadOnly; return true;
                case "System.Text.EncoderFallback System.Text.Encoding::get_EncoderFallback()": result = target.EncoderFallback; return true;
                case "System.Text.DecoderFallback System.Text.Encoding::get_DecoderFallback()": result = target.DecoderFallback; return true;
                case "System.Void System.Text.Encoding::set_EncoderFallback(System.Text.EncoderFallback)": target.EncoderFallback = (EncoderFallback)args[0]!; return true;
                case "System.Void System.Text.Encoding::set_DecoderFallback(System.Text.DecoderFallback)": target.DecoderFallback = (DecoderFallback)args[0]!; return true;
                case "System.Object System.Text.Encoding::Clone()" or "System.Object System.ICloneable::Clone()": result = target.Clone(); return true;
                default: return false;
            }
        }

        private static bool TryEncodingConversions(ManagedVm vm, MethodReference method, GuestObject target,
            object?[] args, out object? result)
        {
            result = null;
            var types = method.Module.TypeSystem;
            var chars = new ArrayType(types.Char);
            var bytes = new ArrayType(types.Byte);
            switch (method.FullName)
            {
                case "System.Int32 System.Text.Encoding::GetByteCount(System.Char[])":
                    result = Count("GetByteCount", chars, Input<char[]>("chars")); return true;
                case "System.Int32 System.Text.Encoding::GetByteCount(System.String)":
                    result = Count("GetByteCount", chars, ToChars(Input<string>("s"))); return true;
                case "System.Int32 System.Text.Encoding::GetCharCount(System.Byte[])":
                    result = Count("GetCharCount", bytes, Input<byte[]>("bytes")); return true;
                case "System.Int32 System.Text.Encoding::GetBytes(System.String,System.Int32,System.Int32,System.Byte[],System.Int32)":
                    result = EncodeArray("GetBytes", chars, bytes, ToChars(Input<string>("s")), args[1], args[2], args[3], args[4]); return true;
                case "System.Byte[] System.Text.Encoding::GetBytes(System.String)":
                    string text = Input<string>("s");
                    int size = (int)Invoke("GetByteCount", types.Int32, [types.String], [text])!;
                    var encoded = vm.NewArray(types.Byte, GenericContext.Empty, size);
                    Invoke("GetBytes", types.Int32, [types.String, types.Int32, types.Int32, bytes, types.Int32], [text, 0, text.Length, encoded, 0]);
                    result = encoded; return true;
                case "System.Byte[] System.Text.Encoding::GetBytes(System.Char[])":
                    var inputChars = Input<char[]>("chars");
                    result = Invoke("GetBytes", bytes, [chars, types.Int32, types.Int32], [inputChars, 0, inputChars.Length]); return true;
                case "System.Char[] System.Text.Encoding::GetChars(System.Byte[])":
                    var inputBytes = Input<byte[]>("bytes");
                    result = Invoke("GetChars", chars, [bytes, types.Int32, types.Int32], [inputBytes, 0, inputBytes.Length]); return true;
                case "System.Byte[] System.Text.Encoding::GetBytes(System.Char[],System.Int32,System.Int32)":
                    result = Resize("GetBytes", "GetByteCount", chars, bytes); return true;
                case "System.Char[] System.Text.Encoding::GetChars(System.Byte[],System.Int32,System.Int32)":
                    result = Resize("GetChars", "GetCharCount", bytes, chars); return true;
                case "System.String System.Text.Encoding::GetString(System.Byte[])":
                    var inputString = Input<byte[]>("bytes");
                    result = Invoke("GetString", types.String, [bytes, types.Int32, types.Int32], [inputString, 0, inputString.Length]); return true;
                case "System.String System.Text.Encoding::GetString(System.Byte[],System.Int32,System.Int32)":
                    var decoded = (char[])Invoke("GetChars", chars, [bytes, types.Int32, types.Int32], args)!;
                    CheckLength(decoded.Length);
                    vm.ChargeBlock(decoded.Length);
                    result = new string(decoded); return true;
                default: return false;
            }

            T Input<T>(string name) where T : class => (T?)args[0] ?? throw new ArgumentNullException(name);

            char[] ToChars(string input)
            {
                CheckLength(input.Length);
                vm.ChargeBlock(input.Length);
                return (char[])vm.TrackScalarArray(chars, input.ToCharArray());
            }

            object? Count(string name, ArrayType input, Array data) => Invoke(name, types.Int32,
                [input, types.Int32, types.Int32], [data, 0, data.Length]);

            object? EncodeArray(string name, ArrayType input, ArrayType output,
                object? src, object? offset, object? count, object? dst, object? destinationOffset) => Invoke(name, types.Int32,
                [input, types.Int32, types.Int32, output, types.Int32], [src, offset, count, dst, destinationOffset]);

            Array Resize(string convert, string count, ArrayType input, ArrayType output)
            {
                int length = (int)Invoke(count, types.Int32, [input, types.Int32, types.Int32], args)!;
                var destination = vm.NewArray(output.ElementType, GenericContext.Empty, length);
                EncodeArray(convert, input, output, args[0], args[1], args[2], destination, 0);
                return destination;
            }

            object? Invoke(string name, TypeReference returns, TypeReference[] parameters, object?[] values)
            {
                var slot = new MethodReference(name, returns, method.DeclaringType) { HasThis = true };
                foreach (var parameter in parameters) slot.Parameters.Add(new(parameter));
                return vm.Call(slot, GenericContext.Empty, target, values, virtualCall: true);
            }
        }
    }
}
