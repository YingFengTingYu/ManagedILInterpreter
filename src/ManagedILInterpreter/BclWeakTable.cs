using System.Runtime.CompilerServices;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        internal const string WeakTableCallbackName = "System.Runtime.CompilerServices.ConditionalWeakTable`2/CreateValueCallback";
        private sealed record WeakTable(TypeReference Type) : IFrameworkValue
        {
            internal ConditionalWeakTable<object, object?> Entries { get; } = new();
        }

        private static bool TryWeakTable(ManagedVm vm, MethodReference site, object? target, object?[] args, bool construct, out object? result)
        {
            result = null;
            if (!site.HasThis || site.DeclaringType is not GenericInstanceType { GenericArguments.Count: 2 } tableType)
            {
                return false;
            }

            if (construct && site.Name == ".ctor" && args.Length == 0) { result = new WeakTable(tableType); return true; }
            if (target is not WeakTable table || !Matches(table.Type, tableType))
            {
                return false;
            }

            var entries = table.Entries;
            switch (site.Name, args)
            {
                case ("Clear", []): entries.Clear(); return true;
                case ("Add", [var key, var value]): entries.Add(key!, value); return true;
                case ("AddOrUpdate", [var key, var value]): entries.AddOrUpdate(key!, value); return true;
                case ("TryAdd", [var key, var value]): result = entries.TryAdd(key!, value); return true;
                case ("Remove", [var key]): result = entries.Remove(key!); return true;
                case ("Remove", [var key, VmReference removed]):
                    result = entries.Remove(key!, out var old); removed.Value = old; return true;
                case ("TryGetValue", [var key, VmReference slot]):
                    result = entries.TryGetValue(key!, out var found); slot.Value = found; return true;
                case ("GetValue", [var key, BclDelegate factory]):
                    result = entries.GetValue(key!, k => InvokeDelegate(vm, factory, [k])); return true;
                case ("GetOrAdd", [var key, BclDelegate factory]) when OpenName(site.Parameters[1].ParameterType) == "System.Func`2":
                    result = entries.GetValue(key!, k => InvokeDelegate(vm, factory, [k])); return true;
                case ("GetOrAdd", [var key, BclDelegate factory, var argument]):
                    result = entries.GetValue(key!, k => InvokeDelegate(vm, factory, [k, argument])); return true;
                case ("GetOrAdd", [var key, var value]) when Matches(site.Parameters[1].ParameterType, tableType.GenericArguments[1]):
                    result = entries.GetOrAdd(key!, value); return true;
                case ("GetOrCreateValue", [var key]):
                    var valueType = tableType.GenericArguments[1];
                    result = entries.GetValue(key!, _ => ActivateGuest(vm, valueType, uninitialized: false, allowNonPublic: false)!);
                    return true;
            }
            return false;
        }
    }
}
