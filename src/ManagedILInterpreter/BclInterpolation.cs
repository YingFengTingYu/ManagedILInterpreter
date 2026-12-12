using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        internal const string InterpolationHandlerName = "System.Runtime.CompilerServices.DefaultInterpolatedStringHandler";
        internal const string BuilderHandlerName = "System.Text.StringBuilder/AppendInterpolatedStringHandler";
        private sealed record Interpolation(TypeReference Type, ModFormatter Formatter, char[] Buffer, BclSpan? Initial, int Length) : IFrameworkValue
        {
            public MutableText? Destination { get; init; }
        }

        private static string InterpolatedText(ManagedVm vm, Interpolation handler) => handler.Initial is { } span
            ? SpanText(vm, span.Slice(0, handler.Length)) : new string(handler.Buffer, 0, handler.Length);

        private static bool TryInterpolation(ManagedVm vm, MethodReference site, object? target, object?[] args,
            bool construct, out object? result)
        {
            result = null;
            var slot = target as VmReference;
            if (site.DeclaringType.FullName == BuilderHandlerName && site.Name == ".ctor" && site.HasThis && ValidScalarSignature(site) &&
                site.FullName is "System.Void System.Text.StringBuilder/AppendInterpolatedStringHandler::.ctor(System.Int32,System.Int32,System.Text.StringBuilder)" or
                "System.Void System.Text.StringBuilder/AppendInterpolatedStringHandler::.ctor(System.Int32,System.Int32,System.Text.StringBuilder,System.IFormatProvider)" &&
                args[2] is MutableText builderTarget)
            {
                var formatter = new ModFormatter(vm, site.Module, args.Length == 4 ? args[3] : null);
                formatter.GetFormat(typeof(ICustomFormatter));
                var handlerValue = new Interpolation(site.DeclaringType, formatter, [], null, 0) { Destination = builderTarget };
                if (construct)
                {
                    result = handlerValue;
                }
                else if (slot != null)
                {
                    slot.Value = handlerValue;
                }
                else
                {
                    return false;
                }

                return true;
            }
            if (site.Name == ".ctor" && site.HasThis && args is [int literalLength, int fields, ..] &&
                site.Parameters[0].ParameterType.MetadataType == MetadataType.Int32 &&
                site.Parameters[1].ParameterType.MetadataType == MetadataType.Int32 &&
                (args.Length == 2 || args.Length is 3 or 4 && site.Parameters[2].ParameterType.FullName == "System.IFormatProvider" &&
                    (args.Length == 3 || args[3] is BclSpan { ReadOnly: false, Element.MetadataType: MetadataType.Char })))
            {
                var formatter = new ModFormatter(vm, site.Module, args.Length >= 3 ? args[2] : null);
                formatter.GetFormat(typeof(ICustomFormatter));
                int estimate = (int)PortableHostUtilities.Clamp((long)literalLength + (long)fields * 11, 16, 256);
                var seed = args.Length == 4 ? (BclSpan)args[3]! : null;
                var initial = new Interpolation(site.DeclaringType, formatter, seed == null ? new char[estimate] : [], seed, 0);
                if (construct)
                {
                    result = initial;
                }
                else if (slot != null)
                {
                    slot.Value = initial;
                }
                else
                {
                    return false;
                }

                return true;
            }
            if (!site.HasThis || (slot?.Value ?? target) is not Interpolation handler)
            {
                return false;
            }
            if (handler.Destination != null && site.Name is not ("AppendLiteral" or "AppendFormatted"))
            {
                return false;
            }

            if (site.Name == "Clear" && args.Length == 0 && slot != null)
            {
                slot.Value = handler with { Buffer = [], Initial = null, Length = 0 };
                return true;
            }
            if (site.Name is "ToString" or "ToStringAndClear" && args.Length == 0 && site.ReturnType.MetadataType == MetadataType.String)
            {
                result = InterpolatedText(vm, handler);
                if (site.Name == "ToStringAndClear" && slot != null)
                {
                    slot.Value = handler with { Buffer = [], Initial = null, Length = 0 };
                }

                return true;
            }
            if (slot == null || site.ReturnType.MetadataType != MetadataType.Void)
            {
                return false;
            }

            string text;
            int alignment = 0;
            if (site.Name == "AppendLiteral" && args is [string literal])
            {
                text = literal;
            }
            else if (site.Name == "AppendFormatted" && args.Length is >= 1 and <= 3)
            {
                string? format = null;
                for (int i = 1; i < args.Length; i++)
                {
                    switch (site.Parameters[i].ParameterType.MetadataType)
                    {
                        case MetadataType.Int32: alignment = (int)args[i]!; break;
                        case MetadataType.String: format = (string?)args[i]; break;
                        default: return false;
                    }
                }
                text = args[0] is BclSpan span ? SpanText(vm, span) : handler.Formatter.Format(format, args[0], null);
            }
            else
            {
                return false;
            }

            long width = Math.Max(text.Length, Math.Abs((long)alignment));
            if (handler.Destination is { } builder)
            {
                if (width > MaxCollectionLength - builder.Text.Length)
                {
                    throw new VmLimitException("Interpolated text exceeds the mod size limit.");
                }

                vm.ChargeBlock((int)width);
                int pad = (int)width - text.Length;
                if (alignment > 0)
                {
                    builder.Text.Append(' ', pad);
                }

                builder.Text.Append(text);
                if (alignment < 0)
                {
                    builder.Text.Append(' ', pad);
                }

                return true;
            }
            if (width + handler.Length > MaxCollectionLength)
            {
                throw new VmLimitException("Interpolated string exceeds the mod size limit.");
            }

            int end = handler.Length + (int)width;
            var buffer = handler.Buffer;
            int padding = (int)width - text.Length;
            if (handler.Initial is { } original)
            {
                if (end <= original.Length)
                {
                    for (int i = 0; i < (int)width; i++)
                    {
                        vm.Tick();
                        int index = alignment > 0 ? i - padding : i;
                        original.Address(vm, handler.Length + i).Value = (uint)index < (uint)text.Length ? text[index] : ' ';
                    }
                    slot.Value = handler with { Length = end };
                    return true;
                }
                buffer = new char[Math.Max(end, Math.Min(MaxCollectionLength, original.Length * 2))];
                InterpolatedText(vm, handler).AsSpan().CopyTo(buffer);
            }
            else if (end > buffer.Length)
            {
                Array.Resize(ref buffer, Math.Max(end, Math.Min(MaxCollectionLength, buffer.Length * 2)));
            }

            var destination = buffer.AsSpan(handler.Length, (int)width);
            if (alignment > 0)
            {
                destination[..padding].Fill(' ');
                text.AsSpan().CopyTo(destination[padding..]);
            }
            else
            {
                text.AsSpan().CopyTo(destination);
                destination[text.Length..].Fill(' ');
            }
            slot.Value = handler with { Buffer = buffer, Initial = null, Length = end };
            return true;
        }
    }
}
