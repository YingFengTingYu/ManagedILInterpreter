using System.Buffers;
using System.Text;
using System.Text.Unicode;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private static readonly Encoding FrameworkUtf8 = new UTF8Encoding(false, true);
        private const int Utf8StackCharCount = 256;

        internal static bool TryFrameworkUtf8ParseDefault(ManagedVm vm, MethodDefinition method,
            TypeReference owner, object?[] args, out object? result)
        {
            result = null;
            if (method.DeclaringType.FullName != "System.Numerics.INumberBase`1" ||
                owner is not GenericInstanceType { GenericArguments: [var self] } ||
                method.Overrides is not [{ Name: "Parse" or "TryParse", DeclaringType: GenericInstanceType contract } slot] ||
                contract.ElementType.FullName != "System.IUtf8SpanParsable`1" ||
                args.Length != slot.Parameters.Count ||
                args[0] is not BclSpan { ReadOnly: true, Element.MetadataType: MetadataType.Byte } input)
            {
                return false;
            }

            // The catalog contains the .NET 10 default MethodImpl declaration. Its
            // body strictly transcodes UTF-8 and calls the receiver's UTF-16 slot.
            var bytes = SpanInput<byte>(vm, input);
            int count;
            try
            {
                count = FrameworkUtf8.GetCharCount(bytes);
            }
            catch (DecoderFallbackException)
            {
                if (slot.Name == "Parse")
                {
                    throw new FormatException("Input string was not in a correct format.");
                }
                (args[2] as VmReference ?? throw new NullReferenceException()).Value = vm.Default(self, GenericContext.Empty);
                result = false;
                return true;
            }

            var definition = Catalog.Value.Find("System.Private.CoreLib", "System.ISpanParsable`1")!;
            var target = definition.Methods.Single(candidate => candidate.IsStatic && candidate.IsVirtual && candidate.Name == slot.Name);
            var targetOwner = new GenericInstanceType(definition);
            targetOwner.GenericArguments.Add(self);
            var site = new MethodReference(target.Name, target.ReturnType, targetOwner);
            foreach (var parameter in target.Parameters)
            {
                site.Parameters.Add(new ParameterDefinition(parameter.ParameterType));
            }

            var span = (GenericInstanceType)target.Parameters[0].ParameterType;
            var chars = (char[])vm.NewArray(span.GenericArguments[0], GenericContext.Empty, count);
            vm.ChargeBlock(bytes.Length);
            FrameworkUtf8.GetChars(bytes, chars);
            args[0] = new BclSpan(span, chars, 0, chars.Length);
            result = vm.Call(site, GenericContext.Empty, null, args, false, constrained: self);
            return true;
        }

        internal static bool TryFrameworkUtf8FormatDefault(ManagedVm vm, MethodDefinition method, object? receiver,
            bool constrained, object?[] args, out object? result)
        {
            result = null;
            if (method.DeclaringType.FullName != "System.Numerics.INumberBase`1" ||
                method.Overrides is not [{ Name: "TryFormat", DeclaringType.FullName: "System.IUtf8SpanFormattable" }] ||
                args is not [BclSpan { ReadOnly: false, Element.MetadataType: MetadataType.Byte } destination, var written,
                    var format, var provider])
            {
                return false;
            }

            if (constrained && receiver is GuestObject { IsStruct: true }) receiver = vm.Copy(receiver);
            var definition = Catalog.Value.Find("System.Private.CoreLib", "System.ISpanFormattable")!;
            var target = definition.Methods.Single(candidate => candidate.HasThis && candidate.IsVirtual && candidate.Name == "TryFormat");
            var span = (GenericInstanceType)target.Parameters[0].ParameterType;
            var element = span.GenericArguments[0];
            CheckLength(destination.Length);
            int maxChars = FrameworkUtf8.GetMaxCharCount(destination.Length);
            VmMemoryBlock? stack = null;
            GuestArrayPool? pool = null;
            Array? rented = null;
            BclSpan chars;
            if (maxChars <= Utf8StackCharCount)
            {
                int bytes = Utf8StackCharCount * sizeof(char);
                vm.ReserveBlock(bytes);
                stack = new VmMemoryBlock(bytes, "Guest stack memory has left its frame.");
                chars = new BclSpan(span, stack.Pointer, 0, Utf8StackCharCount, sizeof(char));
            }
            else
            {
                pool = SharedArrayPool(vm, element);
                rented = RentArray(vm, pool, maxChars);
                chars = new BclSpan(span, rented, 0, rented.Length);
            }

            int charsWritten = 0;
            var charCount = new VmReference(() => charsWritten, value => charsWritten = (int)value!);
            bool returnRental = false;
            try
            {
                if (vm.Call(target, GenericContext.Empty, receiver, [chars, charCount, format, provider], true) is not true)
                {
                    returnRental = true;
                    (written as VmReference ?? throw new NullReferenceException()).Value = 0;
                    result = false;
                    return true;
                }

                var text = SpanInput<char>(vm, chars.Slice(0, charsWritten));
                vm.ChargeBlock(destination.Length);
                var encoded = new byte[destination.Length];
                var status = Utf8.FromUtf16(text, encoded, out _, out int bytesWritten,
                    replaceInvalidSequences: false, isFinalBlock: true);
                // Even a short or invalid result can contain an encoded prefix. Only
                // the bytes written by the encoder are copied to the caller's destination.
                WriteFormattedNumber(vm, destination, encoded, bytesWritten);
                var count = written as VmReference ?? throw new NullReferenceException();
                count.Value = bytesWritten;
                returnRental = true;
                if (status == OperationStatus.DestinationTooSmall) count.Value = 0;
                else if (status != OperationStatus.Done) throw new InvalidOperationException("The formatted value contains invalid Unicode.");
                result = status == OperationStatus.Done;
                return true;
            }
            finally
            {
                if (stack != null)
                {
                    vm.ReleaseMarshalOwner(stack);
                    stack.Release();
                }
                if (returnRental && pool != null) ReturnArray(vm, pool, rented, clearArray: false);
            }
        }
    }
}
