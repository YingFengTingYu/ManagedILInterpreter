using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private static readonly Lazy<MethodDefinition> ObjectToStringMethod = new(() =>
            Catalog.Value.Find("System.Private.CoreLib", "System.Object")!.Methods.Single(m => m.Name == "ToString"));

        private static bool TryStringJoin(ManagedVm vm, MethodReference method, object?[] args, out object? result)
        {
            result = null;
            if (method.HasThis || method.ExplicitThis || method.ReturnType.MetadataType != MetadataType.String ||
                args.Length is < 1 or > 4 || method.Parameters.Count != args.Length)
            {
                return false;
            }

            bool join = method.Name == "Join";
            var firstType = method.Parameters[0].ParameterType;
            if (join && (args.Length is not (2 or 4) || firstType.MetadataType is not (MetadataType.Char or MetadataType.String)))
                return false;
            if (!join && (args.Length > 1 || firstType.MetadataType == MetadataType.Object))
                return TryConcatParts(vm, method, args, out result);

            int index = join ? 1 : 0;
            bool range = args.Length == 4;
            var parameter = method.Parameters[index].ParameterType;
            var input = args[index];
            string separator = join ? vm.PublishString(args[0])?.ToString() ?? string.Empty : string.Empty;
            if (method is GenericInstanceMethod generic)
            {
                if (range || generic.GenericArguments is not [var element] ||
                    !IsFrameworkGeneric(parameter, EnumerableName, element))
                    return false;
                var items = LinqSource(vm, parameter, element, input ?? throw new ArgumentNullException("values"));
                result = JoinValues(vm, separator, element, items);
                return true;
            }

            if (!ValidScalarSignature(method)) return false;
            var strings = method.Module.TypeSystem.String;
            var objects = method.Module.TypeSystem.Object;
            if (!range && (!join || firstType.MetadataType == MetadataType.String) &&
                IsFrameworkGeneric(parameter, EnumerableName, strings))
            {
                var items = LinqSource(vm, parameter, strings, input ?? throw new ArgumentNullException("values"));
                result = JoinValues(vm, separator, strings, items);
                return true;
            }

            if (parameter is ArrayType { IsVector: true } array && array.ElementType.MetadataType is MetadataType.String or MetadataType.Object)
            {
                bool stringArray = array.ElementType.MetadataType == MetadataType.String;
                if (range && (!stringArray || method.Parameters[2].ParameterType.MetadataType != MetadataType.Int32 ||
                    method.Parameters[3].ParameterType.MetadataType != MetadataType.Int32))
                    return false;
                if (input == null)
                {
                    string name = (join, stringArray) switch { (true, true) => "value", (false, false) => "args", _ => "values" };
                    throw new ArgumentNullException(name);
                }
                var values = (Array)input;
                int startIndex = range ? (int)args[2]! : 0;
                int count = range ? (int)args[3]! : values.Length;
                ArgumentOutOfRangeException.ThrowIfNegative(startIndex);
                ArgumentOutOfRangeException.ThrowIfNegative(count);
                ArgumentOutOfRangeException.ThrowIfGreaterThan(startIndex, values.Length - count);
                result = JoinValues(vm, separator, array.ElementType, ArrayItems());
                return true;

                IEnumerable<object?> ArrayItems()
                {
                    for (int i = startIndex; i < startIndex + count; i++) yield return values.GetValue(i);
                }
            }

            if (!range && input is BclSpan { ReadOnly: true } span && Matches(parameter, span.Type) &&
                (IsFrameworkGeneric(parameter, ReadOnlySpanName, strings) || IsFrameworkGeneric(parameter, ReadOnlySpanName, objects)))
            {
                CheckLength(span.Length);
                result = JoinValues(vm, separator, span.Element, SpanItems());
                return true;

                IEnumerable<object?> SpanItems()
                {
                    for (int i = 0; i < span.Length; i++) yield return span.Address(vm, i).Value;
                }
            }
            return false;
        }

        private static bool TryConcatParts(ManagedVm vm, MethodReference method, object?[] args, out object? result)
        {
            result = null;
            if (!ValidScalarSignature(method)) return false;
            var parameter = method.Parameters[0].ParameterType;
            bool characters = IsFrameworkGeneric(parameter, ReadOnlySpanName, method.Module.TypeSystem.Char);
            if (!characters && parameter.MetadataType is not (MetadataType.String or MetadataType.Object)) return false;
            if (parameter.MetadataType == MetadataType.Object && args.Length > 3) return false;

            if (method.Parameters.Any(p => !Matches(p.ParameterType, parameter))) return false;

            int length = 0;
            string? Read(int i)
            {
                string? text = characters ? SpanText(vm, (BclSpan)args[i]!) : ItemText(vm, parameter, args[i]);
                length = checked(length + (text?.Length ?? 0));
                CheckLength(length);
                return text;
            }

            // Fixed arity string.Concat preserves the only nonempty input string.
            result = args.Length switch
            {
                1 => Read(0) ?? string.Empty,
                2 => string.Concat(Read(0), Read(1)),
                3 => string.Concat(Read(0), Read(1), Read(2)),
                _ => string.Concat(Read(0), Read(1), Read(2), Read(3))
            };
            return true;
        }

        private static string? ItemText(ManagedVm vm, TypeReference element, object? value)
        {
            if (value is null or string) return (string?)vm.PublishString(value);
            return (string?)vm.Call(ObjectToStringMethod.Value, GenericContext.Empty, CopyElement(vm, element, value), [], true);
        }

        private static string JoinValues(ManagedVm vm, string separator,
            TypeReference element, IEnumerable<object?> items)
        {
            if (element.IsValueType && vm.FindGuestType(element) is { IsEnum: false } &&
                Catalog.Value.Find("System.Private.CoreLib", "System.ISpanFormattable") is { } contract &&
                vm.IsGuestAssignable(element, contract))
            {
                using var cursor = items.GetEnumerator();
                if (!cursor.MoveNext()) return string.Empty;
                var first = CopyElement(vm, element, cursor.Current);
                // The single-element generic overload calls ToString even on an ISpanFormattable value.
                if (!cursor.MoveNext()) return ItemText(vm, element, first) ?? string.Empty;
                return JoinFormatted(vm, contract, separator, first, cursor);
            }

            int length = 0;
            bool needsSeparator = false;
            return string.Join(separator, items.Select(value =>
            {
                vm.Tick();
                string? text = ItemText(vm, element, value);
                length = checked(length + (needsSeparator ? separator.Length : 0) + (text?.Length ?? 0));
                CheckLength(length);
                needsSeparator = true;
                return text;
            }));
        }

        private static string JoinFormatted(ManagedVm vm, TypeDefinition contract, string separator,
            object? first, IEnumerator<object?> cursor)
        {
            var tryFormat = contract.Methods.Single(m => m.Name == "TryFormat");
            var destinationType = (GenericInstanceType)tryFormat.Parameters[0].ParameterType;
            var format = vm.Default(tryFormat.Parameters[2].ParameterType, GenericContext.Empty);
            var provider = vm.Profile.CurrentCulture;
            char[] buffer = new char[256];
            int length = 0;
            Append(first);
            do
            {
                int end = checked(length + separator.Length);
                if (end > buffer.Length) Grow(end);
                separator.CopyTo(buffer.AsSpan(length));
                length = end;
                Append(cursor.Current);
            } while (cursor.MoveNext());
            return new string(buffer, 0, length);

            void Grow(int required)
            {
                CheckLength(required);
                Array.Resize(ref buffer, Math.Min(MaxCollectionLength, Math.Max(required, buffer.Length * 2)));
            }

            void Append(object? item)
            {
                int written = 0;
                var count = new VmReference(() => written, value => written = (int)value!);
                while (true)
                {
                    vm.Tick();
                    var span = new BclSpan(destinationType, buffer, length, buffer.Length - length);
                    if (vm.Call(tryFormat, GenericContext.Empty, vm.Copy(item), [span, count, format, provider], true) is true)
                    {
                        if ((uint)written > (uint)span.Length) throw new FormatException("TryFormat returned an invalid character count.");
                        length += written;
                        return;
                    }
                    Grow(buffer.Length + 1);
                }
            }
        }
    }
}
