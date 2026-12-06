using System.Reflection;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const string ParameterModifierName = "System.Reflection.ParameterModifier";

        internal static bool IsParameterModifier(TypeReference type) =>
            CapabilityType(type, ParameterModifierName, "System.Reflection");

        private static bool TryParameterModifier(ManagedVm vm, MethodReference method, object? target,
            object?[] args, bool construct, out object? result)
        {
            result = null;
            if (!method.HasThis || method.ExplicitThis || method.HasGenericParameters ||
                method.CallingConvention != MethodCallingConvention.Default || method is MethodSpecification ||
                !IsParameterModifier(method.DeclaringType) || !ScalarPlatformType(method.ReturnType) ||
                !method.Parameters.All(parameter => ScalarPlatformType(parameter.ParameterType)))
            {
                return false;
            }

            switch (method.FullName, args)
            {
                case ("System.Void System.Reflection.ParameterModifier::.ctor(System.Int32)", [int parameterCount])
                    when construct || target is VmReference:
                    if (parameterCount > MaxCollectionLength)
                    {
                        throw new VmLimitException("Parameter modifier count exceeds the mod size limit.");
                    }
                    if (parameterCount > 0)
                    {
                        vm.ChargeBlock(parameterCount);
                    }

                    var modifier = new ParameterModifier(parameterCount);
                    if (target is VmReference address)
                    {
                        address.Value = modifier;
                    }
                    else
                    {
                        result = modifier;
                    }
                    return true;
                case ("System.Boolean System.Reflection.ParameterModifier::get_Item(System.Int32)", [int index]):
                    result = Receiver(target)[index];
                    return true;
                case ("System.Void System.Reflection.ParameterModifier::set_Item(System.Int32,System.Boolean)", [int index, bool value]):
                    // The indexer updates the array shared by copies of this struct.
                    var receiver = Receiver(target);
                    receiver[index] = value;
                    return true;
                default:
                    return false;
            }

            static ParameterModifier Receiver(object? target) => (target is VmReference address ? address.Value : target) switch
            {
                ParameterModifier modifier => modifier,
                null => throw new NullReferenceException(),
                _ => throw new InvalidCastException(ParameterModifierName)
            };
        }
    }
}
