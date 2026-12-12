using System.Globalization;
using System.Runtime.CompilerServices;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        // Retain sorted enum constants only as long as their mod's metadata is alive.
        private static readonly ConditionalWeakTable<TypeDefinition, EnumLayout> enumLayouts = new();
        private sealed record EnumConstant(string Name, object Value, ulong Bits);

        private sealed class EnumLayout
        {
            public readonly TypeReference Underlying;
            public readonly int Width;
            public readonly bool Signed;
            public readonly bool Flags;
            public readonly EnumConstant[] Members;

            public EnumLayout(TypeDefinition definition)
            {
                Underlying = definition.Fields.Single(f => !f.IsStatic && f.Name == "value__").FieldType;
                (Width, Signed) = Underlying.MetadataType switch
                {
                    MetadataType.SByte => (1, true),
                    MetadataType.Byte => (1, false),
                    MetadataType.Int16 => (2, true),
                    MetadataType.UInt16 => (2, false),
                    MetadataType.Int32 => (4, true),
                    MetadataType.UInt32 => (4, false),
                    MetadataType.Int64 => (8, true),
                    MetadataType.UInt64 => (8, false),
                    _ => throw new VmFaultException($"Unsupported enum backing type '{Underlying.FullName}'.")
                };
                Flags = definition.CustomAttributes.Any(a => a.AttributeType.FullName == "System.FlagsAttribute"
                    && PackageAssemblies.IsFramework(PackageAssemblies.Scope(a.AttributeType)));
                Members = definition.Fields.Where(f => f.IsLiteral && f.HasConstant)
                    .Select(f => new EnumConstant(f.Name, f.Constant, Bits(f.Constant)))
                    .OrderBy(m => m.Bits).ToArray();
            }

            public ulong Mask => ulong.MaxValue >> (64 - Width * 8);
            public ulong Bits(object value) => IntegerBits(value) & Mask;
            public bool Fits(ulong bits)
            {
                if (Width == 8)
                {
                    return true;
                }

                if (!Signed)
                {
                    return bits <= Mask;
                }

                long upper = (long)(Mask >> 1);
                return (long)bits >= -upper - 1 && (long)bits <= upper;
            }
            public object Number(ulong bits) => Underlying.MetadataType switch
            {
                MetadataType.SByte => (sbyte)bits,
                MetadataType.Byte => (byte)bits,
                MetadataType.Int16 => (short)bits,
                MetadataType.UInt16 => (ushort)bits,
                MetadataType.Int32 => (int)bits,
                MetadataType.UInt32 => (uint)bits,
                MetadataType.Int64 => (long)bits,
                _ => bits
            };
        }

        private static ulong IntegerBits(object value) => value switch
        {
            sbyte n => (ulong)n,
            short n => (ulong)n,
            int n => (ulong)n,
            long n => (ulong)n,
            byte n => n,
            ushort n => n,
            uint n => n,
            ulong n => n,
            char c => c,
            _ => throw new ArgumentException("Expected an enum or an integer.")
        };

        internal static string EnumText(TypeDefinition definition, object value, string? format)
        {
            var info = enumLayouts.GetValue(definition, static d => new EnumLayout(d));
            char mode = string.IsNullOrEmpty(format) ? 'G' : format!.Length == 1 ? char.ToUpperInvariant(format[0]) : '\0';
            ulong bits = info.Bits(value);
            if (mode == 'X')
            {
                return bits.ToString($"X{2 * info.Width}", CultureInfo.InvariantCulture);
            }

            string Numeric() => Convert.ToString(value, CultureInfo.InvariantCulture)!;
            if (mode == 'D')
            {
                return Numeric();
            }

            if (mode is not ('F' or 'G'))
            {
                throw new FormatException("Enum format must be G, F, D or X.");
            }

            if (mode == 'G' && !info.Flags || bits == 0)
            {
                return info.Members.FirstOrDefault(m => m.Bits == bits)?.Name ?? Numeric();
            }
            // Prefer the largest named combination. A leftover bit requires a numeric result.
            ulong left = bits;
            var names = new List<string>();
            for (int i = info.Members.Length - 1; i >= 0 && left != 0; i--)
            {
                var member = info.Members[i];
                if (member.Bits != 0 && (left & member.Bits) == member.Bits)
                {
                    names.Add(member.Name);
                    left &= ~member.Bits;
                }
            }
            if (left != 0)
            {
                return Numeric();
            }

            names.Reverse();
            return string.Join(", ", names);
        }

        private static bool TryEnum(ManagedVm vm, MethodReference method, object? target, object?[] args, out object? result)
        {
            result = null;
            var owner = OpenName(method.DeclaringType);
            if (target is GuestEnum receiver && owner is "System.Enum" or "System.Object" or "System.ValueType"
                or "System.IComparable" or "System.IFormattable")
            {
                switch (method.Name)
                {
                    case "GetValue" when owner == "System.Enum" && method.HasThis && ValidScalarSignature(method) &&
                        method.FullName == "System.Object System.Enum::GetValue()":
                        result = receiver.Value; return true;
                    case "ToString":
                        result = EnumText(receiver.Definition, receiver.Value, args.FirstOrDefault() as string); return true;
                    case "HasFlag" when args.Length == 1:
                        PortableHostGuards.ThrowIfNull(args[0], "flag");
                        if (args[0] is not GuestEnum flag || !Matches(flag.Type, receiver.Type))
                        {
                            throw new ArgumentException("The flag must have the same enum type.");
                        }

                        ulong bits = IntegerBits(flag.Value);
                        result = (IntegerBits(receiver.Value) & bits) == bits; return true;
                    case "Equals" when args.Length == 1:
                        result = receiver.Equals(args[0]); return true;
                    case "GetHashCode" when args.Length == 0:
                        result = receiver.Value.GetHashCode(); return true;
                    case "CompareTo" when args.Length == 1:
                        if (args[0] is null) { result = 1; return true; }
                        if (args[0] is not GuestEnum other || !Matches(receiver.Type, other.Type))
                        {
                            throw new ArgumentException("Cannot compare different enum types.");
                        }

                        result = ((IComparable)receiver.Value).CompareTo(other.Value); return true;
                }
            }
            if (owner == "System.Convert" && args is [GuestEnum convertible])
            {
                if (method.Name == "ToString") { result = convertible.ToString(); return true; }
                return ConvertPrimitive(vm, method.Name, convertible.Value, out result);
            }
            bool generic = method is GenericInstanceMethod { GenericArguments.Count: 1 };
            if (owner != "System.Enum" || method.HasThis)
            {
                return false;
            }

            if (!generic && args is [null, ..])
            {
                throw new ArgumentNullException("enumType");
            }

            var type = generic ? ((GenericInstanceMethod)method).GenericArguments[0] : (args.FirstOrDefault() as BclType)?.Metadata;
            if (type is null)
            {
                return false;
            }

            var definition = vm.FindGuestType(type);
            if (definition?.IsEnum != true || PackageAssemblies.IsFramework(PackageAssemblies.Scope(type)))
            {
                throw new ArgumentException($"Expected a package-local enum, got '{type.FullName}'.");
            }

            var info = enumLayouts.GetValue(definition, static d => new EnumLayout(d));
            var arguments = args.AsSpan(generic ? 0 : 1);
            switch (method.Name)
            {
                case "GetUnderlyingType": result = new BclType(info.Underlying); return true;
                case "ToObject" when arguments.Length == 1:
                    PortableHostGuards.ThrowIfNull(arguments[0], "value");
                    var input = arguments[0] is GuestEnum item ? item.Value : arguments[0]!;
                    var bits = input is bool flag ? (flag ? 1UL : 0UL) : IntegerBits(input);
                    result = vm.ConvertValue(info.Number(bits), type, GenericContext.Empty);
                    return true;
                case "GetNames" or "GetValues" or "GetValuesAsUnderlyingType" when arguments.Length == 0:
                    bool names = method.Name == "GetNames", underlying = method.Name == "GetValuesAsUnderlyingType";
                    var values = vm.NewArray(names ? method.Module.TypeSystem.String : underlying ? info.Underlying : type,
                        GenericContext.Empty, info.Members.Length);
                    for (int i = 0; i < info.Members.Length; i++)
                    {
                        vm.Tick();
                        var m = info.Members[i];
                        values.SetValue(names ? m.Name : underlying ? m.Value : vm.ConvertValue(m.Value, type, GenericContext.Empty), i);
                    }
                    result = values; return true;
                case "GetName" when arguments.Length == 1:
                    PortableHostGuards.ThrowIfNull(arguments[0], "value");
                    var raw = arguments[0] is GuestEnum named ? named.Value : arguments[0]!;
                    ulong number = IntegerBits(raw);
                    result = info.Fits(number) ? info.Members.FirstOrDefault(m => m.Bits == (number & info.Mask))?.Name : null;
                    return true;
                case "IsDefined" when arguments.Length == 1:
                case "Format" when arguments.Length == 2:
                    PortableHostGuards.ThrowIfNull(arguments[0], "value");
                    bool formatting = method.Name == "Format";
                    object value = arguments[0]!;
                    if (!formatting && value is string name) { result = info.Members.Any(m => m.Name == name); return true; }
                    if (value is GuestEnum e && Matches(type, e.Type))
                    {
                        value = e.Value;
                    }

                    if (value.GetType() != info.Number(0).GetType())
                    {
                        throw new ArgumentException("Expected the enum or its exact backing type.");
                    }

                    if (formatting)
                    {
                        PortableHostGuards.ThrowIfNull(arguments[1], "format");
                        if (arguments[1] is not string { Length: 1 })
                        {
                            throw new FormatException("Expected a single enum format specifier.");
                        }
                    }
                    result = formatting ? EnumText(definition, value, (string?)arguments[1]) : info.Members.Any(m => m.Bits == info.Bits(value));
                    return true;
                case "Parse" or "TryParse" when method.Parameters[generic ? 0 : 1].ParameterType.MetadataType == MetadataType.String:
                    return ParseEnum(vm, method.Name == "TryParse", generic, type, info, arguments, out result);
                default: return false;
            }
        }

        private static bool ParseEnum(ManagedVm vm, bool tryParse, bool generic, TypeReference type, EnumLayout info,
            ReadOnlySpan<object?> args, out object? result)
        {
            var output = tryParse ? (VmReference)args[^1]! : null;
            bool ignoreCase = args.Length > 1 && args[1] is true;
            try
            {
                string text = ((string?)args[0] ?? throw new ArgumentNullException("value")).Trim();
                var parsed = ParseEnumText(info, text, ignoreCase);
                var value = vm.ConvertValue(parsed, type, GenericContext.Empty);
                if (output == null)
                {
                    result = value;
                }
                else { output.Value = value; result = true; }
            }
            catch (Exception ex) when (tryParse && ex is ArgumentException or OverflowException)
            {
                output!.Value = generic ? vm.Default(type, GenericContext.Empty) : null;
                result = false;
            }
            return true;
        }

        private static object ParseEnumText(EnumLayout info, string text, bool ignoreCase)
        {
            if (text.Length > 0 && (PortableHostUtilities.IsAsciiDigit(text[0]) || text[0] is '+' or '-'))
            {
                try
                {
                    ulong raw = info.Signed
                        ? (ulong)long.Parse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture)
                        : ulong.Parse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
                    if (!info.Fits(raw))
                    {
                        throw new OverflowException("Value is outside the enum backing range.");
                    }

                    return info.Number(raw);
                }
                catch (FormatException) { /* Non-numeric tokens may still be enum member names. */ }
            }
            ulong combined = 0;
            foreach (var part in text.Split(','))
            {
                string name = part.Trim();
                var member = info.Members.FirstOrDefault(m => m.Name.Equals(name,
                    ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
                if (member is null)
                {
                    throw new ArgumentException($"Unknown enum value '{text}'.");
                }

                combined |= member.Bits;
            }
            return info.Number(combined);
        }
    }
}
