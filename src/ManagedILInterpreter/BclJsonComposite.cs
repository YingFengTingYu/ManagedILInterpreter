using System.Text.Json.Serialization;
using Mono.Cecil;
using BlobReader = System.Reflection.Metadata.BlobReader;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private sealed partial class GuestJsonWriter
        {
            private readonly Dictionary<string, JsonMember[]> jsonMembers = new(StringComparer.Ordinal);

            private sealed record JsonMember(string Name, string ClrName, TypeReference Owner, TypeReference Type,
                MethodReference Getter, int Order, JsonIgnoreCondition Ignore);

            private partial bool TryComposite(object value, TypeReference? declaredType)
            {
                switch (value)
                {
                    case Array array when PortableHostCollections.IsSzArray(array.GetType()):
                        var arrayElement = vm.ArrayElementType(array) ?? (declaredType as ArrayType)?.ElementType;
                        WriteItems(array.Cast<object?>(), CollectionElement(declaredType) ?? arrayElement);
                        return true;
                    case BclList { Type: GenericInstanceType listType } list:
                        WriteItems(list.Items, CollectionElement(declaredType) ?? listType.GenericArguments[0]);
                        return true;
                    case BclDictionary dictionary:
                        return TryWriteDictionary(dictionary, declaredType);
                    case ReadOnlyView view:
                        var enumerable = MakeContract(view.Element, "System.Collections.Generic", "IEnumerable`1");
                        WriteItems(new GuestEnumerable(vm, enumerable, view.Element, view), CollectionElement(declaredType) ?? view.Element);
                        return true;
                    case GuestObject guest:
                        var contract = declaredType is null || declaredType.MetadataType == MetadataType.Object ? guest.Type : declaredType;
                        return TryWriteGuestObject(guest, contract);
                    default:
                        if (value.GetType() != typeof(object))
                        {
                            return false;
                        }

                        writer.WriteStartObject();
                        writer.WriteEndObject();
                        return true;
                }
            }

            private void WriteItems(IEnumerable<object?> items, TypeReference? element)
            {
                writer.WriteStartArray();
                foreach (var item in items)
                {
                    WriteValue(item, element);
                }
                writer.WriteEndArray();
            }

            private bool TryWriteDictionary(BclDictionary dictionary, TypeReference? declaredType)
            {
                var contract = declaredType is null || declaredType.MetadataType == MetadataType.Object ? dictionary.Type : declaredType;
                if (contract is not GenericInstanceType { GenericArguments.Count: 2 } generic ||
                    !PackageAssemblies.IsFramework(PackageAssemblies.Scope(generic)) ||
                    OpenName(generic) is not (DictionaryName or GenericDictionaryInterface or ReadOnlyDictionaryInterface) ||
                    !CapabilityType(generic.GenericArguments[0], "System.String"))
                {
                    return false;
                }

                writer.WriteStartObject();
                foreach (var (key, value) in dictionary.Items)
                {
                    writer.WritePropertyName((string)key);
                    WriteValue(value, generic.GenericArguments[1]);
                }
                writer.WriteEndObject();
                return true;
            }

            private TypeReference? CollectionElement(TypeReference? declaredType)
            {
                if (declaredType == null || declaredType.MetadataType == MetadataType.Object)
                {
                    return null;
                }
                if (declaredType is ArrayType array)
                {
                    return array.ElementType;
                }
                if (CapabilityType(declaredType, UntypedEnumerableInterface, "System.Collections") ||
                    CapabilityType(declaredType, UntypedCollectionInterface, "System.Collections") ||
                    CapabilityType(declaredType, UntypedListInterface, "System.Collections"))
                {
                    return declaredType.Module.TypeSystem.Object;
                }
                if (declaredType is GenericInstanceType { GenericArguments.Count: 1 } generic &&
                    PackageAssemblies.IsFramework(PackageAssemblies.Scope(generic)) && OpenName(generic) is
                        ListName or GenericListInterface or ReadOnlyListInterface or ReadOnlyViewName or EnumerableName or
                        "System.Collections.Generic.ICollection`1" or "System.Collections.Generic.IReadOnlyCollection`1")
                {
                    return generic.GenericArguments[0];
                }
                return null;
            }

            private bool TryWriteGuestObject(GuestObject value, TypeReference contract)
            {
                if (vm.FindGuestType(contract) is not { } definition)
                {
                    return false;
                }

                string key = ManagedVm.TypeKey(contract);
                if (!jsonMembers.TryGetValue(key, out var properties))
                {
                    properties = GetJsonMembers(contract, definition);
                    CheckLength(jsonMembers.Count + 1);
                    jsonMembers.Add(key, properties);
                }

                writer.WriteStartObject();
                foreach (var member in properties)
                {
                    vm.Tick();
                    var propertyValue = vm.Call(member.Getter, GenericContext.Empty, value, [], virtualCall: true);
                    if (propertyValue == null && member.Ignore == JsonIgnoreCondition.WhenWritingNull)
                    {
                        continue;
                    }

                    writer.WritePropertyName(member.Name);
                    WriteValue(propertyValue, member.Type);
                }
                writer.WriteEndObject();
                return true;
            }

            private JsonMember[] GetJsonMembers(TypeReference contract, TypeDefinition definition)
            {
                var properties = new Dictionary<string, JsonMember>(StringComparer.Ordinal);
                var ignoredVirtual = new HashSet<(string Name, string Type)>();
                foreach (var (owner, model) in JsonTypeHierarchy(contract, definition))
                {
                    vm.Tick();
                    foreach (var attribute in model.CustomAttributes)
                    {
                        if (JsonAttributeName(attribute) is "JsonConverterAttribute" or "JsonDerivedTypeAttribute" or "JsonPolymorphicAttribute")
                        {
                            throw UnsupportedJsonMetadata(attribute);
                        }
                    }
                    foreach (var field in model.Fields)
                    {
                        vm.Tick();
                        foreach (var attribute in field.CustomAttributes)
                        {
                            if (JsonAttributeName(attribute) is "JsonIncludeAttribute" or "JsonExtensionDataAttribute")
                            {
                                throw UnsupportedJsonMetadata(attribute);
                            }
                        }
                    }

                    var context = GenericContext.For(owner);
                    foreach (var property in model.Properties)
                    {
                        vm.Tick();
                        if (property.Parameters.Count != 0 || property.GetMethod?.IsStatic == true || property.SetMethod?.IsStatic == true)
                        {
                            continue;
                        }

                        var attributeName = ReadJsonPropertyMetadata(property, out int order, out var ignore);
                        if (property.GetMethod is not { IsPublic: true } getter)
                        {
                            continue;
                        }

                        var propertyType = vm.ResolveType(property.PropertyType, context);
                        var slot = (property.Name, ManagedVm.TypeKey(propertyType));
                        if (ignore == JsonIgnoreCondition.Always || getter.IsVirtual && ignoredVirtual.Contains(slot))
                        {
                            if (getter.IsVirtual)
                            {
                                ignoredVirtual.Add(slot);
                            }
                            continue;
                        }
                        if (propertyType is ByReferenceType or PointerType or FunctionPointerType)
                        {
                            throw new InvalidOperationException($"The JSON property '{property.Name}' has an unsupported type.");
                        }
                        if (ignore == JsonIgnoreCondition.WhenWritingNull && propertyType.IsValueType && ManagedVm.NullableElement(propertyType) == null)
                        {
                            throw new InvalidOperationException($"The JSON property '{property.Name}' cannot use WhenWritingNull.");
                        }

                        string name = attributeName ?? namingPolicy?.ConvertName(property.Name) ?? property.Name;
                        CheckLength(name.Length);
                        var member = new JsonMember(name, property.Name, owner, propertyType, MemberSite(getter, owner), order, ignore);
                        if (properties.TryGetValue(name, out var previous))
                        {
                            if (previous.ClrName != member.ClrName || Matches(previous.Owner, owner) || !vm.IsGuestAssignable(previous.Owner, owner))
                            {
                                throw new InvalidOperationException($"The JSON property name '{contract.FullName}.{name}' collides with another property.");
                            }
                            continue;
                        }

                        CheckLength(properties.Count + 1);
                        properties.Add(name, member);
                    }
                }
                return properties.Values.OrderBy(member => member.Order).ToArray();
            }

        }

        private abstract class GuestJsonMetadata(ManagedVm runtime)
        {
            protected readonly ManagedVm vm = runtime;
            protected IEnumerable<(TypeReference Owner, TypeDefinition Definition)> JsonTypeHierarchy(TypeReference contract, TypeDefinition model)
            {
                yield return (contract, model);
                if (model.IsInterface)
                {
                    foreach (var parent in vm.ReflectedInterfaces(contract))
                    {
                        if (vm.FindGuestType(parent) is { } inherited)
                        {
                            yield return (parent, inherited);
                        }
                    }
                    yield break;
                }

                int depth = 0;
                while (model.BaseType is { } baseType)
                {
                    vm.Tick();
                    contract = vm.ResolveType(baseType, GenericContext.For(contract));
                    if (vm.FindGuestType(contract) is not { } inherited)
                    {
                        yield break;
                    }
                    if (++depth >= 256)
                    {
                        throw new VmFaultException("Mod JSON type hierarchy is too large.");
                    }
                    model = inherited;
                    yield return (contract, model);
                }
            }

            protected string? ReadJsonPropertyMetadata(PropertyDefinition property, out int order, out JsonIgnoreCondition ignore)
            {
                string? name = null;
                order = 0;
                ignore = JsonIgnoreCondition.Never;
                foreach (var attribute in property.CustomAttributes)
                {
                    switch (JsonAttributeName(attribute))
                    {
                        case "JsonPropertyNameAttribute":
                            name = (string?)attribute.ConstructorArguments[0].Value ??
                                throw new InvalidOperationException($"The JSON property '{property.Name}' has a null name.");
                            break;
                        case "JsonPropertyOrderAttribute":
                            order = (int)attribute.ConstructorArguments[0].Value;
                            break;
                        case "JsonIgnoreAttribute":
                            ignore = ReadJsonIgnoreCondition(attribute);
                            if (ignore is not (JsonIgnoreCondition.Always or JsonIgnoreCondition.Never or JsonIgnoreCondition.WhenWritingNull))
                            {
                                throw UnsupportedJsonMetadata(attribute);
                            }
                            break;
                        case "JsonConverterAttribute" or "JsonExtensionDataAttribute" or "JsonNumberHandlingAttribute":
                        case "JsonIncludeAttribute" when property.GetMethod?.IsPublic != true:
                            throw UnsupportedJsonMetadata(attribute);
                    }
                }
                return name;
            }

            private static unsafe JsonIgnoreCondition ReadJsonIgnoreCondition(CustomAttribute attribute)
            {
                // Resolve the known enum signature from metadata without loading System.Text.Json for Cecil.
                const string enumName = "System.Text.Json.Serialization.JsonIgnoreCondition";
                var blob = attribute.GetBlob();
                fixed (byte* start = blob)
                {
                    var reader = new BlobReader(start, blob.Length);
                    if (reader.ReadUInt16() == 1)
                    {
                        int namedArguments = reader.ReadUInt16();
                        if (namedArguments == 0 && reader.RemainingBytes == 0)
                        {
                            return JsonIgnoreCondition.Always;
                        }
                        if (namedArguments == 1 && reader.ReadByte() == 0x54 && reader.ReadByte() == 0x55)
                        {
                            var type = reader.ReadSerializedString();
                            if ((type == enumName || type?.StartsWith(enumName + ",", StringComparison.Ordinal) == true) &&
                                reader.ReadSerializedString() == "Condition" && reader.RemainingBytes == sizeof(int))
                            {
                                return (JsonIgnoreCondition)reader.ReadInt32();
                            }
                        }
                    }
                }
                throw new BadImageFormatException("Invalid JsonIgnoreAttribute metadata.");
            }

            protected string? JsonAttributeName(CustomAttribute attribute)
            {
                vm.Tick();
                var type = attribute.AttributeType;
                return type.Namespace == "System.Text.Json.Serialization" && CapabilityType(type, type.FullName, "System.Text.Json")
                    ? type.Name : null;
            }

            protected static NotSupportedException UnsupportedJsonMetadata(CustomAttribute attribute) =>
                new($"JSON metadata '{attribute.AttributeType.FullName}' is not supported for mod serialization.");
        }
    }
}
