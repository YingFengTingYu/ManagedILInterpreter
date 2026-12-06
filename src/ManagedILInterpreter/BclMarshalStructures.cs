using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        internal static bool IsMarshalStructure(MethodReference method)
        {
            if (method.DeclaringType.FullName != "System.Runtime.InteropServices.Marshal" || method.HasThis || method.ExplicitThis)
            {
                return false;
            }

            var generic = method as GenericInstanceMethod;
            if (generic?.GenericArguments.Count != 1 && (generic != null || method.HasGenericParameters))
            {
                return false;
            }

            var parameters = method.Parameters;
            bool Arg(TypeReference type) => generic == null ? type.MetadataType == MetadataType.Object :
                type is GenericParameter { Type: GenericParameterType.Method, Position: 0 } || Matches(type, generic.GenericArguments[0]);
            return method.Name switch
            {
                "StructureToPtr" => method.ReturnType.MetadataType == MetadataType.Void &&
                    parameters is [var value, { ParameterType.MetadataType: MetadataType.IntPtr }, { ParameterType.MetadataType: MetadataType.Boolean }] && Arg(value.ParameterType),
                "PtrToStructure" when method.ReturnType.MetadataType == MetadataType.Void =>
                    parameters is [{ ParameterType.MetadataType: MetadataType.IntPtr }, var destination] && Arg(destination.ParameterType),
                "PtrToStructure" when generic != null => parameters is [{ ParameterType.MetadataType: MetadataType.IntPtr }] && Arg(method.ReturnType),
                "PtrToStructure" => method.ReturnType.MetadataType == MetadataType.Object &&
                    parameters is [{ ParameterType.MetadataType: MetadataType.IntPtr }, { ParameterType.FullName: "System.Type" }],
                "DestroyStructure" => method.ReturnType.MetadataType == MetadataType.Void && (generic != null ?
                    parameters is [{ ParameterType.MetadataType: MetadataType.IntPtr }] :
                    parameters is [{ ParameterType.MetadataType: MetadataType.IntPtr }, { ParameterType.FullName: "System.Type" }]),
                _ => false
            };
        }

        private static object? MarshalStructure(ManagedVm vm, MethodReference method, object?[] args)
        {
            bool write = method.Name == "StructureToPtr";
            bool destroy = method.Name == "DestroyStructure";
            bool existing = !write && !destroy && method.ReturnType.MetadataType == MetadataType.Void;
            object? instance = write ? args[0] : existing ? args[1] : null;
            var generic = method as GenericInstanceMethod;
            TypeReference type;
            if (write || existing)
            {
                ArgumentNullException.ThrowIfNull(instance, "structure");
                type = RuntimeTypeOf(vm, method.Module, instance) ?? throw new ArgumentException("Unknown structure type.");
                if (existing && type.IsValueType)
                {
                    throw new ArgumentException("An existing structure destination must be a class.");
                }
            }
            else
            {
                type = generic?.GenericArguments[0] ?? (args[^1] as BclType ?? throw new ArgumentNullException("structureType")).Metadata;
            }
            var raw = args[write ? 1 : 0];
            if (raw is null || raw is nint zero && zero == 0)
            {
                if (write || destroy || existing)
                {
                    throw new ArgumentNullException("ptr");
                }

                if (generic != null && type.IsValueType)
                {
                    throw new NullReferenceException();
                }

                return null;
            }
            var pointer = vm.AsPointer(raw);
            int size = vm.MarshaledSize(type, forStructure: true);
            vm.ChargeBlock(size);
            var bytes = new byte[size];
            pointer.Access(bytes, false);
            if (destroy)
            {
                vm.DestroyMarshalValue(type, pointer, bytes);
                return null;
            }
            if (write)
            {
                vm.WriteMarshalValue(type, pointer, bytes, instance, (bool)args[2]!);
                return null;
            }
            if (instance == null && !type.IsValueType && vm.FindGuestType(type) != null)
            {
                instance = ActivateGuest(vm, type, uninitialized: false, allowNonPublic: true);
            }

            var converted = vm.ReadMarshalValue(type, bytes, instance);
            return existing ? null : converted;
        }
    }
}
