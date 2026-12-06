using System.Collections;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        internal const string DictionaryEntryName = "System.Collections.DictionaryEntry";
        private const string DictionaryEnumeratorName = "System.Collections.IDictionaryEnumerator";
        private const string UntypedDictionaryName = "System.Collections.IDictionary";

        internal static bool IsDictionaryEntry(TypeReference type) =>
            type.FullName == DictionaryEntryName &&
            FrameworkTypeDefinition(type) is { Module.Assembly.Name.Name: "System.Private.CoreLib" };

        private sealed class DictionaryEntryCursor(BclDictionary map, GenericInstanceType type) : IFrameworkValue
        {
            private Dictionary<object, object?>.Enumerator cursor =
                (Dictionary<object, object?>.Enumerator)((IDictionary)map.Items).GetEnumerator();
            public TypeReference Type { get; } = MakeDictionaryNestedType(type, "Enumerator", true);
            internal GenericInstanceType Pair { get; } = PairType(type);

            internal DictionaryEntryCursor Copy() => (DictionaryEntryCursor)MemberwiseClone();
            internal bool MoveNext() => cursor.MoveNext();
            internal void Dispose() => cursor.Dispose();
            internal void Reset()
            {
                IEnumerator boxed = cursor;
                boxed.Reset();
                cursor = (Dictionary<object, object?>.Enumerator)boxed;
            }

            internal DictionaryEntry ReadEntry(ManagedVm vm)
            {
                var entry = ((IDictionaryEnumerator)cursor).Entry;
                return new DictionaryEntry(vm.Box(entry.Key, type.GenericArguments[0])!,
                    vm.Box(entry.Value, type.GenericArguments[1]));
            }

            internal BclPair ReadPair(ManagedVm vm) => new(Pair,
                CopyElement(vm, type.GenericArguments[0], cursor.Current.Key) ?? vm.Default(type.GenericArguments[0], GenericContext.Empty),
                CopyElement(vm, type.GenericArguments[1], cursor.Current.Value) ?? vm.Default(type.GenericArguments[1], GenericContext.Empty));
        }

        private static bool TryUntypedDictionary(ManagedVm vm, MethodReference site, object? target, out object? result)
        {
            result = null;
            bool constructCursor = target is BclDictionary && site.DeclaringType.FullName == UntypedDictionaryName;
            if (!constructCursor && target is not DictionaryEntryCursor)
            {
                return false;
            }
            if (site.HasParameters || !site.HasThis || !IsPublicCollectionMember(vm, site))
            {
                return false;
            }
            if (target is BclDictionary { Type: GenericInstanceType type } map && site.Name == "GetEnumerator")
            {
                result = new DictionaryEntryCursor(map, type);
                return true;
            }
            if (target is not DictionaryEntryCursor cursor || !vm.IsGuestAssignable(cursor.Type, site.DeclaringType))
            {
                return false;
            }

            switch (OpenName(site.DeclaringType), site.Name)
            {
                case (DictionaryEnumeratorName, "get_Entry") or ("System.Collections.IEnumerator", "get_Current"):
                    result = cursor.ReadEntry(vm); return true;
                case (DictionaryEnumeratorName, "get_Key"): result = cursor.ReadEntry(vm).Key; return true;
                case (DictionaryEnumeratorName, "get_Value"): result = cursor.ReadEntry(vm).Value; return true;
                case (EnumeratorName or DictionaryName + "/Enumerator", "get_Current"):
                    result = cursor.ReadPair(vm); return true;
                case ("System.Collections.IEnumerator" or DictionaryName + "/Enumerator", "MoveNext"):
                    result = cursor.MoveNext(); return true;
                case ("System.Collections.IEnumerator", "Reset"): cursor.Reset(); return true;
                case ("System.IDisposable" or DictionaryName + "/Enumerator", "Dispose"): cursor.Dispose(); return true;
                default: return false;
            }
        }

        private static bool TryDictionaryEntry(ManagedVm vm, MethodReference site, object? target, object?[] args,
            bool construct, out object? result)
        {
            result = null;
            if (!IsDictionaryEntry(site.DeclaringType) || !site.HasThis || !IsPublicCollectionMember(vm, site))
            {
                return false;
            }

            var address = target as VmReference;
            if (site.Name == ".ctor")
            {
                var entry = new DictionaryEntry(args[0]!, args[1]);
                if (construct) result = entry;
                else if (address != null) address.Value = entry;
                else return false;
                return true;
            }

            if ((address != null ? address.Value : target) is not DictionaryEntry value)
            {
                return false;
            }
            switch (site.Name)
            {
                case "get_Key": result = value.Key; return true;
                case "get_Value": result = value.Value; return true;
                case "set_Key" when address != null:
                    value.Key = args[0]!; address.Value = value; return true;
                case "set_Value" when address != null:
                    value.Value = args[0]; address.Value = value; return true;
                case "Deconstruct" when args is [VmReference key, VmReference element]:
                    key.Value = value.Key; element.Value = value.Value; return true;
                default: return false;
            }
        }
    }
}
