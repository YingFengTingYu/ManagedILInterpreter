using System.Runtime.CompilerServices;
using Mono.Cecil;

namespace ManagedILInterpreter;

internal sealed partial class CoreClr11Bindings
{
    // ValueType.GetHashCode consumes an offset returned by its private QCall.
    // The VM represents boxed fields as typed slots. This offset selects a slot
    // only within that stock method, without exposing the box as native bytes.
    private const int HashFieldOffset = 1;
    private sealed record HashField(object Value);
    private readonly ConditionalWeakTable<GuestObject, HashField> valueHashFields = new();

    private object ValueHashStrategy(MethodDefinition method, object?[] args)
    {
        ((VmReference)args[2]!).Value = 0u;
        ((VmReference)args[3]!).Value = 0u;
        ((VmReference)args[4]!).Value = (nint)0;
        var target = ((VmReference)Field(args[1], "_ptr")!).Value;
        if (target is not GuestObject { IsStruct: true } boxed ||
            Vm.FindGuestType(boxed.Type) is not { } definition)
            return Vm.ConvertValue(0, method.ReturnType, GenericContext.Empty)!;
        if (args[0] is not VmPointer { Owner: TypeReference type, Offset: 0 } ||
            ManagedVm.TypeKey(type) != ManagedVm.TypeKey(boxed.Type))
            throw new VmFaultException("Invalid method table for the value hash.");

        valueHashFields.Remove(boxed);
        var generic = GenericContext.For(boxed.Type);
        foreach (var field in definition.Fields)
        {
            if (field.IsStatic) continue;
            Vm.Tick();
            var fieldType = Vm.ResolveType(field.FieldType, generic);
            if (fieldType is PointerType or FunctionPointerType or ByReferenceType) continue;
            var site = new FieldReference(field.Name, field.FieldType, boxed.Type);
            var value = Vm.ReadField(site, GenericContext.Empty, boxed);
            if (fieldType.IsValueType) value = Vm.Box(value, fieldType);
            if (value == null) continue;

            valueHashFields.Add(boxed, new(value));
            ((VmReference)args[2]!).Value = (uint)HashFieldOffset;
            // The managed ReferenceField arm invokes the selected field's
            // virtual GetHashCode. Value fields are boxed in guest storage.
            return Vm.ConvertValue(1, method.ReturnType, GenericContext.Empty)!;
        }
        return Vm.ConvertValue(0, method.ReturnType, GenericContext.Empty)!;
    }

    private VmReference? HashFieldAddress(object? source, long offset, TypeReference view)
    {
        if (offset != HashFieldOffset || view.MetadataType != MetadataType.Byte ||
            source is not OpaqueByteRef { Source.Value: GuestObject boxed } ||
            IlMachine.CallerMethod(Vm, 0) is not { } caller ||
            !Vm.Assemblies.IsFrameworkImage(caller.Module) ||
            BindingSignature(caller) != "System.Int32 System.ValueType::GetHashCode()" ||
            !valueHashFields.TryGetValue(boxed, out var field))
            return null;

        valueHashFields.Remove(boxed);
        var slot = new VmReference(() => field.Value, _ => throw new VmFaultException("Read-only value hash field."),
            caller.Module.TypeSystem.Object, field, readOnly: true);
        return new OpaqueByteRef(slot, view);
    }
}
