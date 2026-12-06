using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private static bool TrySpanSearch(ManagedVm vm, MethodReference method, object?[] args, out object? result)
        {
            result = null;
            if (!CapabilityType(method.DeclaringType, "System.MemoryExtensions", "System.Memory") ||
                method is not GenericInstanceMethod { GenericArguments: [var element], ElementMethod.GenericParameters.Count: 1,
                    HasThis: false, ExplicitThis: false, CallingConvention: MethodCallingConvention.Generic } ||
                method.Parameters.Count != args.Length || args is not [BclSpan span, var value, ..] ||
                !Matches(span.Element, element) || !Matches(method.Parameters[0].ParameterType, span.Type) ||
                !Matches(method.Parameters[1].ParameterType, element)) return false;

            if (method.Name is "TrimStart" or "TrimEnd" or "Trim")
            {
                if (args.Length != 2 || !Matches(method.ReturnType, span.Type)) return false;
                // Each clamp takes its trim value by value. Within a clamp the same receiver
                // handles every Equals invocation, including a null element.
                var equality = GetDefaultComparer(vm, element, equality: true).TypedCall;
                int start = 0, end = span.Length;
                if (method.Name != "TrimEnd")
                {
                    var trim = vm.Copy(value);
                    while (start < end && SpanValueEquals(vm, span, start, trim, equality)) start++;
                }
                if (method.Name != "TrimStart")
                {
                    var trim = vm.Copy(value);
                    while (end > start && SpanValueEquals(vm, span, end - 1, trim, equality)) end--;
                }
                result = span.Slice(start, end - start);
                return true;
            }

            bool contains = method.Name == "ContainsAnyExcept";
            if (!CapabilityType(method.ReturnType, contains ? "System.Boolean" : "System.Int32")) return false;
            bool findEqual = method.Name is "IndexOf" or "LastIndexOf";
            bool backward = method.Name is "LastIndexOf" or "LastIndexOfAnyExcept";
            if (findEqual && args.Length == 2)
            {
                // The constrained overload asks the search value to compare itself to each element.
                var needle = vm.Copy(value);
                var equality = GetDefaultComparer(vm, element, equality: true).TypedCall;
                for (int n = 0; n < span.Length; n++)
                {
                    int i = backward ? span.Length - 1 - n : n;
                    if (!SpanValueEquals(vm, span, i, needle, equality)) continue;
                    result = i;
                    return true;
                }
                result = -1;
                return true;
            }

            IEqualityComparer<object?> comparer;
            if (args.Length == 2) comparer = new GuestKeyComparer(vm, element);
            else if (args.Length == 3 && span.ReadOnly && IsFrameworkGeneric(method.Parameters[2].ParameterType, EqualityInterface, element))
                comparer = ResolveEqualityComparer(vm, element, method.Parameters[2].ParameterType, args[2]);
            else return false;

            int found = -1;
            for (int n = 0; n < span.Length; n++)
            {
                vm.Tick();
                int i = backward ? span.Length - 1 - n : n;
                if (comparer.Equals(span.Address(vm, i).Value, value) != findEqual) continue;
                found = i;
                break;
            }
            result = contains ? (object)(found >= 0) : found;
            return true;
        }

        private static bool SpanValueEquals(ManagedVm vm, BclSpan span, int index, object? value, MethodReference? equality)
        {
            vm.Tick();
            var item = span.Address(vm, index).Value;
            if (value == null) return item == null;
            return equality == null ? value.Equals(item) :
                (bool)vm.Call(equality, GenericContext.Empty, value, [item], true)!;
        }
    }
}
