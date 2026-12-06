using System.Text.Json;
using System.Text.Json.Serialization;
using Mono.Cecil;

namespace ManagedILInterpreter;

internal static partial class ManagedBcl
{
    private sealed class GuestJsonReader(ManagedVm runtime, GuestJsonOptions? options) : GuestJsonMetadata(runtime)
    {
        private readonly Dictionary<string, Dictionary<string, (MethodReference Setter, TypeReference Type)>> contracts = [];
        private static readonly JsonScalarContext WebScalars = new(new JsonSerializerOptions(JsonSerializerDefaults.Web));

        public object? Read(JsonElement node, TypeReference type, string path)
        {
            vm.Tick();
            var underlying = ManagedVm.NullableElement(type);
            if (node.ValueKind == JsonValueKind.Null && (!type.IsValueType || underlying != null)) return null;
            type = underlying ?? type;
            if (PackageAssemblies.IsFramework(PackageAssemblies.Scope(type)))
            {
                var context = options?.NamingPolicy == null ? JsonScalarContext.Default : WebScalars;
                var scalar = type.FullName switch
                {
                    "System.String" => typeof(string), "System.Boolean" => typeof(bool),
                    "System.Int32" => typeof(int), "System.Int64" => typeof(long),
                    "System.Int16" => typeof(short), "System.SByte" => typeof(sbyte),
                    "System.UInt32" => typeof(uint), "System.UInt64" => typeof(ulong),
                    "System.UInt16" => typeof(ushort), "System.Byte" => typeof(byte),
                    "System.Double" => typeof(double), "System.Single" => typeof(float),
                    "System.Decimal" => typeof(decimal), _ => null
                };
                if (scalar != null)
                {
                    try { return node.Deserialize(context.GetTypeInfo(scalar)!); }
                    catch (JsonException) { throw WrongType(type, path); }
                }
            }

            if (type is ArrayType { IsVector: true } array)
            {
                Require(JsonValueKind.Array);
                var items = vm.NewArray(array.ElementType, GenericContext.Empty, node.GetArrayLength());
                int index = 0;
                foreach (var item in node.EnumerateArray())
                {
                    items.SetValue(Read(item, array.ElementType, $"{path}[{index}]"), index);
                    index++;
                }
                return items;
            }
            if (type is GenericInstanceType generic && PackageAssemblies.IsFramework(PackageAssemblies.Scope(type)))
            {
                var element = generic.GenericArguments[0];
                if (OpenName(type) == ListName)
                {
                    Require(JsonValueKind.Array);
                    CheckLength(node.GetArrayLength());
                    var list = new BclList(type);
                    foreach (var item in node.EnumerateArray())
                        list.Items.Add(Read(item, element, $"{path}[{list.Items.Count}]"));
                    return list;
                }
                if (OpenName(type) == DictionaryName && CapabilityType(element, "System.String"))
                {
                    Require(JsonValueKind.Object);
                    var map = new BclDictionary(type, new GuestKeyComparer(vm, element), null);
                    foreach (var property in node.EnumerateObject())
                    {
                        var key = property.Name;
                        if (!map.Items.ContainsKey(key)) CheckLength(map.Items.Count + 1);
                        map.Items[key] = Read(property.Value, generic.GenericArguments[1], PropertyPath(path, key));
                    }
                    return map;
                }
            }

            if (vm.FindGuestType(type) is not { IsClass: true, IsAbstract: false, IsValueType: false } definition ||
                definition.Methods.FirstOrDefault(m => m.IsPublic && m.IsConstructor && !m.IsStatic && !m.HasParameters) is not { } ctor)
                throw new NotSupportedException($"Guest JSON requires a concrete class with a public parameterless constructor: {type.FullName}.");
            Require(JsonValueKind.Object);
            var setters = Setters(type, definition);
            var instance = vm.NewObject(MemberSite(ctor, type), GenericContext.Empty, []);
            foreach (var property in node.EnumerateObject())
            {
                vm.Tick();
                if (setters.TryGetValue(property.Name, out var member))
                    vm.Call(member.Setter, GenericContext.Empty, instance, [Read(property.Value, member.Type, PropertyPath(path, property.Name))], virtualCall: true);
            }
            return instance;

            void Require(JsonValueKind kind)
            {
                if (node.ValueKind != kind) throw WrongType(type, path);
            }
        }

        private Dictionary<string, (MethodReference Setter, TypeReference Type)> Setters(TypeReference type, TypeDefinition definition)
        {
            string key = ManagedVm.TypeKey(type);
            if (contracts.TryGetValue(key, out var setters)) return setters;
            setters = new(options?.NamingPolicy == null ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
            foreach (var (owner, model) in JsonTypeHierarchy(type, definition))
            {
                foreach (var attribute in model.CustomAttributes)
                    if (JsonAttributeName(attribute) is "JsonConverterAttribute" or "JsonDerivedTypeAttribute" or "JsonPolymorphicAttribute")
                        throw UnsupportedJsonMetadata(attribute);
                foreach (var property in model.Properties)
                {
                    vm.Tick();
                    if (property.HasParameters || property.SetMethod is not { IsPublic: true, IsStatic: false } setter) continue;
                    var name = ReadJsonPropertyMetadata(property, out _, out var ignore) ?? options?.NamingPolicy?.ConvertName(property.Name) ?? property.Name;
                    if (ignore == JsonIgnoreCondition.Always) continue;
                    if (setters.TryGetValue(name, out var previous))
                    {
                        if (previous.Setter.Name == setter.Name && !Matches(previous.Setter.DeclaringType, owner)) continue;
                        throw new InvalidOperationException($"The JSON property name '{type.FullName}.{name}' collides with another property.");
                    }
                    setters.Add(name, (MemberSite(setter, owner), vm.ResolveType(property.PropertyType, GenericContext.For(owner))));
                }
            }
            contracts.Add(key, setters);
            return setters;
        }

        private static JsonException WrongType(TypeReference type, string path) =>
            new($"The JSON value could not be converted to {type.FullName}.", path, null, null);

        private static string PropertyPath(string path, string name) =>
            name.AsSpan().IndexOfAny(". '/\"[]()\\\t\r\n\f\b") >= 0 ? $"{path}['{name}']" : $"{path}.{name}";
    }
}

[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(short))]
[JsonSerializable(typeof(sbyte))]
[JsonSerializable(typeof(uint))]
[JsonSerializable(typeof(ulong))]
[JsonSerializable(typeof(ushort))]
[JsonSerializable(typeof(byte))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(float))]
[JsonSerializable(typeof(decimal))]
internal partial class JsonScalarContext : JsonSerializerContext;
