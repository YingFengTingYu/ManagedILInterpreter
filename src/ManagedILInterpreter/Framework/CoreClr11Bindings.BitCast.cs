using Mono.Cecil;

namespace ManagedILInterpreter;

internal sealed partial class CoreClr11Bindings
{
    private VmReference? ReferenceWrapperView(VmReference slot, TypeReference from, TypeReference to)
    {
        if (!from.IsValueType || !to.IsValueType || Vm.FindGuestType(from) is not { IsSequentialLayout: true } first ||
            Vm.FindGuestType(to) is not { IsSequentialLayout: true } second ||
            first.Fields.Where(f => !f.IsStatic).ToArray() is not [var a] ||
            second.Fields.Where(f => !f.IsStatic).ToArray() is not [var b]) return null;
        var sourceField = Vm.ResolveType(a.FieldType, GenericContext.For(from));
        var destField = Vm.ResolveType(b.FieldType, GenericContext.For(to));
        if (sourceField.IsValueType || destField.IsValueType || sourceField is TypeSpecification and not GenericInstanceType ||
            destField is TypeSpecification and not GenericInstanceType) return null;

        GuestObject ConvertWrapper(object? value, FieldDefinition input, FieldDefinition output, TypeReference type, TypeReference storage)
        {
            if (value is not GuestObject obj) throw new VmFaultException("Expected a guest value-type wrapper.");
            var item = obj.Fields.GetValueOrDefault(input);
            if (item != null && !Vm.IsInstance(item, storage, GenericContext.Empty))
                throw new VmFaultException("Incompatible reference in a reinterpreted struct.");
            var view = new GuestObject(type, true);
            view.Fields[output] = item;
            return view;
        }
        return new VmReference(() => ConvertWrapper(slot.Value, a, b, to, destField),
            value => slot.Value = ConvertWrapper(value, b, a, from, sourceField), to, slot, readOnly: slot.IsReadOnly);
    }

    private bool TryBitCastWithReferences(TypeReference source, TypeReference destination, object? value, out object? result)
    {
        result = null;
        if (value is not GuestObject structure || Vm.FindGuestType(source) is not { IsValueType: true } definition ||
            !ReferenceEquals(definition, Vm.FindGuestType(destination)) || definition.IsExplicitLayout)
            return false;
        var sourceContext = GenericContext.For(source);
        var targetContext = GenericContext.For(destination);
        var copy = new GuestObject(destination, true);
        foreach (var field in definition.Fields.Where(f => !f.IsStatic))
        {
            var from = Vm.ResolveType(field.FieldType, sourceContext);
            var to = Vm.ResolveType(field.FieldType, targetContext);
            if (!structure.Fields.TryGetValue(field, out var contents)) contents = Vm.Default(from, GenericContext.Empty);
            if (ManagedVm.TypeKey(from) == ManagedVm.TypeKey(to)) copy.Fields[field] = from.IsValueType ? Vm.Copy(contents) : contents;
            else if (from is ByReferenceType a && to is ByReferenceType b && a.ElementType.IsPrimitive &&
                b.ElementType.IsPrimitive && Vm.SizeOf(a.ElementType) == Vm.SizeOf(b.ElementType))
                copy.Fields[field] = contents == null ? null : Vm.MemoryAddress(Vm.AsPointer(contents), b.ElementType);
            else return false;
        }
        result = copy;
        return true;
    }
}
