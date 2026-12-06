using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private static bool TryLegacyArrayInterface(ManagedVm vm, MethodReference method, object? receiver,
            object?[] args, out object? result)
        {
            result = null;
            if (receiver is not (Array or GuestRectangularArray) || !method.HasThis ||
                method.DeclaringType.FullName is not ("System.Collections.IList" or "System.Collections.ICollection" or
                    "System.Collections.IEnumerable" or "System.Array") || !ValidScalarSignature(method)) return false;

            var matrix = receiver as GuestRectangularArray;
            var storage = matrix?.Storage ?? (Array)receiver;
            var element = matrix?.Type.ElementType ?? vm.ArrayElementType(storage);
            int lowerBound = matrix?.LowerBound(0) ?? 0;
            switch (method.FullName)
            {
                case "System.Int32 System.Collections.ICollection::get_Count()":
                    result = storage.Length; return true;
                case "System.Boolean System.Array::get_IsReadOnly()":
                case "System.Boolean System.Collections.IList::get_IsReadOnly()":
                case "System.Boolean System.Array::get_IsSynchronized()":
                case "System.Boolean System.Collections.ICollection::get_IsSynchronized()":
                    result = false; return true;
                case "System.Boolean System.Array::get_IsFixedSize()":
                case "System.Boolean System.Collections.IList::get_IsFixedSize()":
                    result = true; return true;
                case "System.Object System.Array::get_SyncRoot()":
                case "System.Object System.Collections.ICollection::get_SyncRoot()":
                    result = receiver; return true;
                case "System.Object System.Collections.IList::get_Item(System.Int32)":
                    result = GetArrayValue(vm, storage, element, Offset((int)args[0]!)); return true;
                case "System.Void System.Collections.IList::set_Item(System.Int32,System.Object)":
                    SetArrayValue(vm, storage, element, Offset((int)args[0]!), args[1]); return true;
                case "System.Void System.Collections.IList::Clear()":
                    vm.ChargeBlock(storage.Length);
                    ClearArray(vm, storage, 0, storage.Length); return true;
                case "System.Int32 System.Collections.IList::Add(System.Object)":
                case "System.Void System.Collections.IList::Remove(System.Object)":
                case "System.Void System.Collections.IList::RemoveAt(System.Int32)":
                case "System.Void System.Collections.IList::Insert(System.Int32,System.Object)":
                    throw new NotSupportedException("Collection was of a fixed size.");
                case "System.Boolean System.Collections.IList::Contains(System.Object)":
                case "System.Int32 System.Collections.IList::IndexOf(System.Object)":
                    if (matrix is { Rank: not 1 }) throw new RankException();
                    bool contains = method.Name == "Contains";
                    for (int i = 0; i < storage.Length; i++)
                    {
                        vm.Tick();
                        if (ObjectKeyEquals(vm, GetArrayValue(vm, storage, element, i), args[0]))
                        {
                            result = contains ? (object)true : lowerBound + i;
                            return true;
                        }
                    }
                    result = contains ? (object)false : unchecked(lowerBound - 1);
                    return true;
                case "System.Void System.Collections.ICollection::CopyTo(System.Array,System.Int32)":
                case "System.Void System.Array::CopyTo(System.Array,System.Int32)":
                    var destination = args[0] ?? throw new ArgumentNullException("destinationArray");
                    var targetMatrix = destination as GuestRectangularArray;
                    if (targetMatrix is { Rank: not 1 }) throw new ArgumentException("Only single dimensional arrays are supported.");
                    if (matrix is { Rank: not 1 }) throw new RankException();
                    var target = targetMatrix?.Storage ?? (Array)destination;
                    long offset = (long)(int)args[1]! - (targetMatrix?.LowerBound(0) ?? 0);
                    if (offset < 0) throw new ArgumentOutOfRangeException("destinationIndex");
                    if (offset > target.Length - storage.Length) throw new ArgumentException("Destination array was not long enough.");
                    vm.ChargeBlock(storage.Length);
                    CopyArray(vm, storage, 0, target, (int)offset, storage.Length);
                    return true;
                case "System.Collections.IEnumerator System.Collections.IEnumerable::GetEnumerator()":
                case "System.Collections.IEnumerator System.Array::GetEnumerator()":
                    result = new BclIterator(method.ReturnType, storage.Length, index => GetArrayValue(vm, storage, element, index), () => { }, arrayEnumerator: true);
                    return true;
                default:
                    return false;
            }

            int Offset(int index)
            {
                if (matrix is { Rank: not 1 }) throw new ArgumentException("Array was not a one-dimensional array.");
                long relative = (long)index - lowerBound;
                if ((ulong)relative >= (uint)storage.Length) throw new IndexOutOfRangeException();
                return (int)relative;
            }
        }
    }
}
