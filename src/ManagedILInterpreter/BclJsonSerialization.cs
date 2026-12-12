using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const string JsonNamespace = "System.Text.Json";
        private const string JsonOptionsName = JsonNamespace + ".JsonSerializerOptions";
        private const string JsonDefaultsName = JsonNamespace + ".JsonSerializerDefaults";
        private const string JsonSerializerName = JsonNamespace + ".JsonSerializer";
        private const string JsonExceptionName = JsonNamespace + ".JsonException";

        private static bool JsonContract(TypeReference type, string name) => CapabilityType(type, name, JsonNamespace) &&
            FrameworkTypeDefinition(type)?.Module.Assembly.Name.Name == JsonNamespace;

        private static bool TryGuestJson(ManagedVm vm, MethodReference method, GenericContext generics,
            object? target, object?[] args, bool construct, out object? result)
        {
            result = null;
            if (method.ExplicitThis)
            {
                return false;
            }
            if (method.Name == "get_Path" && target is JsonException error && JsonContract(method.DeclaringType, JsonExceptionName) &&
                method.HasThis && !method.HasParameters && CapabilityType(method.ReturnType, "System.String"))
            {
                result = error.Path;
                return true;
            }

            if (JsonContract(method.DeclaringType, JsonOptionsName) && method.HasThis &&
                method.CallingConvention == MethodCallingConvention.Default && method is not MethodSpecification &&
                !method.HasGenericParameters)
            {
                switch (method.Name)
                {
                    case ".ctor" when construct && CapabilityType(method.ReturnType, "System.Void") &&
                        (method.Parameters.Count == 0 ||
                         method.Parameters is [{ ParameterType: var defaults }] && JsonContract(defaults, JsonDefaultsName)):
                        var naming = args.Length == 0 ? JsonSerializerDefaults.General : (JsonSerializerDefaults)(int)args[0]!;
                        result = new GuestJsonOptions(method.DeclaringType, naming);
                        return true;
                    case "set_WriteIndented" when target is GuestJsonOptions options && CapabilityType(method.ReturnType, "System.Void") &&
                        method.Parameters is [{ ParameterType: var flag }] && CapabilityType(flag, "System.Boolean"):
                        options.SetIndented((bool)args[0]!);
                        return true;
                    case "get_WriteIndented" when target is GuestJsonOptions options && method.Parameters.Count == 0 &&
                        CapabilityType(method.ReturnType, "System.Boolean"):
                        result = options.Indented;
                        return true;
                }
                return false;
            }

            if (method is not GenericInstanceMethod { GenericArguments: [var element], HasThis: false } generic ||
                !JsonContract(method.DeclaringType, JsonSerializerName) || generic.ElementMethod.GenericParameters.Count != 1 ||
                method.CallingConvention is not (MethodCallingConvention.Default or MethodCallingConvention.Generic) ||
                method.Parameters is not [{ ParameterType: var valueType }, { ParameterType: var optionsType }] ||
                !JsonContract(optionsType, JsonOptionsName) ||
                args[1] is not (null or GuestJsonOptions))
            {
                return false;
            }

            var settings = args[1] as GuestJsonOptions;
            if (method.Name == "Deserialize" && CapabilityType(valueType, "System.String") &&
                (method.ReturnType is GenericParameter { Type: GenericParameterType.Method, Position: 0 } || Matches(method.ReturnType, element)))
            {
                var json = (string?)args[0] ?? throw new ArgumentNullException("json");
                if (settings != null) settings.ReadOnly = true;
                vm.ChargeBlock(Encoding.UTF8.GetByteCount(json));
                using var document = JsonDocument.Parse(json);
                result = new GuestJsonReader(vm, settings).Read(document.RootElement, vm.ResolveType(element, generics), "$");
                return true;
            }
            if (valueType is not GenericParameter { Type: GenericParameterType.Method, Position: 0 } && !Matches(valueType, element)) return false;
            bool stringOutput = method.Name == "Serialize" && CapabilityType(method.ReturnType, "System.String");
            bool byteOutput = method.Name == "SerializeToUtf8Bytes" &&
                method.ReturnType is ArrayType { IsVector: true, ElementType: var item } && CapabilityType(item, "System.Byte");
            if (!stringOutput && !byteOutput)
            {
                return false;
            }

            if (settings != null)
            {
                settings.ReadOnly = true;
            }

            var buffer = new GuestJsonBuffer();
            using var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = settings?.Indented ?? false, MaxDepth = 64 });
            new GuestJsonWriter(vm, writer, settings?.NamingPolicy).WriteValue(args[0], vm.ResolveType(element, generics));
            writer.Flush();
            var bytes = buffer.Written;
            vm.ChargeBlock(bytes.Length);
            result = stringOutput ? Encoding.UTF8.GetString(bytes) : bytes.ToArray();
            return true;
        }

        private sealed class GuestJsonOptions(TypeReference type, JsonSerializerDefaults defaults) : IFrameworkValue
        {
            public TypeReference Type { get; } = type;
            public bool Indented { get; private set; }
            public bool ReadOnly { get; set; }
            public JsonNamingPolicy? NamingPolicy { get; } = defaults switch
            {
                JsonSerializerDefaults.General => null,
                JsonSerializerDefaults.Web => JsonNamingPolicy.CamelCase,
                _ => throw new ArgumentOutOfRangeException(nameof(defaults))
            };

            public void SetIndented(bool value)
            {
                if (ReadOnly)
                {
                    throw new InvalidOperationException("The JSON options are read-only after first use.");
                }
                Indented = value;
            }
        }

        private sealed class GuestJsonBuffer : IBufferWriter<byte>
        {
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_HOST
            private readonly PortableBufferWriter buffer = new();
#else
            private readonly ArrayBufferWriter<byte> buffer = new();
#endif
            public ReadOnlySpan<byte> Written => buffer.WrittenSpan;

            public void Advance(int count) => buffer.Advance(count);
            public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

            public Memory<byte> GetMemory(int sizeHint = 0)
            {
                int remaining = ManagedVm.MaxBlockBytes - buffer.WrittenCount;
                if (Math.Max(1, sizeHint) > remaining)
                {
                    throw new VmLimitException("Guest JSON exceeds the byte budget.");
                }
                var memory = buffer.GetMemory(sizeHint);
                return memory[..Math.Min(memory.Length, remaining)];
            }
        }

        private sealed partial class GuestJsonWriter : GuestJsonMetadata
        {
            private readonly Utf8JsonWriter writer;
            private readonly JsonNamingPolicy? namingPolicy;
            private readonly HashSet<object> active = new(PortableIdentityComparer.Instance);

            public GuestJsonWriter(ManagedVm vm, Utf8JsonWriter writer, JsonNamingPolicy? namingPolicy) : base(vm)
            {
                this.writer = writer;
                this.namingPolicy = namingPolicy;
            }

            public void WriteValue(object? value, TypeReference? declaredType = null)
            {
                vm.Tick();
                if (value is VmReference address)
                {
                    value = address.Value;
                }
                if (declaredType != null)
                {
                    declaredType = ManagedVm.NullableElement(declaredType) ?? declaredType;
                    if (value != null && declaredType.MetadataType is MetadataType.Boolean or MetadataType.Char)
                    {
                        value = vm.ConvertValue(value, declaredType, GenericContext.Empty);
                    }
                }

                switch (value)
                {
                    case null: writer.WriteNullValue(); return;
                    case bool flag: writer.WriteBooleanValue(flag); return;
                    case string text: writer.WriteStringValue(text); return;
                    case char character: writer.WriteStringValue(character.ToString()); return;
                    case sbyte number: writer.WriteNumberValue(number); return;
                    case byte number: writer.WriteNumberValue(number); return;
                    case short number: writer.WriteNumberValue(number); return;
                    case ushort number: writer.WriteNumberValue(number); return;
                    case int number: writer.WriteNumberValue(number); return;
                    case uint number: writer.WriteNumberValue(number); return;
                    case long number: writer.WriteNumberValue(number); return;
                    case ulong number: writer.WriteNumberValue(number); return;
                    case float number: writer.WriteNumberValue(number); return;
                    case double number: writer.WriteNumberValue(number); return;
                    case decimal number: writer.WriteNumberValue(number); return;
                    case DateTime date: writer.WriteStringValue(date); return;
                    case DateTimeOffset date: writer.WriteStringValue(date); return;
                    case TimeSpan time: writer.WriteStringValue(time.ToString("c", CultureInfo.InvariantCulture)); return;
                    case Guid id: writer.WriteStringValue(id); return;
                    case byte[] bytes: writer.WriteBase64StringValue(bytes); return;
                    case GuestEnum guest: WriteValue(guest.Value); return;
                    case BoundEnumConstant bound: writer.WriteNumberValue(bound.Number); return;
                }

                if (writer.CurrentDepth >= 64 || !active.Add(value))
                {
                    throw new JsonException("Guest JSON contains a cycle or exceeds the maximum depth of 64.");
                }
                try
                {
                    if (!TryComposite(value, declaredType))
                    {
                        throw new NotSupportedException("The supplied value has no supported guest JSON representation.");
                    }
                }
                finally
                {
                    active.Remove(value);
                }
            }

            private partial bool TryComposite(object value, TypeReference? declaredType);
        }
    }
}
