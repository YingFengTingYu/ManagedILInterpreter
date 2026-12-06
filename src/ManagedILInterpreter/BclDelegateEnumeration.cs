using System.Runtime.CompilerServices;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const string InvocationListEnumeratorName = "System.Delegate/InvocationListEnumerator`1";

        private readonly record struct InvocationListCursor(TypeReference Type, BclDelegate? Delegate, int Index = -1) : IFrameworkValue
        {
            public int Count => Delegate?.Count ?? 0;
            public BclDelegate? Current => (uint)Index < (uint)Count ? Delegate!.Leaf(Index) : null;
        }

        internal static bool IsInvocationListEnumerator(TypeReference type) =>
            type is GenericInstanceType { IsValueType: true, GenericArguments.Count: 1 } instance &&
            CapabilityType(instance.ElementType, InvocationListEnumeratorName);

        internal static object? DefaultInvocationListEnumerator(TypeReference type) =>
            IsInvocationListEnumerator(type) ? new InvocationListCursor(type, null) : null;

        internal static bool IsMalformedInvocationListFactory(MethodReference method)
        {
            if (method.Name != "EnumerateInvocationList" || !CapabilityType(method.DeclaringType, "System.Delegate"))
            {
                return false;
            }

            return method is not GenericInstanceMethod factory ||
                factory.ElementMethod.Parameters is not [{ ParameterType: var parameter }] || !IsFactoryParameter(parameter) ||
                factory.ElementMethod.ReturnType is not GenericInstanceType { GenericArguments: [var result] } ||
                !IsFactoryParameter(result);

            bool IsFactoryParameter(TypeReference type) =>
                type is GenericParameter { Type: GenericParameterType.Method, Position: 0 } slot &&
                ReferenceEquals(slot.Owner, ((GenericInstanceMethod)method).ElementMethod);
        }

        internal static VmReference? InvocationListEnumeratorAddress(object value) =>
            value is InvocationListCursor ? new(() => Unsafe.Unbox<InvocationListCursor>(value),
                updated => Unsafe.Unbox<InvocationListCursor>(value) = (InvocationListCursor)updated!) : null;

        private static bool TryDelegateEnumeration(ManagedVm vm, MethodReference method, object? target, object?[] args, out object? result)
        {
            result = null;
            if (!method.HasThis && !method.ExplicitThis && method.Name == "EnumerateInvocationList" &&
                method is GenericInstanceMethod { GenericArguments: [var delegateType] } factory &&
                factory.ElementMethod.GenericParameters.Count == 1 && method.CallingConvention == MethodCallingConvention.Generic &&
                CapabilityType(method.DeclaringType, "System.Delegate") && vm.IsGuestAssignable(delegateType, method.DeclaringType) &&
                method.Parameters is [{ ParameterType: var parameter }] && Matches(delegateType, parameter) &&
                IsInvocationListEnumerator(method.ReturnType) &&
                Matches(delegateType, ((GenericInstanceType)method.ReturnType).GenericArguments[0]) &&
                args is [BclDelegate or null])
            {
                var callback = (BclDelegate?)args[0];
                if (callback != null && !vm.IsGuestAssignable(callback.Type, delegateType))
                {
                    throw new InvalidCastException(delegateType.FullName);
                }

                result = new InvocationListCursor(method.ReturnType, callback);
                return true;
            }

            var address = target as VmReference;
            if (!method.HasThis || method.ExplicitThis || method.CallingConvention != MethodCallingConvention.Default ||
                method is MethodSpecification || method.HasGenericParameters || args.Length != 0 || method.Parameters.Count != 0 ||
                !IsInvocationListEnumerator(method.DeclaringType) ||
                (address == null ? target : address.Value) is not InvocationListCursor cursor ||
                !Matches(cursor.Type, method.DeclaringType))
            {
                return false;
            }

            switch (method.Name)
            {
                case "GetEnumerator" when Matches(method.ReturnType, cursor.Type):
                    result = cursor;
                    return true;
                case "get_Current" when Matches(method.ReturnType, ((GenericInstanceType)cursor.Type).GenericArguments[0]):
                    result = cursor.Current;
                    return true;
                case "MoveNext" when CapabilityType(method.ReturnType, "System.Boolean"):
                    int next = Math.Min(cursor.Index + 1, cursor.Count);
                    if (address != null)
                    {
                        address.Value = cursor with { Index = next };
                    }
                    result = next < cursor.Count;
                    return true;
                default:
                    return false;
            }
        }
    }
}
