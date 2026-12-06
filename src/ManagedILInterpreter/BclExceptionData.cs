using System.Collections;
using System.Collections.Specialized;
using System.Runtime.CompilerServices;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        internal const string ExceptionDataDictionaryName = "System.Collections.ListDictionaryInternal";
        private static readonly ConditionalWeakTable<ManagedVm, ConditionalWeakTable<object, ExceptionDataDictionary>> ExceptionDataByVm = new();

        private sealed class ExceptionDataComparer(ManagedVm vm) : IComparer
        {
            public int Compare(object? left, object? right)
            {
                vm.Tick();
                return ObjectKeyEquals(vm, left, right) ? 0 : 1;
            }
        }

        private sealed class ExceptionDataDictionary(TypeReference type, ManagedVm vm) : IFrameworkValue
        {
            public TypeReference Type { get; } = type;
            public ListDictionary Entries { get; } = new(new ExceptionDataComparer(vm));
        }

        private static bool TryExceptionData(ManagedVm vm, MethodReference site, object? target, object?[] args, out object? result)
        {
            result = null;
            if (!site.HasThis || site.ExplicitThis || site.CallingConvention != MethodCallingConvention.Default || site.HasGenericParameters)
            {
                return false;
            }

            if (site.Name == "get_Data" && CapabilityType(site.DeclaringType, "System.Exception") && site.Parameters.Count == 0 &&
                CapabilityType(site.ReturnType, "System.Collections.IDictionary", "System.Collections.NonGeneric") &&
                (target is Exception || target is GuestObject guest && vm.IsGuestAssignable(guest.Type, site.DeclaringType)))
            {
                var module = site.Module;
                var dataType = new TypeReference("System.Collections", "ListDictionaryInternal", module, module.TypeSystem.CoreLibrary);
                var tables = ExceptionDataByVm.GetOrCreateValue(vm);
                result = tables.GetValue(target!, _ => new ExceptionDataDictionary(dataType, vm));
                return true;
            }

            if (target is not ExceptionDataDictionary data || !CapabilityType(site.DeclaringType, site.DeclaringType.FullName, "System.Collections.NonGeneric"))
            {
                return false;
            }

            const string dictionary = "System.Collections.IDictionary::";
            const string collection = "System.Collections.ICollection::";
            var items = data.Entries;
            switch (site.FullName)
            {
                case "System.Object " + dictionary + "get_Item(System.Object)":
                    result = items[args[0]!]; return true;
                case "System.Void " + dictionary + "set_Item(System.Object,System.Object)":
                    if (items.Count == MaxCollectionLength && !items.Contains(args[0]!)) CheckLength(items.Count + 1);
                    items[args[0]!] = args[1]; return true;
                case "System.Void " + dictionary + "Add(System.Object,System.Object)":
                    CheckLength(items.Count + 1); items.Add(args[0]!, args[1]); return true;
                case "System.Void " + dictionary + "Clear()": items.Clear(); return true;
                case "System.Void " + dictionary + "Remove(System.Object)": items.Remove(args[0]!); return true;
                case "System.Boolean " + dictionary + "Contains(System.Object)": result = items.Contains(args[0]!); return true;
                case "System.Boolean " + dictionary + "get_IsFixedSize()":
                case "System.Boolean " + dictionary + "get_IsReadOnly()":
                case "System.Boolean " + collection + "get_IsSynchronized()": result = false; return true;
                case "System.Int32 " + collection + "get_Count()": result = items.Count; return true;
                case "System.Object " + collection + "get_SyncRoot()": result = items.SyncRoot; return true;
                default: return false;
            }
        }
    }
}
