using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private static bool TryVectorInterface(ManagedVm vm, Array array, MethodReference method, object?[] args, out object? result)
        {
            result = null;
            var owner = OpenName(method.DeclaringType);
            if (owner is not (EnumerableName or ReadOnlyCollectionName or CollectionName or "System.Collections.Generic.IList`1"
                or "System.Collections.Generic.IReadOnlyList`1" or "System.Collections.IEnumerable") ||
                vm.ArrayElementType(array) is not { } element || !vm.IsInstance(array, method.DeclaringType, GenericContext.Empty))
            {
                return false;
            }

            var view = method.DeclaringType is GenericInstanceType generic ? generic.GenericArguments[0] : element;
            object? Read(int index) => vm.ConvertValue(array.GetValue(index), view, GenericContext.Empty);
            switch (method.Name, args.Length)
            {
                case ("get_Count", 0): result = array.Length; return true;
                case ("get_IsReadOnly", 0): result = true; return true;
                case ("CopyTo", 2) when owner == CollectionName && IsCollectionCopyTo(method, view):
                    int destinationIndex = (int)args[1]!;
                    var destination = CollectionCopyDestination(args[0], destinationIndex, array.Length);
                    try
                    {
                        CopyArray(vm, array, 0, destination, destinationIndex, array.Length);
                    }
                    catch (ArrayTypeMismatchException) when (vm.ArrayElementType(destination) is { } destinationElement &&
                        vm.IsGuestAssignable(destinationElement, element))
                    {
                        throw new InvalidCastException();
                    }
                    return true;
                case ("GetEnumerator", 0):
                    result = array.Length == 0 && owner == EnumerableName ? EmptyArrayEnumerator(vm, view) :
                        new BclIterator(MakeContract(view, "System.Collections.Generic", "IEnumerator`1"), array.Length, Read, () => { });
                    return true;
                case ("get_Item", 1): result = Read(Index()); return true;
                case ("set_Item", 2):
                    int index = Index();
                    if (!element.IsValueType && args[1] is not null && !vm.IsInstance(args[1], element, GenericContext.Empty))
                    {
                        throw new ArrayTypeMismatchException();
                    }

                    array.SetValue(vm.ConvertValue(args[1], element, GenericContext.Empty), index);
                    return true;
                case ("Contains" or "IndexOf", 1):
                    int found = -1;
                    var comparer = new GuestKeyComparer(vm, view);
                    for (int i = 0; i < array.Length; i++)
                    {
                        vm.Tick();
                        if (comparer.Equals(Read(i), args[0])) { found = i; break; }
                    }
                    result = method.Name == "Contains" ? found >= 0 : found;
                    return true;
                case ("Add" or "Remove" or "RemoveAt", 1):
                case ("Insert", 2):
                case ("Clear", 0):
                    throw new NotSupportedException("An array has a fixed size.");
                default: return false;
            }

            int Index()
            {
                int index = (int)args[0]!;
                return (uint)index < (uint)array.Length ? index : throw new ArgumentOutOfRangeException("index");
            }
        }
    }
}
