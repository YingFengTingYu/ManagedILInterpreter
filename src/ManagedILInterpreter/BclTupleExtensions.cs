using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private static bool TryTupleExtension(ManagedVm vm, MethodReference site, object?[] args, out object? result)
        {
            result = null;
            if (site is not GenericInstanceMethod method || site.HasThis || site.ExplicitThis ||
                method.CallingConvention != MethodCallingConvention.Generic ||
                method.GenericArguments.Count is < 1 or > 21 || method.ElementMethod.GenericParameters.Count != method.GenericArguments.Count ||
                !CapabilityType(site.DeclaringType, "System.TupleExtensions", "System.ValueTuple")) return false;

            bool deconstruct = method.Name == "Deconstruct", toValue = method.Name == "ToValueTuple";
            if (!toValue && !deconstruct && method.Name != "ToTuple") return false;
            var elements = method.GenericArguments;
            if (args.Length != (deconstruct ? 1 + elements.Count : 1) ||
                !TupleSignature(method.Parameters[0].ParameterType, !toValue && !deconstruct, elements)) return false;

            if (deconstruct)
            {
                if (!CapabilityType(method.ReturnType, "System.Void")) return false;
                for (int i = 0; i < elements.Count; i++)
                {
                    if (method.Parameters[i + 1].ParameterType is not ByReferenceType output ||
                        !Matches(output.ElementType, elements[i])) return false;
                }
            }
            else if (!TupleSignature(method.ReturnType, toValue, elements)) return false;

            // TupleExtensions reads the concrete Item and Rest properties, even when a
            // guest subclass supplies a different ITuple indexer.
            object? source = args[0] ?? throw new NullReferenceException();
            var values = deconstruct ? Array.Empty<object?>() : new object?[elements.Count];
            for (int start = 0; start < elements.Count; start += 7)
            {
                vm.Tick();
                var reference = ReferenceTuple.Payload(source);
                var valueTuple = source as GuestTuple;
                if (reference == null && valueTuple == null) return false;
                int width = Math.Min(7, elements.Count - start);
                for (int i = 0; i < width; i++)
                {
                    var item = reference != null ? reference.Read(i) : CopyElement(vm, elements[start + i], valueTuple!.GetItem(i));
                    if (deconstruct) ((VmReference)args[start + i + 1]!).Value = item;
                    else values[start + i] = item;
                }
                if (start + width < elements.Count) source = reference != null ? reference.Read(7) : valueTuple!.GetItem(7);
            }
            if (!deconstruct) result = Build((GenericInstanceType)method.ReturnType, 0);
            return true;

            object Build(GenericInstanceType owner, int index)
            {
                var fields = owner.GenericArguments.ToArray();
                var items = new object?[fields.Length];
                Array.Copy(values, index, items, 0, Math.Min(7, items.Length));
                if (items.Length == 8) items[7] = Build((GenericInstanceType)fields[7], index + 7);
                return toValue ? new GuestTuple(vm, owner, fields, items) : new ReferenceTuple(vm, owner, items);
            }
        }

        private static bool TupleSignature(TypeReference type, bool value, IList<TypeReference> elements)
        {
            for (int start = 0; start < elements.Count; start += 7)
            {
                int remaining = elements.Count - start;
                if (type is not GenericInstanceType tuple || !(value ? IsValueTuple(type) : IsReferenceTuple(type)) ||
                    tuple.GenericArguments.Count != Math.Min(remaining, 8)) return false;
                for (int i = 0; i < Math.Min(remaining, 7); i++)
                {
                    if (!Matches(tuple.GenericArguments[i], elements[start + i])) return false;
                }
                if (remaining > 7) type = tuple.GenericArguments[7];
            }
            return true;
        }
    }
}
