using System.Collections;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const string KeyViewName = DictionaryName + "/KeyCollection";
        private const string ValueViewName = DictionaryName + "/ValueCollection";

        private sealed class DictionaryView(BclDictionary map, bool keys) : IFrameworkValue
        {
            public BclDictionary Map => map;
            public bool Keys => keys;
            public TypeReference Type { get; } = MakeDictionaryNestedType((GenericInstanceType)map.Type, keys ? "KeyCollection" : "ValueCollection", false);
            public TypeReference Element => ((GenericInstanceType)map.Type).GenericArguments[keys ? 0 : 1];
            public IEnumerable<object?> Items => keys ? map.Items.Keys : map.Items.Values;
            public TypeReference CursorType => MakeDictionaryNestedType((GenericInstanceType)Type, "Enumerator", true);
        }

        private static GenericInstanceType MakeDictionaryNestedType(GenericInstanceType parent, string name, bool valueType)
        {
            var nested = new GenericInstanceType(new TypeReference("", name, parent.Module, parent.Scope, valueType)
            {
                DeclaringType = parent.ElementType
            });
            foreach (var argument in parent.GenericArguments)
            {
                nested.GenericArguments.Add(argument);
            }

            return nested;
        }

        private sealed class DictionaryViewCursor(DictionaryView view) : IFrameworkValue
        {
            private Dictionary<object, object?>.Enumerator cursor = view.Map.Items.GetEnumerator();
            private bool positioned;
            public TypeReference Type { get; } = view.CursorType;
            public DictionaryViewCursor Copy() => (DictionaryViewCursor)MemberwiseClone();
            public bool MoveNext() => positioned = cursor.MoveNext();
            public object? Current(ManagedVm vm, bool untyped)
            {
                if (!positioned)
                {
                    if (untyped)
                    {
                        throw new InvalidOperationException();
                    }

                    return vm.Default(view.Element, GenericContext.Empty);
                }
                return CopyElement(vm, view.Element, view.Keys ? cursor.Current.Key : cursor.Current.Value);
            }
            public void Reset()
            {
                IEnumerator boxed = cursor;
                boxed.Reset();
                cursor = (Dictionary<object, object?>.Enumerator)boxed;
                positioned = false;
            }
        }

        private static bool TryDictionaryView(ManagedVm vm, MethodReference method, object? target, object?[] args, out object? result)
        {
            result = null;
            if (!method.HasThis || method.ExplicitThis || method.HasGenericParameters)
            {
                return false;
            }

            var owner = OpenName(method.DeclaringType);
            if (target is DictionaryViewCursor cursor && args.Length == 0 && owner is
                KeyViewName + "/Enumerator" or ValueViewName + "/Enumerator" or EnumeratorName or "System.Collections.IEnumerator" or "System.IDisposable")
            {
                switch (method.Name)
                {
                    case "MoveNext": result = cursor.MoveNext(); return true;
                    case "get_Current": result = cursor.Current(vm, owner == "System.Collections.IEnumerator"); return true;
                    case "Reset": cursor.Reset(); return true;
                    case "Dispose": return true;
                }
            }
            if (target is not DictionaryView view || owner is not (KeyViewName or ValueViewName or CollectionName or
                ReadOnlyCollectionName or EnumerableName or "System.Collections.IEnumerable" or "System.Collections.ICollection"))
            {
                return false;
            }

            switch (method.Name, args.Length)
            {
                case ("GetEnumerator", 0): result = new DictionaryViewCursor(view); return true;
                case ("get_Count", 0): result = view.Map.Items.Count; return true;
                case ("get_IsReadOnly", 0): result = true; return true;
                case ("Add" or "Remove", 1) or ("Clear", 0) when owner == CollectionName: throw new NotSupportedException();
                case ("Contains", 1) when Matches(method.Parameters[0].ParameterType, view.Element):
                    if (view.Keys)
                    {
                        result = view.Map.Items.ContainsKey(args[0] ?? throw new ArgumentNullException("key")); return true;
                    }
                    result = ContainsDictionaryValue(vm, view.Map, view.Element, args[0]); return true;
                case ("CopyTo", 2) when method.Parameters[0].ParameterType is ArrayType || owner == "System.Collections.ICollection":
                    var destination = (Array?)args[0] ?? throw new ArgumentNullException("array");
                    int index = (int)args[1]!;
                    if (destination.Rank != 1 || destination.GetLowerBound(0) != 0)
                    {
                        throw new ArgumentException("Expected a zero-based vector.");
                    }

                    if ((uint)index > (uint)destination.Length)
                    {
                        throw new ArgumentOutOfRangeException(nameof(index));
                    }

                    if (view.Map.Items.Count > destination.Length - index)
                    {
                        throw new ArgumentException("The destination array is too small.");
                    }

                    var element = vm.ArrayElementType(destination) ?? view.Element;
                    foreach (var value in view.Items)
                    {
                        vm.Tick();
                        if (value != null && !vm.IsInstance(value, element, GenericContext.Empty))
                        {
                            throw new ArrayTypeMismatchException();
                        }

                        destination.SetValue(CopyElement(vm, view.Element, value), index++);
                    }
                    return true;
                default: return false;
            }
        }

        private static bool ContainsDictionaryValue(ManagedVm vm, BclDictionary map, TypeReference element, object? searched)
        {
            var equality = new GuestKeyComparer(vm, element);
            foreach (var value in map.Items.Values)
            {
                vm.Tick();
                if (equality.Equals(value, searched)) return true;
            }

            return false;
        }
    }
}
