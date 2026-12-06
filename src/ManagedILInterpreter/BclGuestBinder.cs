using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const string ReflectionBinderName = "System.Reflection.Binder";
        private static readonly Lazy<Dictionary<string, MethodDefinition>> BinderSlots = new(() =>
        {
            var contract = Catalog.Value.Find("System.Private.CoreLib", ReflectionBinderName)
                ?? throw new VmFaultException("Missing reflection Binder metadata.");
            return contract.Methods.Where(method => method.IsAbstract).ToDictionary(method => method.Name, StringComparer.Ordinal);
        });

        // Resolve the abstract slot from the framework catalog. Guest overloads with
        // the same name are not overrides, and callbacks use the normal VM call budget.
        private static object? CallBinder(ManagedVm vm, object binder, string name, object?[] arguments)
        {
            var slot = BinderSlots.Value[name];
            if (!vm.IsInstance(binder, slot.DeclaringType, GenericContext.Empty))
            {
                throw new InvalidCastException();
            }
            return vm.Call(slot, GenericContext.Empty, binder, arguments, virtualCall: true);
        }

        private static bool IsGuestBinderBaseConstructor(ManagedVm vm, MethodReference method, object? target) =>
            target is GuestObject guest && method.Name == ".ctor" && method.HasThis &&
            method.CallingConvention == MethodCallingConvention.Default && !method.ExplicitThis &&
            method is not MethodSpecification && !method.HasGenericParameters && method.Parameters.Count == 0 &&
            CapabilityType(method.DeclaringType, ReflectionBinderName, "System.Reflection") &&
            CapabilityType(method.ReturnType, "System.Void") && vm.IsGuestAssignable(guest.Type, method.DeclaringType);
    }
}
