using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private static bool TryArrayBinarySearch(ManagedVm vm, MethodReference method, object?[] args, out object? result)
        {
            result = null;
            if (method.Name != "BinarySearch" || method.HasThis || method.ExplicitThis ||
                !CapabilityType(method.DeclaringType, "System.Array") || !CapabilityType(method.ReturnType, "System.Int32") ||
                method is not GenericInstanceMethod { GenericArguments: [var element] } ||
                method.Parameters.Count is < 2 or > 5 ||
                method.Parameters[0].ParameterType is not ArrayType { IsVector: true } vector || !Matches(vector.ElementType, element))
            {
                return false;
            }

            bool range = method.Parameters.Count >= 4;
            int valueIndex = range ? 3 : 1;
            var comparerType = method.Parameters.Count == valueIndex + 2 ? method.Parameters[^1].ParameterType : null;
            if (!Matches(method.Parameters[valueIndex].ParameterType, element) ||
                range && (!CapabilityType(method.Parameters[1].ParameterType, "System.Int32") ||
                    !CapabilityType(method.Parameters[2].ParameterType, "System.Int32")) ||
                comparerType != null && !IsFrameworkGeneric(comparerType, "System.Collections.Generic.IComparer`1", element)) return false;

            var array = args[0] as Array ?? throw new ArgumentNullException("array");
            int index = range ? (int)args[1]! : 0;
            int length = range ? (int)args[2]! : array.Length;
            ArgumentOutOfRangeException.ThrowIfNegative(index);
            ArgumentOutOfRangeException.ThrowIfNegative(length);
            if (array.Length - index < length)
            {
                throw new ArgumentException("Offset and length exceed the bounds of the array.");
            }

            var comparer = OrderingComparer(vm, element, comparerType, comparerType == null ? null : args[^1]);
            var value = args[valueIndex];
            using var boundary = new IlMachine.ExceptionBoundary();
            int low = index;
            int high = index + length - 1;
            while (low <= high)
            {
                int middle = low + ((high - low) >> 1);
                int order;
                try
                {
                    order = comparer.Compare(array.GetValue(middle), value);
                }
                catch (Exception error) when (error is not (VmFaultException or VmLimitException))
                {
                    throw new InvalidOperationException("Failed to compare two elements in the array.", error);
                }
                if (order == 0)
                {
                    result = middle;
                    return true;
                }
                if (order < 0)
                {
                    low = middle + 1;
                }
                else
                {
                    high = middle - 1;
                }
            }
            result = ~low;
            return true;
        }

        private static bool TryArrayReverse(ManagedVm vm, MethodReference method, object?[] args)
        {
            if (method.Name != "Reverse" || method.HasThis || method.ExplicitThis ||
                !CapabilityType(method.DeclaringType, "System.Array") || !CapabilityType(method.ReturnType, "System.Void") ||
                method is not GenericInstanceMethod { GenericArguments: [var element] } ||
                method.Parameters.Count is not (1 or 3) ||
                method.Parameters[0].ParameterType is not ArrayType { IsVector: true } vector || !Matches(vector.ElementType, element) ||
                method.Parameters.Skip(1).Any(p => !CapabilityType(p.ParameterType, "System.Int32"))) return false;

            var array = (Array?)args[0] ?? throw new ArgumentNullException("array");
            int index = args.Length == 1 ? 0 : (int)args[1]!;
            int length = args.Length == 1 ? array.Length : (int)args[2]!;
            ArgumentOutOfRangeException.ThrowIfNegative(index);
            ArgumentOutOfRangeException.ThrowIfNegative(length);
            if (array.Length - index < length) throw new ArgumentException("Offset and length exceed the bounds of the array.");
            vm.ChargeBlock(length);
            Array.Reverse(array, index, length);
            return true;
        }

        private static bool TryArraySort(ManagedVm vm, MethodReference method, object?[] args)
        {
            if (method.Name != "Sort" || method.HasThis || method.ExplicitThis ||
                !CapabilityType(method.DeclaringType, "System.Array") || !CapabilityType(method.ReturnType, "System.Void") ||
                method is not GenericInstanceMethod { GenericArguments: [var element] } ||
                method.Parameters.Count is < 1 or > 4 ||
                method.Parameters[0].ParameterType is not ArrayType { IsVector: true } vector || !Matches(vector.ElementType, element))
            {
                return false;
            }

            var array = (Array?)args[0] ?? throw new ArgumentNullException("array");
            int index = 0;
            int length = array.Length;
            var parameters = method.Parameters;
            if (parameters.Count >= 3)
            {
                if (!CapabilityType(parameters[1].ParameterType, "System.Int32") ||
                    !CapabilityType(parameters[2].ParameterType, "System.Int32"))
                {
                    return false;
                }

                index = (int)args[1]!;
                length = (int)args[2]!;
            }

            IComparer<object?> order;
            if (parameters.Count == 2 && IsFrameworkGeneric(parameters[1].ParameterType, "System.Comparison`1", element))
            {
                var callback = (BclDelegate?)args[1] ?? throw new ArgumentNullException("comparison");
                order = Comparer<object?>.Create((left, right) =>
                {
                    vm.Tick();
                    return (int)InvokeDelegate(vm, callback, [CopyElement(vm, element, left), CopyElement(vm, element, right)])!;
                });
            }
            else
            {
                TypeReference? comparerType = parameters.Count % 2 == 0 ? parameters[^1].ParameterType : null;
                if (comparerType != null && !IsFrameworkGeneric(comparerType, "System.Collections.Generic.IComparer`1", element))
                {
                    return false;
                }

                order = OrderingComparer(vm, element, comparerType, comparerType == null ? null : args[^1]);
            }

            ArgumentOutOfRangeException.ThrowIfNegative(index);
            ArgumentOutOfRangeException.ThrowIfNegative(length);
            if (array.Length - index < length)
            {
                throw new ArgumentException("Offset and length exceed the bounds of the array.");
            }

            // Sorting the VM's backing vector avoids closing a runtime generic method over a guest type.
            // Sort wraps comparer exceptions before the caller's IL exception filters run.
            using var boundary = new IlMachine.ExceptionBoundary();
            Array.Sort(array, index, length, (System.Collections.IComparer)order);
            return true;
        }
    }
}
