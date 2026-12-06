using System.Runtime.Serialization;
using System.Text;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        // MS-NRBF 2.1 and 2.4. All references are relative to this message.
        private enum NrbfTag : byte
        {
            Header = 0, ClassWithId = 1, SystemClass = 4, Class = 5, String = 6, Array = 7,
            Reference = 9, Null = 10, End = 11, Library = 12
        }

        private enum MemberKind : byte { Primitive, String, Object, SystemClass, Class }
        private sealed record NrbfMember(string Name, MemberKind Kind, string? WireType = null, int Library = 0);

        private sealed class NrbfWriter(ManagedVm vm, MemoryStream stream)
        {
            private readonly BinaryWriter writer = new(stream, Encoding.UTF8, leaveOpen: true);
            private readonly Dictionary<object, int> ids = new(ReferenceEqualityComparer.Instance);
            private readonly Dictionary<string, int> libraries = new(StringComparer.Ordinal);
            private readonly Dictionary<(string Name, int Library, int Members), int> metadata = [];
            private readonly Dictionary<TypeDefinition, FieldDefinition[]> fields = [];
            private readonly Queue<object> pending = [];
            private readonly object comparer = new();
            private int nextId;
            private sealed record Pairs(BclDictionary Map);

            internal void Write(object root)
            {
                Tag(NrbfTag.Header);
                writer.Write(1); writer.Write(-1); writer.Write(1); writer.Write(0);
                if (root is string)
                {
                    Value(root);
                }
                else
                {
                    ids.Add(root, Id());
                    pending.Enqueue(root);
                }
                while (pending.TryDequeue(out var item))
                {
                    vm.Tick();
                    int id = ids[item];
                    switch (item)
                    {
                        case GuestObject guest: WriteGuest(guest, id); break;
                        case BclDictionary map: WriteMap(map, id); break;
                        case Pairs pairs: WritePairs(pairs.Map, id); break;
                        default:
                            if (!ReferenceEquals(item, comparer))
                            {
                                throw new SerializationException("Unsupported NRBF object.");
                            }

                            Class(id, Comparer4, 0, []);
                            break;
                    }
                }
                Tag(NrbfTag.End);
                vm.ChargeBlock(checked((int)stream.Length));
            }

            private int Id() => ++nextId <= MaxNrbfRecords ? nextId : throw new VmLimitException("NRBF record limit exceeded.");
            private void Tag(NrbfTag tag)
            {
                if (stream.Position >= MaxNrbfBytes)
                {
                    throw new VmLimitException("NRBF byte limit exceeded.");
                }

                writer.Write((byte)tag);
            }

            private void Text(string value)
            {
                if (value.Length > MaxNrbfBytes || stream.Position + Encoding.UTF8.GetByteCount(value) + 5 > MaxNrbfBytes)
                {
                    throw new VmLimitException("NRBF byte limit exceeded.");
                }

                writer.Write(value);
            }

            private int Library(TypeDefinition type)
            {
                var name = type.Module.Assembly.Name.FullName;
                if (libraries.TryGetValue(name, out int known))
                {
                    return known;
                }

                int id = Id();
                libraries.Add(name, id);
                Tag(NrbfTag.Library); writer.Write(id); Text(name);
                return id;
            }

            private void Value(object? value)
            {
                vm.Tick();
                if (value == null) { Tag(NrbfTag.Null); return; }
                if (ids.TryGetValue(value, out int known)) { Tag(NrbfTag.Reference); writer.Write(known); return; }
                int id = Id();
                ids.Add(value, id);
                if (value is string text)
                {
                    Tag(NrbfTag.String); writer.Write(id); Text(text);
                }
                else
                {
                    Tag(NrbfTag.Reference); writer.Write(id);
                    pending.Enqueue(value);
                }
            }

            private void Class(int id, string name, int lib, NrbfMember[] members)
            {
                if (metadata.TryGetValue((name, lib, members.Length), out int previous))
                {
                    Tag(NrbfTag.ClassWithId); writer.Write(id); writer.Write(previous);
                    return;
                }
                metadata.Add((name, lib, members.Length), id);
                Tag(lib == 0 ? NrbfTag.SystemClass : NrbfTag.Class);
                writer.Write(id); Text(name); writer.Write(members.Length);
                foreach (var member in members)
                {
                    Text(member.Name);
                }

                foreach (var member in members)
                {
                    writer.Write((byte)member.Kind);
                }

                foreach (var member in members)
                {
                    if (member.Kind == MemberKind.Primitive)
                    {
                        writer.Write((byte)8); // Int32
                    }

                    if (member.WireType != null)
                    {
                        Text(member.WireType);
                    }

                    if (member.Kind == MemberKind.Class)
                    {
                        writer.Write(member.Library);
                    }
                }
                if (lib != 0)
                {
                    writer.Write(lib);
                }
            }

            private NrbfMember Describe(FieldDefinition field)
            {
                var type = field.FieldType;
                if (type.MetadataType == MetadataType.String)
                {
                    return new(field.Name, MemberKind.String);
                }

                if (type.MetadataType == MetadataType.Int32)
                {
                    return new(field.Name, MemberKind.Primitive);
                }

                if (type.MetadataType == MetadataType.Object)
                {
                    return new(field.Name, MemberKind.Object);
                }

                if (StringMap(type))
                {
                    return new(field.Name, MemberKind.SystemClass, Dict4);
                }

                if (type is not TypeSpecification && vm.FindGuestType(type) is { IsValueType: false } guest)
                {
                    return new(field.Name, MemberKind.Class, guest.FullName.Replace('/', '+'), Library(guest));
                }

                throw new SerializationException($"Unsupported NRBF field type '{type.FullName}'.");
            }

            private void WriteGuest(GuestObject guest, int id)
            {
                var type = vm.FindGuestType(guest.Type) ?? throw new SerializationException("Invalid guest type.");
                if (!fields.TryGetValue(type, out var layout))
                {
                    fields[type] = layout = NrbfFields(vm, type);
                }

                var members = Array.ConvertAll(layout, Describe);
                Class(id, type.FullName.Replace('/', '+'), Library(type), members);
                for (int i = 0; i < layout.Length; i++)
                {
                    vm.Tick();
                    var value = vm.ReadField(layout[i], GenericContext.Empty, guest);
                    if (members[i].Kind == MemberKind.Primitive)
                    {
                        writer.Write((int)value!);
                    }
                    else
                    {
                        Value(value);
                    }
                }
            }

            private void WriteMap(BclDictionary map, int id)
            {
                if (!StringMap(map.Type) || map.Comparer is not (null or DefaultKeyComparer))
                {
                    throw new SerializationException("NRBF requires a string dictionary with its default comparer.");
                }

                if (map.Items.Count > MaxNrbfRecords)
                {
                    throw new VmLimitException("NRBF dictionary exceeds the entry limit.");
                }

                var members = new List<NrbfMember> { new("Version", MemberKind.Primitive),
                new("Comparer", MemberKind.SystemClass, Comparer4), new("HashSize", MemberKind.Primitive) };
                if (map.Items.Count != 0)
                {
                    members.Add(new("KeyValuePairs", MemberKind.SystemClass, Pair4 + "[]"));
                }

                Class(id, Dict4, 0, members.ToArray());
                writer.Write(map.Version);
                Value(comparer);
                writer.Write(map.Items.Count);
                if (map.Items.Count != 0)
                {
                    Value(new Pairs(map));
                }
            }

            private void WritePairs(BclDictionary map, int id)
            {
                Tag(NrbfTag.Array); writer.Write(id);
                writer.Write((byte)0); writer.Write(1); writer.Write(map.Items.Count); // Single, rank 1
                writer.Write((byte)MemberKind.SystemClass); Text(Pair4);
                NrbfMember[] members = [new("key", MemberKind.String), new("value", MemberKind.String)];
                foreach (var pair in map.Items)
                {
                    Class(-Id(), Pair4, 0, members); // Embedded value type records use negative IDs.
                    Value((string)pair.Key); Value((string?)pair.Value);
                }
            }
        }
    }
}
