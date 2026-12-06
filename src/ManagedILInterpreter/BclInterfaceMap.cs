using System.Runtime.CompilerServices;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        internal struct GuestInterfaceMapping(TypeReference type) : IFrameworkValue
        {
            public TypeReference Type { get; } = type;
            public BclType? TargetType;
            public BclType? InterfaceType;
            public Array? TargetMethods;
            public Array? InterfaceMethods;
        }

        internal static bool IsInterfaceMapping(TypeReference type) => type.FullName == "System.Reflection.InterfaceMapping" &&
            ScalarPlatformType(type);

        internal static bool InterfaceMappingField(TypeReference owner, FieldReference field, object? target, bool write, ref object? value)
        {
            if (!IsInterfaceMapping(owner) || !ScalarPlatformType(field.FieldType))
            {
                return false;
            }

            var receiver = (target is VmReference address ? address.Value : target) ?? throw new NullReferenceException();
            if (receiver is not GuestInterfaceMapping)
            {
                throw new InvalidCastException(owner.FullName);
            }

            ref var mapping = ref Unsafe.Unbox<GuestInterfaceMapping>(receiver);
            switch (field.Name, field.FieldType.FullName)
            {
                case ("TargetType", "System.Type"): Access(ref mapping.TargetType, write, ref value); break;
                case ("InterfaceType", "System.Type"): Access(ref mapping.InterfaceType, write, ref value); break;
                case ("TargetMethods", "System.Reflection.MethodInfo[]"): Access(ref mapping.TargetMethods, write, ref value); break;
                case ("InterfaceMethods", "System.Reflection.MethodInfo[]"): Access(ref mapping.InterfaceMethods, write, ref value); break;
                default: throw new MissingFieldException(owner.FullName, field.Name);
            }

            return true;

            static void Access<T>(ref T? storage, bool write, ref object? value) where T : class
            {
                if (write)
                {
                    storage = (T?)value;
                }
                else
                {
                    value = storage;
                }
            }
        }

        private static bool TryInterfaceMap(ManagedVm vm, MethodReference site, BclType target, object?[] args, out object? result)
        {
            result = null;
            if (!site.HasThis || site.FullName != "System.Reflection.InterfaceMapping System.Type::GetInterfaceMap(System.Type)" ||
                !ValidScalarSignature(site) || args.Length != 1)
            {
                return false;
            }

            var runtime = target.Metadata;
            if (runtime is GenericParameter)
            {
                throw new InvalidOperationException("Method must be called on a Type for which Type.IsGenericParameter is false.");
            }

            var contract = args[0] switch
            {
                BclType type => type,
                null => throw new ArgumentNullException("interfaceType"),
                _ => throw new ArgumentException("Type must be a type provided by the runtime.", "interfaceType")
            };
            if (vm.FindGuestType(runtime)?.IsInterface == true || FrameworkInterfaceDefinition(runtime) != null)
            {
                throw new ArgumentException("'this' type cannot be an interface itself.");
            }

            var definition = vm.FindGuestType(contract.Metadata) ?? FrameworkInterfaceDefinition(contract.Metadata);
            if (definition?.IsInterface != true)
            {
                throw new ArgumentException("Type passed must be an interface.");
            }

            if (!vm.ImplementsMappedInterface(runtime, contract.Metadata))
            {
                throw new ArgumentException("Interface not found.");
            }

            if (runtime is ArrayType && contract.Metadata is GenericInstanceType)
            {
                throw new ArgumentException("Interface maps for generic interfaces on arrays cannot be retrieved.");
            }

            // CLR slot order puts instance virtuals before static virtuals and excludes
            // inherited slots. Each inherited contract can be queried independently.
            var slots = definition.Methods.Where(m => m.IsVirtual).OrderBy(m => m.IsStatic).ToArray();
            var methodType = new TypeReference("System.Reflection", "MethodInfo", site.Module, site.Module.TypeSystem.CoreLibrary);
            var interfaceMethods = vm.NewArray(methodType, GenericContext.Empty, slots.Length);
            var targetMethods = vm.NewArray(methodType, GenericContext.Empty, slots.Length);
            for (int i = 0; i < slots.Length; i++)
            {
                vm.Tick();
                var slot = slots[i];
                interfaceMethods.SetValue(new BclMethod(slot, contract.Metadata, contract.Metadata), i);
                if (vm.ResolveInterfaceMappingSlot(slot, contract.Metadata, runtime) is { } implementation)
                {
                    var declaring = implementation.Type;
                    if (declaring is GenericInstanceType generic &&
                        SameParameters(generic.GenericArguments.ToArray(), implementation.Method.DeclaringType.GenericParameters))
                    {
                        declaring = implementation.Method.DeclaringType;
                    }

                    var reflected = implementation.Method.DeclaringType.IsInterface ? declaring : runtime;
                    targetMethods.SetValue(new BclMethod(implementation.Method, declaring, reflected), i);
                }
            }

            result = new GuestInterfaceMapping(site.ReturnType)
            {
                TargetType = target,
                InterfaceType = contract,
                TargetMethods = targetMethods,
                InterfaceMethods = interfaceMethods
            };
            return true;
        }

    }
}
