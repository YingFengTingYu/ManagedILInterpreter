using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private static bool IsDynamicInvoke(MethodReference site) => site.DeclaringType.FullName == "System.Delegate" &&
            site.HasThis && site.Name == "DynamicInvoke" && site.ReturnType.MetadataType == MetadataType.Object &&
            site.Parameters is [{ ParameterType: ArrayType { IsVector: true, ElementType.MetadataType: MetadataType.Object } }] &&
            ValidScalarSignature(site);

        private static object? InvokeDynamicDelegate(ManagedVm vm, BclDelegate callback, object?[] values)
        {
            var signature = vm.FindGuestType(callback.Type)?.Methods.Single(m => m.Name == "Invoke");
            MethodReference invoke;
            if (signature != null)
            {
                invoke = signature;
            }
            else
            {
                var shape = DelegateShape(vm, callback.Type) ??
                    throw new VmFaultException($"No Invoke signature for delegate '{callback.Type.FullName}'.");
                invoke = new MethodReference("Invoke", shape.Return, callback.Type) { HasThis = true };
                foreach (var parameter in shape.Parameters)
                {
                    invoke.Parameters.Add(new ParameterDefinition(parameter));
                }
            }

            return InvokeReflected(vm, invoke, GenericContext.For(callback.Type), values,
                inputs => InvokeDelegate(vm, callback, inputs));
        }
    }
}
