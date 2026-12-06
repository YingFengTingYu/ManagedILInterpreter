using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal readonly record struct ImportField(Type Type, int Offset);

    internal partial class ManagedVm
    {
        internal void ValidateImportLayout(MethodDefinition method, TypeReference type, int expectedSize,
            IReadOnlyDictionary<string, ImportField> fields)
        {
            var definition = FindGuestType(type);
            if (definition is not { IsValueType: true, IsEnum: false, IsAutoLayout: false, HasGenericParameters: false } ||
                definition.PackingSize is not (-1 or 0 or 1 or 2 or 4 or 8 or 16 or 32 or 64 or 128) ||
                definition.CustomAttributes.Any(a => a.AttributeType.FullName is
                    "System.Runtime.CompilerServices.InlineArrayAttribute" or "System.Runtime.CompilerServices.IsByRefLikeAttribute"))
            {
                throw InvalidLayout();
            }

            // Reject references, native integers, marshal directives and nested structures before
            // asking the VM for offsets. The enclosing type and assembly also participated in lookup.
            var members = definition.Fields.Where(f => !f.IsStatic).ToArray();
            if (members.Length != fields.Count)
            {
                throw InvalidLayout();
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in members)
            {
                if (!seen.Add(field.Name) || !fields.TryGetValue(field.Name, out var registered) || field.HasMarshalInfo ||
                    field.FieldType is TypeSpecification || !field.FieldType.IsPrimitive || !ManagedBcl.ScalarPlatformType(field.FieldType) ||
                    field.FieldType.FullName != registered.Type.FullName)
                {
                    throw InvalidLayout();
                }
            }

            var (size, offsets) = MemoryLayout(type);
            if (size != expectedSize || offsets.Any(f => fields[f.Field.Name].Offset != f.Offset))
            {
                throw InvalidLayout();
            }

            VmFaultException InvalidLayout() =>
                new($"Registered import ABI layout mismatch for '{type.FullName}' in '{method.FullName}'.");
        }
    }
}
