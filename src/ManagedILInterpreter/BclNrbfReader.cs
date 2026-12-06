using System.Formats.Nrbf;
using System.Runtime.Serialization;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private sealed class NrbfReader(ManagedVm vm, ModuleDefinition module)
        {
            private readonly Dictionary<ClassRecord, object> instances = new(ReferenceEqualityComparer.Instance);
            private readonly Queue<(ClassRecord Record, object Instance)> pending = [];
            private readonly Dictionary<(string Assembly, string Name), TypeDefinition> types = [];
            private readonly Dictionary<TypeDefinition, FieldDefinition[]> layouts = [];
            private static readonly PayloadOptions Options = new()
            {
                TypeNameParseOptions = new System.Reflection.Metadata.TypeNameParseOptions { MaxNodes = 16 }
            };
            private int expandedSlots;

            // Many maps may legally refer to the same serialized entries array. Bound the
            // total expanded graph as well as the number of records in the wire message.
            private void ReserveSlots(int count)
            {
                if (count > MaxNrbfRecords * 8 - expandedSlots)
                {
                    throw new VmLimitException("NRBF expanded object graph limit exceeded.");
                }

                expandedSlots += count;
            }

            internal object Read(MemoryStream stream)
            {
                long remaining = stream.Length - stream.Position;
                if (remaining < 0 || remaining > MaxNrbfBytes)
                {
                    throw new VmLimitException("NRBF byte limit exceeded.");
                }

                vm.ChargeBlock((int)remaining);
                var root = NrbfDecoder.Decode(stream, out var records, Options, leaveOpen: true);
                if (records.Count > MaxNrbfRecords)
                {
                    throw new VmLimitException("NRBF record limit exceeded.");
                }

                foreach (var record in records.Values)
                {
                    vm.Tick();
                    if (record.RecordType is SerializationRecordType.BinaryLibrary or SerializationRecordType.BinaryObjectString)
                    {
                        continue;
                    }

                    if (record is ClassRecord c)
                    {
                        if (SystemRecord(c, Comparer4) || SystemRecord(c, Pair4) || SystemRecord(c, Dict4))
                        {
                            continue;
                        }

                        _ = PackageType(c);
                        continue;
                    }
                    if (record is SZArrayRecord<SerializationRecord> array && SystemRecord(array, Pair4 + "[]") &&
                        array.Length <= MaxNrbfRecords)
                    {
                        continue;
                    }

                    throw new SerializationException($"Unsupported NRBF record '{record.RecordType}'.");
                }
                object result = root switch
                {
                    ClassRecord c => Instance(c),
                    PrimitiveTypeRecord<string> text => text.Value,
                    _ => throw new SerializationException("Unsupported NRBF root record.")
                };
                while (pending.TryDequeue(out var item))
                {
                    vm.Tick();
                    if (item.Instance is BclDictionary map)
                    {
                        PopulateMap(item.Record, map);
                    }
                    else
                    {
                        FillGuest(item.Record, (GuestObject)item.Instance);
                    }
                }
                return result;
            }

            private static bool SystemRecord(SerializationRecord record, string name) =>
                record.TypeName.AssemblyName?.FullName == Core4 && record.TypeName.FullName == name;

            private TypeDefinition PackageType(ClassRecord record)
            {
                var key = (record.TypeName.AssemblyName?.FullName ?? "", record.TypeName.FullName);
                if (types.TryGetValue(key, out var known))
                {
                    return known;
                }

                var assembly = vm.Assemblies.Loaded.FirstOrDefault(a => a.Name.FullName == key.Item1);
                var path = key.Item2.Replace('+', '/');
                TypeDefinition? type = null;
                if (assembly != null)
                {
                    foreach (var image in assembly.Modules)
                    {
                        type = LookupModuleType(vm, image, path, ignoreCase: false);
                        if (type != null) break;
                    }
                }
                if (type == null || PackageAssemblies.IsFramework(type.Module.Assembly.Name))
                {
                    throw new SerializationException($"Unrecognized package NRBF type '{record.TypeName.AssemblyQualifiedName}'.");
                }

                layouts[type] = NrbfFields(vm, type);
                types.Add(key, type);
                return type;
            }

            private object Instance(ClassRecord record)
            {
                if (instances.TryGetValue(record, out var known))
                {
                    return known;
                }

                object instance;
                if (SystemRecord(record, Dict4))
                {
                    var text = module.TypeSystem.String;
                    var type = new GenericInstanceType(new TypeReference("System.Collections.Generic", "Dictionary`2",
                        module, module.TypeSystem.CoreLibrary));
                    type.GenericArguments.Add(text); type.GenericArguments.Add(text);
                    instance = new BclDictionary(type, new GuestKeyComparer(vm, text), null);
                }
                else
                {
                    instance = vm.AllocateObject(PackageType(record), false);
                }

                instances.Add(record, instance);
                pending.Enqueue((record, instance));
                return instance;
            }

            private void FillGuest(ClassRecord record, GuestObject guest)
            {
                var fields = layouts[PackageType(record)];
                if (record.MemberNames.Count() != fields.Length)
                {
                    throw new SerializationException("NRBF guest field count mismatch.");
                }

                ReserveSlots(fields.Length);
                foreach (var field in fields)
                {
                    vm.Tick();
                    if (!record.HasMember(field.Name))
                    {
                        throw new SerializationException($"Missing NRBF field '{field.Name}'.");
                    }

                    var type = field.FieldType;
                    if (type.MetadataType is not (MetadataType.String or MetadataType.Int32 or MetadataType.Object) &&
                        !StringMap(type) && (type is TypeSpecification || vm.FindGuestType(type) is not { IsValueType: false }))
                    {
                        throw new SerializationException($"Unsupported NRBF field type '{type.FullName}'.");
                    }

                    var raw = record.GetRawValue(field.Name);
                    var value = raw switch
                    {
                        ClassRecord nested => Instance(nested),
                        null or string or int => raw,
                        _ => throw new SerializationException($"Unsupported NRBF field '{field.Name}'.")
                    };
                    if (value == null ? type.IsValueType : !vm.IsInstance(value, type, GenericContext.Empty))
                    {
                        throw new SerializationException($"Invalid value for NRBF field '{field.Name}'.");
                    }

                    guest.Fields[ManagedVm.StorageField(field)] = value;
                }
            }

            private void PopulateMap(ClassRecord record, BclDictionary map)
            {
                int size = record.GetInt32("HashSize");
                if (size < 0 || record.MemberNames.Count() != (size == 0 ? 3 : 4) ||
                    record.GetClassRecord("Comparer") is not { } comparer || !SystemRecord(comparer, Comparer4) || comparer.MemberNames.Any())
                {
                    throw new SerializationException("Unsupported NRBF dictionary layout or comparer.");
                }

                map.Version = record.GetInt32("Version");
                if (size == 0)
                {
                    return;
                }

                if (record.GetArrayRecord("KeyValuePairs") is not SZArrayRecord<SerializationRecord> pairs ||
                                !SystemRecord(pairs, Pair4 + "[]") || pairs.Length > MaxNrbfRecords || pairs.Length > size)
                {
                    throw new SerializationException("Invalid NRBF dictionary entries.");
                }

                ReserveSlots(pairs.Length);
                foreach (var item in pairs.GetArray(allowNulls: false))
                {
                    vm.Tick();
                    if (item is not ClassRecord pair || !SystemRecord(pair, Pair4) || pair.MemberNames.Count() != 2 ||
                        pair.GetString("key") is not { } key || !map.Items.TryAdd(key, pair.GetString("value")))
                    {
                        throw new SerializationException("Invalid NRBF string key/value pair.");
                    }
                }
            }
        }
    }
}
