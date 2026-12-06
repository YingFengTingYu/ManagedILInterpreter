using System.Text;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private static bool TryTextSpan(ManagedVm vm, MethodReference method, object? target, object?[] args, out object? result)
        {
            result = null;
            if (!method.HasThis && method.Name is "ToUpperOrdinal" or "ToLowerOrdinal" &&
                method.DeclaringType.FullName == "System.MemoryExtensions" && ValidScalarSignature(method) &&
                method.ReturnType.MetadataType == MetadataType.Int32 &&
                args is [BclSpan { ReadOnly: true } sourceSpan, BclSpan { ReadOnly: false } destinationSpan] &&
                sourceSpan.Element.MetadataType == MetadataType.Char && destinationSpan.Element.MetadataType == MetadataType.Char &&
                Matches(sourceSpan.Type, method.Parameters[0].ParameterType) && Matches(destinationSpan.Type, method.Parameters[1].ParameterType))
            {
                result = OrdinalTextSpan(vm, sourceSpan, destinationSpan, method.Name == "ToUpperOrdinal");
                return true;
            }

            if (!method.HasThis || args.Length is < 1 or > 2 || args[0] is not BclSpan { ReadOnly: true } input ||
                !Matches(input.Type, method.Parameters[0].ParameterType))
            {
                return false;
            }

            var owner = method.DeclaringType.FullName;
            if (owner == "System.String" && target is string source && method.Name == "Split" && args.Length == 1 &&
                input.Element.MetadataType == MetadataType.Char && method.ReturnType is ArrayType { ElementType.MetadataType: MetadataType.String })
            {
                result = source.Split(SpanText(vm, input).AsSpan());
                return true;
            }
            if (owner != "System.Text.Encoding" || target is not Encoding encoding)
            {
                return false;
            }

            if (args.Length == 1)
            {
                switch (method.Name, input.Element.MetadataType, method.ReturnType.MetadataType)
                {
                    case ("GetByteCount", MetadataType.Char, MetadataType.Int32): result = encoding.GetByteCount(SpanText(vm, input)); return true;
                    case ("GetCharCount", MetadataType.Byte, MetadataType.Int32): result = encoding.GetCharCount(SpanInput<byte>(vm, input)); return true;
                    case ("GetString", MetadataType.Byte, MetadataType.String): result = encoding.GetString(SpanInput<byte>(vm, input)); return true;
                }
            }
            if (args is not [_, BclSpan { ReadOnly: false } output] || !Matches(output.Type, method.Parameters[1].ParameterType) ||
                method.ReturnType.MetadataType != MetadataType.Int32)
            {
                return false;
            }

            if (method.Name == "GetBytes" && input.Element.MetadataType == MetadataType.Char && output.Element.MetadataType == MetadataType.Byte)
            {
                var chars = SpanText(vm, input);
                var buffer = SpanInput<byte>(vm, output);
                try { result = encoding.GetBytes(chars.AsSpan(), buffer); }
                finally { WriteSpanBuffer(vm, output, buffer); }
                return true;
            }
            if (method.Name == "GetChars" && input.Element.MetadataType == MetadataType.Byte && output.Element.MetadataType == MetadataType.Char)
            {
                var bytes = SpanInput<byte>(vm, input);
                var buffer = SpanInput<char>(vm, output);
                try { result = encoding.GetChars(bytes.AsSpan(), buffer.AsSpan()); }
                finally { WriteSpanBuffer(vm, output, buffer); }
                return true;
            }
            return false;
        }

        private static int OrdinalTextSpan(ManagedVm vm, BclSpan source, BclSpan destination, bool upper)
        {
            if (source.Length == 0)
            {
                return 0;
            }

            if (destination.Length != 0)
            {
                var firstSource = vm.AsPointer(source.Address(vm, 0));
                var firstDestination = vm.AsPointer(destination.Address(vm, 0));
                if (firstSource.SameRegion(firstDestination) &&
                    firstSource.Offset < firstDestination.Offset + (long)destination.Length * sizeof(char) &&
                    firstDestination.Offset < firstSource.Offset + (long)source.Length * sizeof(char))
                {
                    throw new InvalidOperationException("This operation is invalid on overlapping buffers.");
                }
            }

            if (destination.Length < source.Length)
            {
                return -1;
            }

            var buffer = SpanInput<char>(vm, source);
            OrdinalCase(buffer, buffer, upper);
            WriteSpanBuffer(vm, destination, buffer);
            return buffer.Length;
        }

        private static T[] SpanInput<T>(ManagedVm vm, BclSpan span)
        {
            CheckLength(span.Length);
            var buffer = new T[span.Length];
            for (int i = 0; i < buffer.Length; i++)
            {
                vm.Tick();
                buffer[i] = (T)span.Address(vm, i).Value!;
            }
            return buffer;
        }

        private static void WriteSpanBuffer<T>(ManagedVm vm, BclSpan output, T[] buffer)
        {
            for (int i = 0; i < buffer.Length; i++)
            {
                vm.Tick();
                output.Address(vm, i).Value = buffer[i];
            }
        }
    }
}
