using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private sealed class GuestWeakReference(TypeReference type, object? target, bool resurrect) : IFrameworkValue
        {
            public TypeReference Type => type;
            public WeakReference Storage { get; } = new(target, resurrect);
        }

        internal static bool IsCollect(MethodReference method) => !method.HasThis && !method.HasGenericParameters &&
            method.Name == "Collect" && method.DeclaringType.FullName == "System.GC" && ScalarPlatformType(method.DeclaringType) &&
            method.ReturnType.MetadataType == MetadataType.Void && method.Parameters.Count <= 4 &&
            (method.Parameters.Count == 0 || method.Parameters[0].ParameterType.MetadataType == MetadataType.Int32) &&
            (method.Parameters.Count < 2 || method.Parameters[1].ParameterType.FullName == "System.GCCollectionMode" &&
                ScalarPlatformType(method.Parameters[1].ParameterType)) &&
            method.Parameters.Skip(2).All(p => p.ParameterType.MetadataType == MetadataType.Boolean);

        private static bool TryGarbageCollection(ManagedVm vm, MethodReference method, object?[] args, out object? result)
        {
            result = null;
            if (method.HasThis || method.HasGenericParameters || !ScalarPlatformType(method.DeclaringType))
            {
                return false;
            }

            if (IsCollect(method))
            {
                if (!vm.Profile.AllowExplicitCollection)
                {
                    throw new VmFaultException("Explicit garbage collection is disabled for this mod.");
                }

                switch (args.Length)
                {
                    case 0: GC.Collect(); break;
                    case 1: GC.Collect((int)args[0]!); break;
                    case 2: GC.Collect((int)args[0]!, (GCCollectionMode)(int)args[1]!); break;
                    case 3: GC.Collect((int)args[0]!, (GCCollectionMode)(int)args[1]!, (bool)args[2]!); break;
                    case 4: GC.Collect((int)args[0]!, (GCCollectionMode)(int)args[1]!, (bool)args[2]!, (bool)args[3]!); break;
                }
                return true;
            }
            switch (method.Name, method.ReturnType.MetadataType, method.Parameters)
            {
                case ("WaitForPendingFinalizers", MetadataType.Void, []):
                    if (!vm.Profile.AllowExplicitCollection)
                    {
                        throw new VmFaultException("Waiting on host finalizers is disabled for this mod.");
                    }

                    GC.WaitForPendingFinalizers();
                    vm.RunPendingFinalizers();
                    return true;
                case ("SuppressFinalize" or "ReRegisterForFinalize", MetadataType.Void, [{ ParameterType.MetadataType: MetadataType.Object }]):
                    ArgumentNullException.ThrowIfNull(args[0]);
                    if (args[0] is ManagedVm.FinalizableObject obj)
                    {
                        obj.SetRegistration(method.Name == "ReRegisterForFinalize");
                    }

                    return true;
                case ("KeepAlive", MetadataType.Void, [{ ParameterType.MetadataType: MetadataType.Object }]):
                    GC.KeepAlive(args[0]); return true;
                case ("get_MaxGeneration", MetadataType.Int32, []):
                    result = GC.MaxGeneration; return true;
                case ("CollectionCount", MetadataType.Int32, [{ ParameterType.MetadataType: MetadataType.Int32 }]):
                    result = GC.CollectionCount((int)args[0]!); return true;
                case ("GetTotalMemory", MetadataType.Int64, [{ ParameterType.MetadataType: MetadataType.Boolean }]) when
                    method.CallingConvention == MethodCallingConvention.Default && !method.ExplicitThis:
                    bool collect = (bool)args[0]!;
                    if (collect && !vm.Profile.AllowExplicitCollection)
                    {
                        throw new VmFaultException("Explicit garbage collection is disabled for this mod.");
                    }

                    result = GC.GetTotalMemory(collect);
                    return true;
                case ("GetGeneration", MetadataType.Int32, [{ ParameterType.MetadataType: MetadataType.Object }]):
                    result = GC.GetGeneration(args[0]!); return true;
                case ("GetGeneration", MetadataType.Int32, [{ ParameterType.FullName: "System.WeakReference" }]):
                    result = GC.GetGeneration(((GuestWeakReference?)args[0])?.Storage!); return true;
                default: return false;
            }
        }

        private static bool TryWeakReference(MethodReference method, object? target, object?[] args, bool construct, out object? result)
        {
            result = null;
            if (!method.HasThis || method.HasGenericParameters || !ScalarPlatformType(method.DeclaringType))
            {
                return false;
            }

            bool generic = method.DeclaringType is GenericInstanceType { GenericArguments.Count: 1 };
            var element = generic ? ((GenericInstanceType)method.DeclaringType).GenericArguments[0] : method.Module.TypeSystem.Object;
            var p = method.Parameters;
            if (element.IsValueType)
            {
                return false;
            }

            if (construct && method.Name == ".ctor" && method.ReturnType.MetadataType == MetadataType.Void &&
                            p.Count is 1 or 2 && Matches(p[0].ParameterType, element) &&
                            (p.Count == 1 || p[1].ParameterType.MetadataType == MetadataType.Boolean))
            {
                result = new GuestWeakReference(method.DeclaringType, args[0], args.Length == 2 && (bool)args[1]!);
                return true;
            }
            if (target is not GuestWeakReference weak || !Matches(weak.Type, method.DeclaringType))
            {
                return false;
            }

            switch (method.Name, method.ReturnType.MetadataType, p)
            {
                case ("get_IsAlive", MetadataType.Boolean, []) when !generic: result = weak.Storage.IsAlive; return true;
                case ("get_TrackResurrection", MetadataType.Boolean, []) when !generic: result = weak.Storage.TrackResurrection; return true;
                case ("get_Target", MetadataType.Object, []) when !generic: result = weak.Storage.Target; return true;
                case ("set_Target", MetadataType.Void, [{ ParameterType.MetadataType: MetadataType.Object }]) when !generic:
                case ("SetTarget", MetadataType.Void, [{ ParameterType: var setter }]) when generic && Matches(setter, element):
                    weak.Storage.Target = args[0]; return true;
                case ("TryGetTarget", MetadataType.Boolean, [{ ParameterType: ByReferenceType address }])
                                when generic && Matches(address.ElementType, element) && args[0] is VmReference output:
                    var value = weak.Storage.Target;
                    output.Value = value;
                    result = value != null; return true;
                default: return false;
            }
        }
    }
}
