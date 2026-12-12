using System.Collections;
using Mono.Cecil;
#if NETSTANDARD2_0
using GuestStackStorage = ManagedILInterpreter.PortableStack<object?>;
#else
using GuestStackStorage = System.Collections.Generic.Stack<object?>;
#endif

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const string StackName = "System.Collections.Generic.Stack`1";
        private const string StackIterator = StackName + "/Enumerator";
        private sealed class GenericStack(GenericInstanceType type, int capacity) : IFrameworkValue
        {
            public TypeReference Type => type;
            public TypeReference Element => type.GenericArguments[0];
            public readonly GuestStackStorage Items = new(capacity);
        }

        private sealed class StackCursor(TypeReference type, GenericStack stack, bool emptyInterface) : IFrameworkValue
        {
            public TypeReference Type => type;
            public TypeReference Element => stack.Element;
            private GuestStackStorage.Enumerator cursor = stack.Items.GetEnumerator();
            public bool MoveNext() => !emptyInterface && cursor.MoveNext();
            public object? Current => cursor.Current;
            public void Dispose() => cursor.Dispose();
            public StackCursor Copy() => (StackCursor)MemberwiseClone();
            public void Reset()
            {
                if (emptyInterface)
                {
                    return;
                }

                IEnumerator boxed = cursor;
                boxed.Reset();
                cursor = (GuestStackStorage.Enumerator)boxed;
            }
        }

        private static bool TryGenericStack(ManagedVm vm, MethodReference site, object? target, object?[] args, bool construct, out object? result)
        {
            result = null;
            if (!site.HasThis || site.ExplicitThis || site.HasGenericParameters || site.CallingConvention != MethodCallingConvention.Default)
            {
                return false;
            }

            string owner = OpenName(site.DeclaringType);
            var p = site.Parameters;
            var returns = site.ReturnType.MetadataType;
            if (construct && owner == StackName && site.DeclaringType is GenericInstanceType { GenericArguments.Count: 1 } type &&
                site.Name == ".ctor" && returns == MetadataType.Void)
            {
                bool sized = p is [{ ParameterType.MetadataType: MetadataType.Int32 }];
                int capacity = sized ? (int)args[0]! : 0;
                CheckLength(capacity);
                var stack = new GenericStack(type, capacity);
                if (p.Count == 1 && IsFrameworkGeneric(p[0].ParameterType, EnumerableName, stack.Element))
                {
                    var source = args[0] ?? throw new ArgumentNullException("collection");
                    foreach (var item in LinqSource(vm, p[0].ParameterType, stack.Element, source))
                    {
                        vm.Tick();
                        CheckLength(stack.Items.Count + 1);
                        stack.Items.Push(CopyElement(vm, stack.Element, item));
                    }
                }
                else if (!sized && p.Count > 0)
                {
                    return false;
                }

                result = stack; return true;
            }
            if (target is StackCursor cursor && p.Count == 0)
            {
                if (owner is StackIterator or EnumeratorName && !vm.IsGuestAssignable(cursor.Type, site.DeclaringType))
                {
                    return false;
                }

                switch (owner, site.Name)
                {
                    case (StackIterator or "System.Collections.IEnumerator", "MoveNext") when returns == MetadataType.Boolean:
                        result = cursor.MoveNext(); return true;
                    case (StackIterator or EnumeratorName, "get_Current") when Matches(site.ReturnType, ((GenericInstanceType)site.DeclaringType).GenericArguments[0]):
                    case ("System.Collections.IEnumerator", "get_Current") when returns == MetadataType.Object:
                        result = CopyElement(vm, cursor.Element, cursor.Current); return true;
                    case (StackIterator or "System.IDisposable", "Dispose") when returns == MetadataType.Void: cursor.Dispose(); return true;
                    case ("System.Collections.IEnumerator", "Reset") when returns == MetadataType.Void: cursor.Reset(); return true;
                }
            }
            if (target is not GenericStack s || owner is not (StackName or EnumerableName or ReadOnlyCollectionName or
                "System.Collections.IEnumerable" or "System.Collections.ICollection") || !vm.IsGuestAssignable(s.Type, site.DeclaringType))
            {
                return false;
            }

            bool concrete = owner == StackName;
            var items = s.Items;
            var element = s.Element;
            switch (site.Name, p.Count)
            {
                case ("get_Count", 0) when owner is StackName or ReadOnlyCollectionName or "System.Collections.ICollection" && returns == MetadataType.Int32:
                    result = items.Count; return true;
                case ("Clear", 0) when concrete && returns == MetadataType.Void: items.Clear(); return true;
                case ("Push", 1) when concrete && returns == MetadataType.Void && Matches(p[0].ParameterType, element):
                    CheckLength(items.Count + 1);
                    items.Push(CopyElement(vm, element, args[0])); return true;
                case ("Pop" or "Peek", 0) when concrete && Matches(site.ReturnType, element):
                    result = CopyElement(vm, element, site.Name == "Pop" ? items.Pop() : items.Peek()); return true;
                case ("TryPop" or "TryPeek", 1) when concrete && returns == MetadataType.Boolean && p[0].ParameterType is ByReferenceType slot && Matches(slot.ElementType, element):
                    bool found = site.Name == "TryPop" ? items.TryPop(out var item) : items.TryPeek(out item);
                    ((VmReference)args[0]!).Value = found ? CopyElement(vm, element, item) : vm.Default(element, GenericContext.Empty);
                    result = found; return true;
                case ("Contains", 1) when concrete && returns == MetadataType.Boolean && Matches(p[0].ParameterType, element):
                    var equality = new GuestKeyComparer(vm, element);
                    foreach (var value in items)
                    {
                        vm.Tick();
                        if (equality.Equals(value, args[0])) { result = true; return true; }
                    }
                    result = false; return true;
                case ("EnsureCapacity", 1) when concrete && returns == MetadataType.Int32 && p[0].ParameterType.MetadataType == MetadataType.Int32:
                    int capacity = (int)args[0]!;
                    CheckLength(capacity); result = items.EnsureCapacity(capacity); return true;
                case ("TrimExcess", 0) when concrete && returns == MetadataType.Void: items.TrimExcess(); return true;
                case ("GetEnumerator", 0) when concrete && IsFrameworkGeneric(site.ReturnType, StackIterator, element) ||
                    owner == EnumerableName && IsFrameworkGeneric(site.ReturnType, EnumeratorName, ((GenericInstanceType)site.DeclaringType).GenericArguments[0]) ||
                    owner == "System.Collections.IEnumerable" && site.ReturnType.FullName == "System.Collections.IEnumerator":
                    result = new StackCursor(concrete ? site.ReturnType : MakeContract(element, "System.Collections.Generic", "IEnumerator`1"),
                        s, !concrete && items.Count == 0); return true;
                case ("ToArray", 0) when concrete && site.ReturnType is ArrayType { IsVector: true } vector && Matches(vector.ElementType, element):
                    var array = vm.NewArray(element, GenericContext.Empty, items.Count);
                    CopyTo(array, 0); result = array; return true;
                case ("CopyTo", 2) when returns == MetadataType.Void && p[1].ParameterType.MetadataType == MetadataType.Int32 &&
                    (concrete && p[0].ParameterType is ArrayType { IsVector: true } dest && Matches(dest.ElementType, element) ||
                    owner == "System.Collections.ICollection" && p[0].ParameterType.FullName == "System.Array"):
                    CopyTo((Array?)args[0] ?? throw new ArgumentNullException("array"), (int)args[1]!); return true;
                default: return false;
            }
            void CopyTo(Array array, int offset)
            {
                PortableHostGuards.ThrowIfNegative(offset);
                if (offset > array.Length)
                {
                    throw new ArgumentOutOfRangeException(nameof(offset));
                }

                if (array.Rank != 1 || array.GetLowerBound(0) != 0 || items.Count > array.Length - offset)
                {
                    throw new ArgumentException("The destination must be a zero-based vector with room for the stack.");
                }

                var destination = vm.ArrayElementType(array);
                foreach (var value in items)
                {
                    vm.Tick();
                    if (value != null && destination != null && !Matches(element, destination) && !vm.IsInstance(value, destination, GenericContext.Empty))
                    {
                        throw new ArrayTypeMismatchException();
                    }

                    array.SetValue(CopyElement(vm, element, value), offset++);
                }
            }
        }
    }
}
