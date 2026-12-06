using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const string ArgumentRangeExceptionName = "System.ArgumentOutOfRangeException";

        private static bool TryArgumentRangeGuard(ManagedVm vm, MethodReference method, object? target, object?[] args, out object? result)
        {
            result = null;
            if (target is ArgumentOutOfRangeException error && method.FullName == "System.Object System.ArgumentOutOfRangeException::get_ActualValue()" &&
                method.HasThis && ValidScalarSignature(method))
            {
                result = error.ActualValue;
                return true;
            }

            if (method is not GenericInstanceMethod { GenericArguments: [var type] } || method.HasThis || method.ExplicitThis ||
                method.CallingConvention is not (MethodCallingConvention.Default or MethodCallingConvention.Generic) ||
                !CapabilityType(method.DeclaringType, ArgumentRangeExceptionName) || !CapabilityType(method.ReturnType, "System.Void") ||
                method.Parameters.Count != args.Length || method.Parameters.Count is < 2 or > 3 ||
                !CapabilityType(method.Parameters[^1].ParameterType, "System.String") ||
                !method.Parameters.Take(args.Length - 1).All(parameter => Matches(parameter.ParameterType, type)))
            {
                return false;
            }

            string? name = (string?)args[^1];
            object? value = args[0];
            switch (method.Name, args.Length)
            {
                case ("ThrowIfZero" or "ThrowIfNegative" or "ThrowIfNegativeOrZero", 2):
                    bool invalid = method.Name != "ThrowIfZero" && TestNumber("IsNegative") ||
                        method.Name != "ThrowIfNegative" && TestNumber("IsZero");
                    if (invalid)
                    {
                        string accepted = method.Name switch
                        {
                            "ThrowIfZero" => "non-zero",
                            "ThrowIfNegative" => "non-negative",
                            _ => "non-negative and non-zero"
                        };
                        throw new ArgumentOutOfRangeException(name, vm.Box(value, type),
                            $"{name} ('{ItemText(vm, type, value)}') must be a {accepted} value.");
                    }
                    return true;

                case ("ThrowIfEqual" or "ThrowIfNotEqual", 3):
                    bool equal = new GuestKeyComparer(vm, type).Equals(value, args[1]);
                    if (equal == (method.Name == "ThrowIfEqual"))
                    {
                        string relation = equal ? "must not be equal to" : "must be equal to";
                        throw new ArgumentOutOfRangeException(name, vm.Box(value, type),
                            $"{name} ('{Format(value)}') {relation} '{Format(args[1])}'.");
                    }
                    return true;
                case ("ThrowIfLessThan" or "ThrowIfLessThanOrEqual" or "ThrowIfGreaterThan" or "ThrowIfGreaterThanOrEqual", 3):
                    var contract = MakeContract(type, "System", "IComparable`1");
                    if (!vm.IsGuestAssignable(type, contract)) return false;

                    // The comparison is on the by-value argument, including mutations to a struct receiver.
                    var receiver = CopyElement(vm, type, value) ?? throw new NullReferenceException();
                    var other = args[1];
                    int comparison = receiver is IComparable scalar and not string
                        ? scalar.CompareTo(other)
                        : (int)vm.Call(KeyMethod(contract, "CompareTo", type.Module.TypeSystem.Int32, type),
                            GenericContext.Empty, receiver, [CopyElement(vm, type, other)], true)!;
                    string? bound = (method.Name, comparison) switch
                    {
                        ("ThrowIfLessThan", < 0) => "greater than or equal to",
                        ("ThrowIfLessThanOrEqual", <= 0) => "greater than",
                        ("ThrowIfGreaterThan", > 0) => "less than or equal to",
                        ("ThrowIfGreaterThanOrEqual", >= 0) => "less than",
                        _ => null
                    };
                    if (bound != null)
                    {
                        throw new ArgumentOutOfRangeException(name, vm.Box(receiver, type),
                            $"{name} ('{ItemText(vm, type, receiver)}') must be {bound} '{ItemText(vm, type, other)}'.");
                    }
                    return true;
                default:
                    return false;
            }

            bool TestNumber(string predicate)
            {
                var contract = MakeContract(type, "System.Numerics", "INumberBase`1");
                var declaration = FrameworkInterfaceDefinition(contract)?.Methods.Single(m => m.Name == predicate && m.IsStatic && m.IsVirtual);
                if (declaration == null) throw new VmFaultException($"Missing numeric interface predicate '{predicate}'.");
                var query = ReflectedSite(declaration, contract, null);
                return (bool)vm.Call(query, GenericContext.Empty, null, [value], false, type)!;
            }

            string? Format(object? item) => item == null ? "null" : ItemText(vm, type, item);
        }
    }
}
