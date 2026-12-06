using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const string StrongBoxName = "System.Runtime.CompilerServices.StrongBox`1";
        private const string StrongBoxInterface = "System.Runtime.CompilerServices.IStrongBox";

        private sealed class GuestStrongBox(TypeReference type, TypeReference element, object? value) : IFrameworkValue
        {
            public TypeReference Type { get; } = type;
            internal TypeReference Element { get; } = element;
            internal object? Value { get; set; } = value;
        }

        private static bool IsStrongBoxType(TypeReference type) =>
            type is GenericInstanceType { GenericArguments.Count: 1 } generic &&
            CapabilityType(generic.ElementType, StrongBoxName);

        private static bool TryStrongBox(ManagedVm vm, MethodReference method, object? target, object?[] args,
            bool construct, out object? result)
        {
            result = null;
            if (!method.HasThis || method.ExplicitThis || method.CallingConvention != MethodCallingConvention.Default ||
                method is MethodSpecification || method.HasGenericParameters) return false;

            if (method.Name == ".ctor" && method.ReturnType.MetadataType == MetadataType.Void &&
                method.DeclaringType is GenericInstanceType { GenericArguments: [var element] } type && IsStrongBoxType(type) &&
                (!method.HasParameters || method.Parameters is [var parameter] && Matches(parameter.ParameterType, element)) &&
                (construct || target is GuestObject guest && vm.IsGuestAssignable(guest.Type, type)))
            {
                object? value = method.HasParameters ? vm.ConvertValue(args[0], element, GenericContext.Empty) : vm.Default(element, GenericContext.Empty);
                var storage = new GuestStrongBox(type, element, value);
                if (target is GuestObject derived) derived.FrameworkBase = storage;
                else result = storage;
                return true;
            }

            if (StrongBoxPayload(target) is not { } box || !CapabilityType(method.DeclaringType, StrongBoxInterface) ||
                !ValidScalarSignature(method)) return false;
            switch (method.FullName)
            {
                case "System.Object System.Runtime.CompilerServices.IStrongBox::get_Value()":
                    result = vm.Box(box.Value, box.Element); return true;
                case "System.Void System.Runtime.CompilerServices.IStrongBox::set_Value(System.Object)":
                    if (args[0] == null && box.Element.IsValueType && ManagedVm.NullableElement(box.Element) == null)
                        throw new NullReferenceException();
                    if (args[0] != null && !vm.IsInstance(args[0], box.Element, GenericContext.Empty))
                        throw new InvalidCastException(box.Element.FullName);
                    box.Value = vm.ConvertValue(args[0], box.Element, GenericContext.Empty);
                    return true;
                default: return false;
            }
        }

        private static GuestStrongBox? StrongBoxPayload(object? target) =>
            (target is GuestObject derived ? derived.FrameworkBase : target) as GuestStrongBox;

        internal static bool TryStrongBoxField(ManagedVm vm, TypeReference owner, FieldReference field, object? target,
            bool write, ref object? value)
        {
            if (field.Name != "Value" || !IsStrongBoxType(owner)) return false;
            var receiver = target is VmReference reference ? reference.Value : target;
            if (receiver == null) throw new NullReferenceException();
            if (StrongBoxPayload(receiver) is not { } box || !Matches(box.Type, owner) ||
                !Matches(vm.ResolveType(field.FieldType, GenericContext.For(owner)), box.Element)) return false;
            if (write) box.Value = vm.ConvertValue(value, box.Element, GenericContext.Empty);
            else value = box.Value;
            return true;
        }
    }
}
