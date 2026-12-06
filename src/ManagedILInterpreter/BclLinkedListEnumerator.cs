using System.Collections;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const string LinkedEnumeratorName = LinkedListName + "/Enumerator";

        private sealed class LinkedListCursor(TypeReference type, TypeReference element,
            LinkedList<BclLinkedListNode>.Enumerator cursor) : IFrameworkValue
        {
            public TypeReference Type => type;
            internal TypeReference Element => element;
            private object? current;

            internal LinkedListCursor Copy() => (LinkedListCursor)MemberwiseClone();

            internal bool MoveNext(ManagedVm vm)
            {
                if (!cursor.MoveNext()) return false;
                current = CopyElement(vm, element, cursor.Current.Value);
                return true;
            }

            internal object? Current(ManagedVm vm, bool untyped)
            {
                // The nongeneric contract validates position; the typed contract retains the last value.
                if (untyped) _ = ((IEnumerator)cursor).Current;
                var value = current ?? vm.Default(element, GenericContext.Empty);
                return untyped ? vm.Box(value, element) : CopyElement(vm, element, value);
            }

            internal void Reset()
            {
                IEnumerator boxed = cursor;
                boxed.Reset();
                cursor = (LinkedList<BclLinkedListNode>.Enumerator)boxed;
                current = null;
            }
        }

        internal static object? DefaultLinkedListEnumerator(TypeReference type) =>
            type is GenericInstanceType { IsValueType: true, GenericArguments: [var element] } &&
            IsFrameworkGeneric(type, LinkedEnumeratorName, element) ? new LinkedListCursor(type, element, default) : null;

        private static bool TryLinkedListEnumerator(ManagedVm vm, MethodReference method, object? target, object?[] args,
            out object? result)
        {
            result = null;
            if (!method.HasThis || method.ExplicitThis || method.HasGenericParameters ||
                method.CallingConvention != MethodCallingConvention.Default || args.Length != 0 || method.Parameters.Count != 0)
            {
                return false;
            }
            string owner = OpenName(method.DeclaringType);
            var returns = method.ReturnType;
            if (target is BclLinkedList list && method.Name == "GetEnumerator" &&
                owner is LinkedListName or EnumerableName or UntypedEnumerableInterface &&
                vm.IsGuestAssignable(list.Type, method.DeclaringType))
            {
                if (owner == LinkedListName)
                {
                    if (!IsFrameworkGeneric(returns, LinkedEnumeratorName, list.Element)) return false;
                    result = new LinkedListCursor(returns, list.Element, list.GetEnumerator());
                    return true;
                }
                if (owner == UntypedEnumerableInterface ? !CapabilityType(returns, UntypedEnumeratorInterface) :
                    method.DeclaringType is not GenericInstanceType { GenericArguments: [var view] } ||
                    !IsFrameworkGeneric(returns, EnumeratorName, view)) return false;
                if (list.Count == 0)
                {
                    result = EmptyArrayEnumerator(vm, list.Element);
                    return true;
                }
                var definition = FrameworkTypeDefinition(list.Type)?.NestedTypes.FirstOrDefault(t => t.Name == "Enumerator");
                if (definition is null) return false;
                var type = new GenericInstanceType(definition);
                type.GenericArguments.Add(list.Element);
                result = new LinkedListCursor(type, list.Element, list.GetEnumerator());
                return true;
            }
            if (target is not LinkedListCursor cursor ||
                owner is not (LinkedEnumeratorName or EnumeratorName or UntypedEnumeratorInterface or "System.IDisposable") ||
                !vm.IsGuestAssignable(cursor.Type, method.DeclaringType)) return false;

            switch (owner, method.Name)
            {
                case (LinkedEnumeratorName or UntypedEnumeratorInterface, "MoveNext") when returns.MetadataType == MetadataType.Boolean:
                    result = cursor.MoveNext(vm); return true;
                case (LinkedEnumeratorName, "get_Current") when Matches(returns, cursor.Element):
                case (EnumeratorName, "get_Current") when method.DeclaringType is GenericInstanceType { GenericArguments: [var view] } &&
                    Matches(returns, view):
                    result = cursor.Current(vm, false); return true;
                case (UntypedEnumeratorInterface, "get_Current") when returns.MetadataType == MetadataType.Object:
                    result = cursor.Current(vm, true); return true;
                case (UntypedEnumeratorInterface, "Reset") when returns.MetadataType == MetadataType.Void:
                    cursor.Reset(); return true;
                case (LinkedEnumeratorName or "System.IDisposable", "Dispose") when returns.MetadataType == MetadataType.Void:
                    return true;
                default: return false;
            }
        }
    }
}
