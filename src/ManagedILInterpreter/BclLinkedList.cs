using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const string LinkedListName = "System.Collections.Generic.LinkedList`1";
        private const string LinkedListNodeName = "System.Collections.Generic.LinkedListNode`1";

        private sealed class BclLinkedList(GenericInstanceType type) : LinkedList<BclLinkedListNode>, IFrameworkValue
        {
            public TypeReference Type => type;
            public TypeReference Element => type.GenericArguments[0];
            public GenericInstanceType NodeType { get; } = MakeContract(type.GenericArguments[0], "System.Collections.Generic", "LinkedListNode`1");
            public GuestObject? Derived { get; set; }
            public object Identity => (object?)Derived ?? this;
        }

        private sealed class BclLinkedListNode : IFrameworkValue
        {
            public BclLinkedListNode(GenericInstanceType type, object? value)
            {
                Type = type;
                Element = type.GenericArguments[0];
                Value = value;
                Link = new(this);
            }

            public TypeReference Type { get; }
            public TypeReference Element { get; }
            public LinkedListNode<BclLinkedListNode> Link { get; }
            public object? Value;
        }

        private static bool TryLinkedList(ManagedVm vm, MethodReference site, object? target, object?[] args, bool construct,
            out object? result)
        {
            result = null;
            if (!site.HasThis || site.ExplicitThis || site.HasGenericParameters || site.CallingConvention != MethodCallingConvention.Default)
            {
                return false;
            }

            string owner = OpenName(site.DeclaringType);
            var parameters = site.Parameters;
            var returns = site.ReturnType.MetadataType;
            if (construct && owner is LinkedListName or LinkedListNodeName && site.Name == ".ctor" && returns == MetadataType.Void &&
                site.DeclaringType is GenericInstanceType { GenericArguments.Count: 1 } type)
            {
                var element = type.GenericArguments[0];
                if (owner == LinkedListNodeName)
                {
                    if (parameters.Count != 1 || !Matches(parameters[0].ParameterType, element)) return false;
                    result = CreateLinkedNode(vm, type, args[0]);
                }
                else
                {
                    var list = new BclLinkedList(type);
                    if (parameters.Count == 1 && IsFrameworkGeneric(parameters[0].ParameterType, EnumerableName, element))
                    {
                        var source = args[0] ?? throw new ArgumentNullException("collection");
                        foreach (var value in LinqSource(vm, parameters[0].ParameterType, element, source))
                        {
                            CheckLength(list.Count + 1);
                            list.AddLast(CreateLinkedNode(vm, list.NodeType, value).Link);
                        }
                    }
                    else if (parameters.Count != 0)
                    {
                        return false;
                    }
                    result = list;
                }
                return true;
            }

            if (target is BclLinkedListNode node && IsFrameworkGeneric(site.DeclaringType, LinkedListNodeName, node.Element))
            {
                switch (site.Name, parameters.Count)
                {
                    case ("get_List", 0) when IsFrameworkGeneric(site.ReturnType, LinkedListName, node.Element):
                        result = (node.Link.List as BclLinkedList)?.Identity; return true;
                    case ("get_Next", 0) when Matches(site.ReturnType, node.Type):
                        result = node.Link.Next?.Value; return true;
                    case ("get_Previous", 0) when Matches(site.ReturnType, node.Type):
                        result = node.Link.Previous?.Value; return true;
                    case ("get_Value", 0) when Matches(site.ReturnType, node.Element):
                        result = CopyElement(vm, node.Element, node.Value); return true;
                    case ("set_Value", 1) when returns == MetadataType.Void && Matches(parameters[0].ParameterType, node.Element):
                        node.Value = CopyElement(vm, node.Element, args[0]); return true;
                    case ("get_ValueRef", 0) when site.ReturnType is ByReferenceType address && Matches(address.ElementType, node.Element):
                        result = new VmReference(() => node.Value,
                            value => node.Value = CopyElement(vm, node.Element, vm.ConvertValue(value, node.Element, GenericContext.Empty)),
                            node.Element, node, nameof(BclLinkedListNode.Value));
                        return true;
                }
                return false;
            }

            if (target is not BclLinkedList linked) return false;
            bool concrete = IsFrameworkGeneric(site.DeclaringType, LinkedListName, linked.Element);
            bool mutable = IsFrameworkGeneric(site.DeclaringType, CollectionName, linked.Element);
            bool readOnly = owner == ReadOnlyCollectionName && vm.IsGuestAssignable(linked.Type, site.DeclaringType);
            bool untyped = CapabilityType(site.DeclaringType, "System.Collections.ICollection", "System.Collections.NonGeneric");
            if (!concrete && !mutable && !readOnly && !untyped) return false;

            bool IsNode(TypeReference candidate) => IsFrameworkGeneric(candidate, LinkedListNodeName, linked.Element);
            switch (site.Name, parameters.Count)
            {
                case ("get_Count", 0) when returns == MetadataType.Int32:
                    result = linked.Count; return true;
                case ("get_First", 0) when concrete && IsNode(site.ReturnType):
                    result = linked.First?.Value; return true;
                case ("get_Last", 0) when concrete && IsNode(site.ReturnType):
                    result = linked.Last?.Value; return true;
                case ("get_IsReadOnly", 0) when mutable && returns == MetadataType.Boolean:
                case ("get_IsSynchronized", 0) when untyped && returns == MetadataType.Boolean:
                    result = false; return true;
                case ("get_SyncRoot", 0) when untyped && returns == MetadataType.Object:
                    result = linked.Identity; return true;
                case ("Clear", 0) when (concrete || mutable) && returns == MetadataType.Void:
                    vm.ChargeBlock(linked.Count);
                    linked.Clear(); return true;
                case ("Add", 1) when mutable && returns == MetadataType.Void && Matches(parameters[0].ParameterType, linked.Element):
                    AddLinkedItem(vm, linked, "AddLast", null, args[0]); return true;
                case ("AddFirst" or "AddLast", 1) when concrete && IsNode(site.ReturnType) && Matches(parameters[0].ParameterType, linked.Element):
                    result = AddLinkedItem(vm, linked, site.Name, null, args[0]); return true;
                case ("AddFirst" or "AddLast", 1) when concrete && returns == MetadataType.Void && IsNode(parameters[0].ParameterType):
                    InsertLinkedNode(linked, site.Name, null, RequireLinkedNode(linked, args[0])); return true;
                case ("AddBefore" or "AddAfter", 2) when concrete && IsNode(parameters[0].ParameterType):
                    if (IsNode(site.ReturnType) && Matches(parameters[1].ParameterType, linked.Element))
                    {
                        result = AddLinkedItem(vm, linked, site.Name, RequireAttachedNode(linked, args[0]), args[1]);
                        return true;
                    }
                    if (returns == MetadataType.Void && IsNode(parameters[1].ParameterType))
                    {
                        InsertLinkedNode(linked, site.Name, RequireAttachedNode(linked, args[0]), RequireLinkedNode(linked, args[1]));
                        return true;
                    }
                    return false;
                case ("RemoveFirst", 0) when concrete && returns == MetadataType.Void:
                    linked.RemoveFirst(); return true;
                case ("RemoveLast", 0) when concrete && returns == MetadataType.Void:
                    linked.RemoveLast(); return true;
                case ("Remove", 1) when concrete && returns == MetadataType.Void && IsNode(parameters[0].ParameterType):
                    linked.Remove(RequireAttachedNode(linked, args[0])); return true;
                case ("Contains" or "Remove", 1) when (concrete || mutable) && returns == MetadataType.Boolean && Matches(parameters[0].ParameterType, linked.Element):
                    var found = FindLinkedNode(vm, linked, args[0], reverse: false);
                    if (found != null && site.Name == "Remove") linked.Remove(found.Link);
                    result = found != null; return true;
                case ("Find" or "FindLast", 1) when concrete && IsNode(site.ReturnType) && Matches(parameters[0].ParameterType, linked.Element):
                    result = FindLinkedNode(vm, linked, args[0], reverse: site.Name == "FindLast"); return true;
                case ("CopyTo", 2) when returns == MetadataType.Void && parameters[1].ParameterType.MetadataType == MetadataType.Int32 &&
                    ((concrete || mutable) && parameters[0].ParameterType is ArrayType { IsVector: true } vector && Matches(vector.ElementType, linked.Element) ||
                    untyped && CapabilityType(parameters[0].ParameterType, "System.Array")):
                    CopyLinkedList(vm, linked, args[0], (int)args[1]!, untyped); return true;
                default: return false;
            }
        }

        private static BclLinkedListNode CreateLinkedNode(ManagedVm vm, GenericInstanceType type, object? value)
        {
            vm.Tick();
            return new(type, CopyElement(vm, type.GenericArguments[0], value));
        }

        // The framework names the validation parameter "node" for both the anchor and the new node.
        private static BclLinkedListNode RequireLinkedNode(BclLinkedList list, object? value) => value switch
        {
            BclLinkedListNode node when Matches(list.NodeType, node.Type) => node,
            null => throw new ArgumentNullException("node"),
            _ => throw new InvalidCastException(LinkedListNodeName)
        };

        private static LinkedListNode<BclLinkedListNode> RequireAttachedNode(BclLinkedList list, object? value)
        {
            var node = RequireLinkedNode(list, value).Link;
            if (node.List != list) throw new InvalidOperationException("The node does not belong to this linked list.");
            return node;
        }

        private static BclLinkedListNode AddLinkedItem(ManagedVm vm, BclLinkedList list, string operation,
            LinkedListNode<BclLinkedListNode>? anchor, object? value)
        {
            var node = CreateLinkedNode(vm, list.NodeType, value);
            InsertLinkedNode(list, operation, anchor, node);
            return node;
        }

        private static void InsertLinkedNode(BclLinkedList list, string operation, LinkedListNode<BclLinkedListNode>? anchor,
            BclLinkedListNode node)
        {
            if (node.Link.List != null) throw new InvalidOperationException("The node already belongs to a linked list.");
            CheckLength(list.Count + 1);
            switch (operation)
            {
                case "AddFirst": list.AddFirst(node.Link); break;
                case "AddLast": list.AddLast(node.Link); break;
                case "AddBefore": list.AddBefore(anchor!, node.Link); break;
                case "AddAfter": list.AddAfter(anchor!, node.Link); break;
            }
        }

        private static BclLinkedListNode? FindLinkedNode(ManagedVm vm, BclLinkedList list, object? value, bool reverse)
        {
            var comparer = new GuestKeyComparer(vm, list.Element);
            for (var current = reverse ? list.Last : list.First; current != null; current = reverse ? current.Previous : current.Next)
            {
                if (comparer.Equals(current.Value.Value, value)) return current.Value;
            }
            return null;
        }

        private static void CopyLinkedList(ManagedVm vm, BclLinkedList list, object? destination, int index, bool untyped)
        {
            ArgumentNullException.ThrowIfNull(destination, "array");
            var shape = destination as GuestRectangularArray;
            var array = shape?.Storage ?? destination as Array ?? throw new ArgumentException("Incompatible destination array type.", "array");
            if ((shape?.Rank ?? array.Rank) != 1 || (shape?.LowerBound(0) ?? array.GetLowerBound(0)) != 0)
                throw new ArgumentException("The destination must be a zero-based, one-dimensional array.", "array");

            ArgumentOutOfRangeException.ThrowIfNegative(index);
            if (!untyped && index > array.Length) throw new ArgumentOutOfRangeException(nameof(index));
            if (array.Length - index < list.Count) throw new ArgumentException("The destination array has insufficient space.");

            var element = vm.ArrayElementType(array);
            bool typedDestination = !untyped || shape == null && element != null &&
                vm.IsGuestAssignable(new ArrayType(element), new ArrayType(list.Element));
            if (!typedDestination && (shape != null || array is not object[] || element?.IsValueType == true))
                throw new ArgumentException("Incompatible destination array type.", "array");

            foreach (var node in list)
            {
                vm.Tick();
                var value = typedDestination ? CopyElement(vm, list.Element, node.Value) : vm.Box(node.Value, list.Element);
                if (element != null && !Matches(element, list.Element))
                {
                    if (typedDestination && element.IsValueType)
                    {
                        value = vm.ConvertValue(value, element, GenericContext.Empty);
                    }
                    else if (value != null && !vm.IsInstance(value, element, GenericContext.Empty))
                    {
                        throw ArrayMismatch();
                    }
                }
                try
                {
                    array.SetValue(value, index++);
                }
                catch (InvalidCastException)
                {
                    throw ArrayMismatch();
                }
            }

            Exception ArrayMismatch() => typedDestination ? new ArrayTypeMismatchException() :
                new ArgumentException("Incompatible destination array type.", "array");
        }
    }
}
