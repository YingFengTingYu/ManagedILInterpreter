using System.Globalization;
using System.Text;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal partial class ManagedVm
    {
        private readonly Dictionary<string, string> interned = new(StringComparer.Ordinal) { [string.Empty] = string.Empty };
        private int internedCharacters;

        internal string? InternString(string text, bool add, bool literal = false)
        {
            if (interned.TryGetValue(text, out var existing))
            {
                return existing;
            }

            if (!add)
            {
                return null;
            }

            if (!literal)
            {
                if (text.Length > 1_000_000 - internedCharacters)
                {
                    throw new VmLimitException("Interned mod strings exceed the size limit.");
                }

                internedCharacters += text.Length;
            }
            interned.Add(text, text);
            return text;
        }
    }

    internal static partial class ManagedBcl
    {
        private static bool TryFormatting(ManagedVm vm, MethodReference method, object? target,
            object?[] args, bool construct, out object? result)
        {
            result = null;
            var owner = method.DeclaringType.FullName;
            if (owner == "System.Globalization.NumberFormatInfo" && !method.HasThis && ValidScalarSignature(method) &&
                Matches(method.ReturnType, method.DeclaringType))
            {
                if (method.Name == "get_CurrentInfo" && method.Parameters.Count == 0)
                {
                    result = vm.Profile.CurrentCulture.NumberFormat;
                    return true;
                }
                if (method.Name == "GetInstance" && method.Parameters is [{ ParameterType: var provider }] &&
                    CapabilityType(provider, "System.IFormatProvider") && args is [var input])
                {
                    var format = NumberFormatProvider(vm, method.Module, input);
                    result = format as NumberFormatInfo ?? format.GetFormat(typeof(NumberFormatInfo)) as NumberFormatInfo ??
                        vm.Profile.CurrentCulture.NumberFormat;
                    return true;
                }
            }
            if (method.Name == "ToString" && method.HasThis && !construct && !method.HasGenericParameters &&
                method.ReturnType.MetadataType == MetadataType.String && ValidScalarSignature(method) &&
                (target is VmReference slot ? slot.Value : target) is IFormattable scalar &&
                owner is "System.SByte" or "System.Byte" or "System.Int16" or "System.UInt16" or "System.Int32" or
                    "System.UInt32" or "System.Int64" or "System.UInt64" or "System.Single" or "System.Double" or
                    "System.Decimal" or "System.DateTime" or "System.DateTimeOffset" or "System.TimeSpan" or "System.IntPtr" or "System.UIntPtr")
            {
                var parameters = method.Parameters;
                int providerIndex = parameters.Count != 0 && parameters[0].ParameterType.MetadataType == MetadataType.String ? 1 : 0;
                bool hasProvider = parameters.Count == providerIndex + 1 && parameters[providerIndex].ParameterType.FullName == "System.IFormatProvider";
                if (hasProvider || vm.Profile.InvariantGlobalization && parameters.Count == providerIndex)
                {
                    result = new ModFormatter(vm, method.Module, hasProvider ? args[providerIndex] : null)
                        .Format(providerIndex == 1 ? (string?)args[0] : null, scalar, null);
                    return true;
                }
            }
            if (owner is not ("System.String" or "System.Globalization.CultureInfo" or "System.IFormatProvider") ||
                !ValidScalarSignature(method))
            {
                return false;
            }
            if (owner == "System.Globalization.CultureInfo" && vm.Profile.InvariantGlobalization)
            {
                if (TryInvariantCulture(vm, method, args, construct, out result))
                {
                    return true;
                }
            }
            else if (vm.Profile.MonoCompatibility && owner == "System.Globalization.CultureInfo" &&
                (construct || method.ReturnType.FullName is "System.Globalization.CultureInfo" or "System.Globalization.CultureInfo[]") &&
                TryGetMonoCulture(vm, method, target, args, construct, out result))
            {
                if (result is CultureInfo culture)
                {
                    result = MonoCulture(culture);
                }
                else if (result is CultureInfo[] cultures)
                {
                    for (int i = 0; i < cultures.Length; i++)
                    {
                        vm.Tick();
                        cultures[i] = MonoCulture(cultures[i]);
                    }
                }
                return true;
            }

            if (!method.HasThis && method.FullName is "System.String System.String::Intern(System.String)" or
                            "System.String System.String::IsInterned(System.String)")
            {
                var text = (string?)args[0] ?? throw new ArgumentNullException("str");
                result = vm.InternString(text, method.Name == "Intern"); return true;
            }
            if (owner == "System.String" && construct && method.HasThis &&
                method.FullName == "System.Void System.String::.ctor(System.Char,System.Int32)")
            {
                int count = (int)args[1]!;
                CheckLength(count);
                result = vm.TrackConstructedString(new string((char)args[0]!, count));
                return true;
            }
            if (owner == "System.String" && construct && method.HasThis && method.FullName is
                "System.Void System.String::.ctor(System.Char[])" or "System.Void System.String::.ctor(System.Char[],System.Int32,System.Int32)")
            {
                var chars = (char[]?)args[0];
                int length = args.Length == 1 ? chars?.Length ?? 0 : (int)args[2]!;
                if (length > 0 && length <= (chars?.Length ?? 0))
                {
                    vm.ChargeBlock(length);
                }

                var text = args.Length == 1 ? new string(chars) : new string(chars!, (int)args[1]!, length);
                result = vm.TrackConstructedString(text);
                return true;
            }
            if (owner != "System.String")
            {
                switch (method.FullName)
                {
                    case "System.Globalization.CultureInfo System.Globalization.CultureInfo::get_InvariantCulture()" when !method.HasThis:
                        result = CultureInfo.InvariantCulture; return true;
                    case "System.Globalization.CultureInfo System.Globalization.CultureInfo::get_CurrentCulture()" when !method.HasThis:
                        result = CultureInfo.CurrentCulture; return true;
                    case "System.Object System.Globalization.CultureInfo::GetFormat(System.Type)" or
                        "System.Object System.IFormatProvider::GetFormat(System.Type)" when method.HasThis && target is CultureInfo culture:
                        if (args[0] is BclType descriptor && ScalarPlatformType(descriptor.Metadata))
                        {
                            result = descriptor.Metadata.FullName switch
                            {
                                "System.Globalization.NumberFormatInfo" => culture.NumberFormat,
                                "System.Globalization.DateTimeFormatInfo" => culture.DateTimeFormat,
                                _ => null
                            };
                        }
                        return true;
                }
                return false;
            }
            if (construct || method.HasThis || method.Name != "Format" || method.ReturnType.MetadataType != MetadataType.String)
            {
                return false;
            }

            var p = method.Parameters;
            int first = p.Count != 0 && p[0].ParameterType.FullName == "System.IFormatProvider" ? 1 : 0;
            if (p.Count <= first + 1 || p[first].ParameterType.MetadataType != MetadataType.String)
            {
                return false;
            }

            return FormatComposite(vm, method, args, first, first == 0 ? null : args[0], out result);
        }

        private static bool FormatComposite(ManagedVm vm, MethodReference method, object?[] args, int first, object? provider, out object? result)
        {
            result = null;
            var p = method.Parameters;
            int argumentCount = p.Count - first - 1;
            object?[] items;
            if (argumentCount == 1 && args[^1] is BclSpan span && span.ReadOnly && span.Element.MetadataType == MetadataType.Object &&
                Matches(p[^1].ParameterType, span.Type))
            {
                CheckLength(span.Length);
                items = new object?[span.Length];
                for (int i = 0; i < items.Length; i++) { vm.Tick(); items[i] = span.Address(vm, i).Value; }
            }
            else if (argumentCount == 1 && p[^1].ParameterType is ArrayType { IsVector: true, ElementType.MetadataType: MetadataType.Object })
            {
                items = (object?[]?)args[^1] ?? throw new ArgumentNullException("args");
            }
            else if (argumentCount <= 3 && p.Skip(first + 1).All(parameter => parameter.ParameterType.MetadataType == MetadataType.Object))
            {
                items = PortableHostCollections.CopyRange(args, (first + 1)..);
            }
            else
            {
                return false;
            }

            var format = (string?)args[first] ?? throw new ArgumentNullException("format");
            CheckLength(format.Length);
            var formatter = new ModFormatter(vm, method.Module, provider);
            var text = new StringBuilder(Math.Min(format.Length, 256), MaxCollectionLength);
            text.AppendFormat(formatter, format, items);
            CheckLength(text.Length);
            result = text.ToString();
            return true;
        }

        // The framework parses composite formats and handles escaping/alignment. The adapter
        // controls the only boundary at which that formatter can ask a guest value to run code.
        private static object? ConvertText(ManagedVm vm, MethodReference site, object?[] args)
        {
            if (args[0] is GuestObject value)
            {
                var system = site.Module.TypeSystem;
                var convertible = new TypeReference("System", "IConvertible", site.Module, system.CoreLibrary);
                var provider = site.Parameters[1].ParameterType;
                if (vm.IsInstance(value, convertible, GenericContext.Empty))
                {
                    return vm.Call(KeyMethod(convertible, "ToString", system.String, provider), GenericContext.Empty, value, [args[1]], true);
                }

                var formattable = new TypeReference("System", "IFormattable", site.Module, system.CoreLibrary);
                if (vm.IsInstance(value, formattable, GenericContext.Empty))
                {
                    var toString = KeyMethod(formattable, "ToString", system.String, system.String);
                    toString.Parameters.Add(new ParameterDefinition(provider));
                    return vm.Call(toString, GenericContext.Empty, value, [null, args[1]], true);
                }
                return vm.Call(KeyMethod(system.Object, "ToString", system.String), GenericContext.Empty, value, [], true);
            }
            // Convert.ToString does not consult ICustomFormatter. The adapter still forwards numeric providers.
            var formatter = new ModFormatter(vm, site.Module, args[1]);
            return args[0] is IConvertible native ? native.ToString(args[1] as IFormatProvider ??
                (args[1] == null ? vm.Profile.CurrentCulture : (IFormatProvider)formatter)) : formatter.Format(null, args[0], null);
        }

        private sealed class ModFormatter(ManagedVm vm, ModuleDefinition module, object? provider) : IFormatProvider, ICustomFormatter
        {
            private readonly TypeReference providerType = Platform(module, "IFormatProvider");
            private readonly TypeReference formatterType = Platform(module, "ICustomFormatter");
            private readonly TypeReference formattableType = Platform(module, "IFormattable");
            private readonly TypeReference systemType = Platform(module, "Type");
            private object? custom;

            private static TypeReference Platform(ModuleDefinition module, string name) => new("System", name, module, module.TypeSystem.CoreLibrary);

            public object? GetFormat(Type? requested)
            {
                if (requested == typeof(ICustomFormatter))
                {
                    if (provider is GuestObject)
                    {
                        custom = ProviderFormat(formatterType);
                        if (custom != null && !vm.IsInstance(custom, formatterType, GenericContext.Empty))
                        {
                            throw new InvalidCastException("Expected an ICustomFormatter.");
                        }
                    }
                    return this;
                }
                if (provider is CultureInfo native)
                {
                    return native.GetFormat(requested);
                }

                if (provider is null)
                {
                    return null;
                }

                if (requested == typeof(NumberFormatInfo) || requested == typeof(DateTimeFormatInfo))
                {
                    var type = new TypeReference("System.Globalization", requested == typeof(NumberFormatInfo) ?
                        "NumberFormatInfo" : "DateTimeFormatInfo", module, module.TypeSystem.CoreLibrary);
                    return ProviderFormat(type);
                }
                return null;
            }

            private object? ProviderFormat(TypeReference type) => Invoke(provider!, providerType, "GetFormat",
                module.TypeSystem.Object, [systemType], [InternType(vm, new BclType(type))]);

            public string Format(string? format, object? value, IFormatProvider? ignored)
            {
                vm.Tick();
                var text = module.TypeSystem.String;
                if (custom is not null && Invoke(custom, formatterType, "Format", text, [text, module.TypeSystem.Object, providerType],
                    [format, value, provider]) is string overridden)
                {
                    return overridden;
                }

                if (value is GuestObject guest)
                {
                    var formatted = vm.IsInstance(guest, formattableType, GenericContext.Empty)
                        ? Invoke(guest, formattableType, "ToString", text, [text, providerType], [format, provider])
                        : Invoke(guest, module.TypeSystem.Object, "ToString", text, [], []);
                    return (string?)formatted ?? string.Empty;
                }
                if (value is GuestEnum item)
                {
                    return EnumText(item.Definition, item.Value, format);
                }

                if (value is BclType type)
                {
                    return ReflectionDisplayName(type.Metadata);
                }

                if (value is Array array && vm.ArrayElementType(array) is { } element)
                {
                    return element.FullName + "[]";
                }

                if (value is IFormattable scalar)
                {
                    var culture = provider is GuestObject ? this : provider as IFormatProvider ?? vm.Profile.CurrentCulture;
                    if (value is System.Numerics.BigInteger number) return FormatBigInteger(vm, number, format, culture);
                    CheckNumericFormatPrecision(format.AsSpan());
                    return scalar.ToString(format, culture) ?? string.Empty;
                }
                return FormatValue(vm, value);
            }

            private object? Invoke(object receiver, TypeReference owner, string name, TypeReference result,
                TypeReference[] parameters, object?[] values)
            {
                var method = new MethodReference(name, result, owner) { HasThis = true };
                foreach (var parameter in parameters)
                {
                    method.Parameters.Add(new ParameterDefinition(parameter));
                }

                return vm.Call(method, GenericContext.Empty, receiver, values, true);
            }
        }
    }
}
