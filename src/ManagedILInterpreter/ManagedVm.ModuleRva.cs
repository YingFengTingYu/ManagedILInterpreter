using Mono.Cecil;
using System.Runtime.CompilerServices;

namespace ManagedILInterpreter
{
    internal partial class ManagedVm
    {
        private readonly ConditionalWeakTable<ModuleDefinition, Dictionary<int, VmMemoryBlock>> moduleRvaStorage = new();

        private static bool IsModuleRvaField(FieldDefinition field) =>
            field.IsStatic && ManagedBcl.IsModuleGlobalType(field.DeclaringType) && field.RVA != 0;

        private VmPointer ModuleRvaPointer(FieldDefinition field)
        {
            var initial = field.InitialValue;
            var type = ResolveType(field.FieldType, GenericContext.Empty);
            if (initial.Length < MemorySize(type))
            {
                throw new BadImageFormatException($"The RVA data for '{field.FullName}' is truncated.");
            }

            var storage = moduleRvaStorage.GetOrCreateValue(field.Module);
            if (!storage.TryGetValue(field.RVA, out var block))
            {
                // Identical RVAs identify the same bytes even when several FieldDef signatures use them.
                foreach (var alias in field.DeclaringType.Fields)
                {
                    Tick();
                    if (alias.IsStatic && alias.RVA == field.RVA && alias.InitialValue.Length > initial.Length)
                    {
                        initial = alias.InitialValue;
                    }
                }
                ChargeBlock(initial.Length);
                block = new VmMemoryBlock(initial.Length, "The guest RVA storage is no longer available.");
                block.Pointer.Access(initial, true);
                storage.Add(field.RVA, block);
            }

            return block.Pointer with { Length = field.InitialValue.Length };
        }

        private static VmPointer ReadOnlyRvaPointer(VmPointer pointer) => pointer with
        {
            Transfer = (offset, bytes, write) =>
            {
                if (write) throw new VmFaultException("The RVA field is read-only.");
                pointer.Transfer(offset, bytes, false);
            }
        };

        private VmReference ModuleRvaReference(FieldDefinition field, TypeReference owner, MethodDefinition? caller = null)
        {
            Initialize(owner);
            var type = ResolveType(field.FieldType, GenericContext.Empty);
            var pointer = ModuleRvaPointer(field);
            bool readOnly = field.IsInitOnly && !(caller is { IsConstructor: true, IsStatic: true } && caller.DeclaringType == field.DeclaringType);
            return MemoryAddress(readOnly ? ReadOnlyRvaPointer(pointer) : pointer, type, readOnly);
        }

        internal VmReference? RvaFieldAddress(TypeReference owner, FieldReference field, MethodDefinition caller)
        {
            if (FindGuestType(owner) is not { } definition) return null;
            if (ManagedBcl.IsModuleGlobalType(definition))
            {
                var slot = Field(field, owner).Field;
                return IsModuleRvaField(slot) ? ModuleRvaReference(slot, owner, caller) : null;
            }
            return definition.Fields.FirstOrDefault(f => f.Name == field.Name && f.RVA != 0) is { } data
                ? MemoryAddress(MetadataPointer(data.InitialValue), ResolveType(field.FieldType, GenericContext.For(owner))) : null;
        }

        internal VmPointer RvaFieldView(FieldDefinition field) => IsModuleRvaField(field)
            ? ReadOnlyRvaPointer(ModuleRvaPointer(field)) : MetadataPointer(field.InitialValue);

        internal byte[] RvaFieldData(FieldDefinition field)
        {
            if (!IsModuleRvaField(field)) return field.InitialValue;
            var pointer = ModuleRvaPointer(field);
            ChargeBlock(pointer.Length);
            var data = new byte[pointer.Length];
            pointer.Access(data, false);
            return data;
        }
    }

    internal static partial class ManagedBcl
    {
        private static FieldDefinition? RvaFieldFromHandle(ManagedVm vm, object? handle)
        {
            var field = handle switch
            {
                FieldReference reference => reference,
                GuestFieldHandle { Field.Metadata: var definition } => definition,
                _ => null
            };
            // Only a guest-defined RVA field is eligible. Cecil's default resolver could read outside the package.
            return field == null ? null : vm.FindGuestType(field.DeclaringType)?.Fields.FirstOrDefault(f =>
                f.IsStatic && f.Name == field.Name && f.RVA != 0 && Matches(f.FieldType, field.FieldType));
        }
    }
}
