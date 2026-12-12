using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const string SpanName = "System.Span`1";
        private const string ReadOnlySpanName = "System.ReadOnlySpan`1";
        private const string SpanEnumeratorName = SpanName + "/Enumerator";
        private const string ReadOnlyEnumeratorName = ReadOnlySpanName + "/Enumerator";

        internal static bool IsSpanType(TypeReference type) => type is GenericInstanceType { GenericArguments.Count: 1 } &&
            OpenName(type) is SpanName or ReadOnlySpanName && ScalarPlatformType(type);

        internal static bool IsSpanLikeType(TypeReference type) => type is GenericInstanceType { GenericArguments.Count: 1 } &&
            OpenName(type) is SpanName or ReadOnlySpanName or SpanEnumeratorName or ReadOnlyEnumeratorName && ScalarPlatformType(type);

        internal static bool IsSpanReference(MethodReference method) =>
            method is GenericInstanceMethod { GenericArguments.Count: 1, ElementMethod.GenericParameters.Count: 1 } generic &&
            method.Name == "GetReference" && !method.HasThis && !method.ExplicitThis &&
            method.CallingConvention == MethodCallingConvention.Generic &&
            method.DeclaringType.FullName == "System.Runtime.InteropServices.MemoryMarshal" && FrameworkTypeDefinition(method.DeclaringType) != null &&
            method.Parameters is [{ ParameterType: GenericInstanceType { IsValueType: true } input }] &&
            IsSpanType(input) && FrameworkTypeDefinition(input) != null && IsElement(input.GenericArguments[0], generic) &&
            method.ReturnType is ByReferenceType result && IsElement(result.ElementType, generic);

        private static bool IsElement(TypeReference type, GenericInstanceMethod generic) =>
            type is GenericParameter { Type: GenericParameterType.Method, Position: 0 } item && item.Owner == generic.ElementMethod;

        // Roslyn uses these two methods to initialize a List<T> collection expression.
        // Only the modeled list is exposed. No access to the host list's backing array.
        internal static bool IsListMarshal(MethodReference method)
        {
            if (method.Name is not ("AsSpan" or "SetCount") || method.HasThis || method.ExplicitThis ||
                method is not GenericInstanceMethod { GenericArguments.Count: 1, ElementMethod.GenericParameters.Count: 1 } generic ||
                method.CallingConvention != MethodCallingConvention.Generic ||
                method.DeclaringType.FullName != "System.Runtime.InteropServices.CollectionsMarshal" ||
                FrameworkTypeDefinition(method.DeclaringType) == null ||
                method.Parameters is not [{ ParameterType: GenericInstanceType { GenericArguments: [var item] } list }, ..] ||
                OpenName(list) != ListName || !IsElement(item, generic) || FrameworkTypeDefinition(list) == null)
                return false;
            return method.Name == "SetCount"
                ? method.Parameters.Count == 2 && CapabilityType(method.Parameters[1].ParameterType, "System.Int32") &&
                    CapabilityType(method.ReturnType, "System.Void")
                : method.Parameters.Count == 1 && method.ReturnType is GenericInstanceType { IsValueType: true } span &&
                    OpenName(span) == SpanName && IsSpanType(span) && IsElement(span.GenericArguments[0], generic);
        }

        internal static object? ListMarshal(ManagedVm vm, MethodReference method, GenericContext bindings, object?[] args)
        {
            var element = bindings.Methods[0];
            var list = args[0] as BclList;
            if (args[0] != null && (list == null || !Matches(list.Type, vm.ResolveType(method.Parameters[0].ParameterType, bindings))))
                throw new InvalidCastException();
            if (method.Name == "AsSpan")
                return new BclSpan((GenericInstanceType)vm.ResolveType(method.ReturnType, bindings), list, 0, list?.Items.Count ?? 0);
            if (list == null) throw new ArgumentNullException("list");
            int count = (int)args[1]!;
            CheckLength(count);
            list.Version++;
            if (count < list.Items.Count) list.Items.RemoveRange(count, list.Items.Count - count);
            while (list.Items.Count < count)
            {
                vm.Tick();
                list.Items.Add(vm.Default(element, GenericContext.Empty));
            }
            return null;
        }

        internal static VmReference? SpanReference(ManagedVm vm, MethodReference method, GenericContext bindings, object?[] args)
        {
            if (args is not [BclSpan source] || !Matches(source.Type, vm.ResolveType(method.Parameters[0].ParameterType, bindings)))
            {
                throw new VmFaultException("Expected a matching guest span for MemoryMarshal.GetReference.");
            }

            return source.Reference(vm);
        }

        internal static bool IsSpanCast(MethodReference method)
        {
            int arity = method.Name == "AsBytes" ? 1 : 2;
            if (method is not GenericInstanceMethod cast || method.Name is not ("Cast" or "AsBytes") ||
                cast.GenericArguments.Count != arity || cast.ElementMethod.GenericParameters.Count != arity ||
                method.HasThis || method.ExplicitThis || method.CallingConvention != MethodCallingConvention.Generic ||
                method.DeclaringType.FullName != "System.Runtime.InteropServices.MemoryMarshal" ||
                FrameworkTypeDefinition(method.DeclaringType) == null ||
                method.Parameters is not [{ ParameterType: GenericInstanceType input }] ||
                method.ReturnType is not GenericInstanceType output || !FrameworkSpan(input) || !FrameworkSpan(output) ||
                OpenName(input) != OpenName(output))
            {
                return false;
            }

            return input.GenericArguments[0] is GenericParameter { Type: GenericParameterType.Method, Position: 0 } &&
                (arity == 1 ? output.GenericArguments[0].MetadataType == MetadataType.Byte && ScalarPlatformType(output.GenericArguments[0]) :
                    output.GenericArguments[0] is GenericParameter { Type: GenericParameterType.Method, Position: 1 });

            static bool FrameworkSpan(GenericInstanceType span) => span.IsValueType && IsSpanType(span) && FrameworkTypeDefinition(span) != null;
        }

        internal static object CastSpan(ManagedVm vm, MethodReference method, GenericContext bindings, object?[] args)
        {
            var output = (GenericInstanceType)vm.ResolveType(method.ReturnType, bindings);
            var from = bindings.Methods[0];
            var to = output.GenericArguments[0];
            if (args is not [BclSpan source] || !Matches(source.Type, vm.ResolveType(method.Parameters[0].ParameterType, bindings)))
            {
                throw new VmFaultException($"Expected a matching guest span for MemoryMarshal.{method.Name}.");
            }

            if (ContainsSpanReferences(vm, from, 0) || ContainsSpanReferences(vm, to, 0))
            {
                throw new ArgumentException("Cannot cast a span whose element types contain managed references.");
            }
            if (source.Storage == null || Matches(from, to))
            {
                return source with { SpanType = output };
            }

            int fromSize = vm.MemorySize(from);
            int toSize = vm.MemorySize(to);
            int length = checked((int)((long)source.Length * fromSize / toSize));
            // Retain the source address even when the target view has no full elements.
            var address = vm.AsPointer(source.Reference(vm));
            long extent = (long)length * toSize;
            if (source.ReadOnly && source.Storage is string text && source.Start + source.Length == text.Length &&
                fromSize == sizeof(char) && toSize == sizeof(char))
            {
                // A same-width view of a string suffix can be pinned as a NUL-terminated UTF-16 sequence.
                extent += sizeof(char);
            }
            var window = address.Restrict(extent);
            return new BclSpan(output, window, 0, length, toSize);
        }

        internal static bool InvalidSpanConversion(object value, TypeReference destination) =>
            value is BclSpan or SpanCursor && !Matches(((IFrameworkValue)value).Type, destination);

        internal static object? SpanBacking(object? value) => value switch
        {
            BclSpan descriptor => descriptor.Storage,
            SpanCursor cursor => cursor.Storage,
            _ => null
        };

        internal static object? DefaultSpan(TypeReference type)
        {
            if (!IsSpanLikeType(type))
            {
                return null;
            }

            var generic = (GenericInstanceType)type;
            if (IsSpanType(type))
            {
                return new BclSpan(generic, null, 0, 0);
            }

            var parent = new GenericInstanceType(new TypeReference("System",
                            OpenName(type) == SpanEnumeratorName ? "Span`1" : "ReadOnlySpan`1", type.Module, type.Scope, true));
            parent.GenericArguments.Add(generic.GenericArguments[0]);
            return new SpanCursor(generic, new BclSpan(parent, null, 0, 0));
        }

        // Copying the descriptor leaves it pointing at the same storage. The VM's refs
        // address individual elements without putting a CLR byref on its evaluation stack.
        private sealed record BclSpan(GenericInstanceType SpanType, object? Storage, int Start, int Length, int Stride = 0) : IFrameworkValue
        {
            public TypeReference Type => SpanType;
            public TypeReference Element => SpanType.GenericArguments[0];
            public bool ReadOnly => OpenName(Type) == ReadOnlySpanName;

            public BclSpan Slice(int start, int length)
            {
                if ((uint)start > (uint)Length || (uint)length > (uint)(Length - start))
                {
                    throw new ArgumentOutOfRangeException();
                }

                return this with { Start = Start + start, Length = length };
            }

            public VmReference Address(ManagedVm vm, int relative)
            {
                if ((uint)relative >= (uint)Length)
                {
                    throw new IndexOutOfRangeException();
                }

                return BackingAddress(vm, Start + relative, ReadOnly, allowEnd: false);
            }

            // The reference inherits the permissions of the backing, independently of the view.
            public VmReference? Reference(ManagedVm vm) => Storage == null ? null : BackingAddress(vm, Start, false, allowEnd: true);

            private VmReference BackingAddress(ManagedVm vm, int index, bool readOnly, bool allowEnd)
            {
                if (Storage is string text)
                {
                    var pointer = vm.StringData(text, readOnly: true).Add((long)index * sizeof(char));
                    return new VmReference(() => text[index], _ => throw Immutable(), Element, pointer.Owner, pointer.Offset,
                        () => pointer, readOnly: true);
                }
                if (Storage is VmPointer block)
                {
                    return vm.MemoryAddress(block.Add((long)index * Stride), Element, readOnly);
                }

                var address = Storage switch
                {
                    BclList list => new VmReference(() => list.Items[index],
                        v => list.Items[index] = vm.ConvertValue(v, Element, GenericContext.Empty),
                        Element, list, index),
                    Array array when allowEnd =>
                        new ArrayData(vm, array, vm.ArrayElementType(array) ?? Element).Address(Element, index, 0),
                    Array array => new VmReference(() => array.GetValue(index),
                        v => array.SetValue(vm.ConvertValue(CopyElement(vm, Element, v), Element, GenericContext.Empty), index),
                        Element, array, index),
                    VmInlineBuffer inline => inline.Address(index, readOnly, allowEnd),
                    VmReference slot when index == 0 => slot,
                    VmReference slot when allowEnd && index == 1 => vm.OnePast(slot, Element),
                    _ => throw new VmFaultException("Span has no addressable storage.")
                };
                if (!readOnly)
                {
                    return address;
                }

                return new VmReference(() => CopyElement(vm, Element, address.Value), _ => throw Immutable(),
                    Element, address.Owner, address.Location, () => vm.AsPointer(address) with { ReadOnly = true }, readOnly: true);
            }

            private static VmFaultException Immutable() => new("Cannot write through a read-only span.");
        }

        private sealed class SpanCursor(TypeReference type, BclSpan span) : IFrameworkValue
        {
            internal object? Storage => span.Storage;
            private int index = -1;
            public TypeReference Type => type;
            public TypeReference Element => span.Element;
            public SpanCursor Copy() => (SpanCursor)MemberwiseClone();
            public VmReference Current(ManagedVm vm) => span.Address(vm, index);
            public bool MoveNext()
            {
                if (index + 1 >= span.Length)
                {
                    return false;
                }

                index++;
                return true;
            }
        }

        private static bool TrySpan(ManagedVm vm, MethodReference method, object? target, object?[] args, bool construct, out object? result)
        {
            result = null;
            var owner = OpenName(method.DeclaringType);
            if (owner is not (SpanName or ReadOnlySpanName or SpanEnumeratorName or ReadOnlyEnumeratorName or
                "System.Runtime.CompilerServices.RuntimeHelpers" or "System.MemoryExtensions" or "System.String" or "System.Object") ||
                method.ExplicitThis || !ScalarPlatformType(method.DeclaringType))
            {
                return false;
            }

            var name = method.Name;
            var p = method.Parameters;
            var receiver = target is VmReference slot ? slot.Value : target;
            if (owner == "System.MemoryExtensions" && name is "IndexOf" or "LastIndexOf" or "IndexOfAnyExcept" or "LastIndexOfAnyExcept" or
                "ContainsAnyExcept" or "TrimStart" or "TrimEnd" or "Trim" &&
                TrySpanSearch(vm, method, args, out result)) return true;
            if (owner == "System.MemoryExtensions" && name == "SequenceEqual" && !method.HasThis &&
                method is GenericInstanceMethod { GenericArguments.Count: 1 } sequence && method.ReturnType.MetadataType == MetadataType.Boolean &&
                args is [BclSpan left, BclSpan right, ..] && p.Count is 2 or 3)
            {
                var item = sequence.GenericArguments[0];
                if (!(IsFrameworkGeneric(p[0].ParameterType, SpanName, item) || IsFrameworkGeneric(p[0].ParameterType, ReadOnlySpanName, item)) ||
                    !IsFrameworkGeneric(p[1].ParameterType, ReadOnlySpanName, item) || !Matches(left.Type, p[0].ParameterType) ||
                    !Matches(right.Type, p[1].ParameterType) || p.Count == 3 && !IsFrameworkGeneric(p[2].ParameterType, EqualityInterface, item))
                {
                    return false;
                }

                if (left.Length != right.Length) { result = false; return true; }
                var comparer = p.Count == 2 ? new GuestKeyComparer(vm, item) : ResolveEqualityComparer(vm, item, p[2].ParameterType, args[2]);
                for (int i = 0; i < left.Length; i++)
                {
                    vm.Tick();
                    if (!comparer.Equals(left.Address(vm, i).Value, right.Address(vm, i).Value)) { result = false; return true; }
                }
                result = true;
                return true;
            }
            if (owner == "System.MemoryExtensions" && name == "Reverse" && !method.HasThis &&
                method is GenericInstanceMethod { GenericArguments: [var reverseElement], ElementMethod.GenericParameters.Count: 1 } &&
                method.ReturnType.MetadataType == MetadataType.Void && p is [{ ParameterType: var parameter }] &&
                IsFrameworkGeneric(parameter, SpanName, reverseElement) && args is [BclSpan writable] && Matches(writable.Type, parameter))
            {
                for (int start = 0, end = writable.Length - 1; start < end; start++, end--)
                {
                    vm.Tick();
                    var startAddress = writable.Address(vm, start);
                    var endAddress = writable.Address(vm, end);
                    var first = CopyElement(vm, reverseElement, startAddress.Value);
                    startAddress.Value = endAddress.Value;
                    endAddress.Value = first;
                }
                return true;
            }
            if (construct && owner == "System.String" && name == ".ctor" && method.HasThis && method.ReturnType.MetadataType == MetadataType.Void &&
                args is [BclSpan characters] && characters.ReadOnly && characters.Element.MetadataType == MetadataType.Char &&
                Matches(characters.Type, p[0].ParameterType))
            {
                result = vm.TrackConstructedString(SpanText(vm, characters)); return true;
            }
            if (owner == "System.Runtime.CompilerServices.RuntimeHelpers" && name == "CreateSpan" && !method.HasThis &&
                method is GenericInstanceMethod { GenericArguments.Count: 1 } literal && args is [var handle] &&
                p[0].ParameterType.FullName == "System.RuntimeFieldHandle" && ScalarPlatformType(p[0].ParameterType) &&
                IsFrameworkGeneric(method.ReturnType, ReadOnlySpanName, literal.GenericArguments[0]))
            {
                var item = literal.GenericArguments[0];
                if (!item.IsPrimitive)
                {
                    throw new ArgumentException("Expected a primitive span element.");
                }

                if (RvaFieldFromHandle(vm, handle) is not { } rva)
                {
                    throw new ArgumentException("Expected a package-local RVA field.");
                }

                int stride = vm.MemorySize(item);
                var data = vm.RvaFieldView(rva);
                CheckLength(data.Length / stride);
                result = new BclSpan((GenericInstanceType)method.ReturnType, data, 0, data.Length / stride, stride);
                return true;
            }
            if (receiver is SpanCursor cursor && method.HasThis && Matches(method.DeclaringType, cursor.Type) && args.Length == 0)
            {
                if (name == "MoveNext" && method.ReturnType.MetadataType == MetadataType.Boolean) { result = cursor.MoveNext(); return true; }
                if (name == "get_Current" && method.ReturnType is ByReferenceType current && Matches(current.ElementType, cursor.Element))
                {
                    result = cursor.Current(vm); return true;
                }
                return false;
            }
            if (receiver is BclSpan asText && method.FullName == "System.String System.Object::ToString()" && method.HasThis)
            {
                result = SpanText(vm, asText); return true;
            }
            if (!method.HasThis && (name == "AsSpan" && owner == "System.MemoryExtensions" || name == "op_Implicit" && owner == "System.String") &&
                method.ReturnType is GenericInstanceType output && IsSpanType(output) && p.Count is >= 1 and <= 3 &&
                (p.Skip(1).All(x => x.ParameterType.MetadataType == MetadataType.Int32) ||
                 name == "AsSpan" && p.Count == 2 && (CapabilityType(p[1].ParameterType, "System.Index") ||
                     CapabilityType(p[1].ParameterType, "System.Range"))))
            {
                BclSpan view;
                if (p[0].ParameterType.MetadataType == MetadataType.String && OpenName(output) == ReadOnlySpanName &&
                    output.GenericArguments[0].MetadataType == MetadataType.Char && method is not GenericInstanceMethod)
                {
                    var text = (string?)args[0];
                    view = new(output, text, 0, text?.Length ?? 0);
                }
                else if (method is GenericInstanceMethod { GenericArguments.Count: 1 } ext && OpenName(output) == SpanName &&
                    Matches(ext.GenericArguments[0], output.GenericArguments[0]) && ArrayParameter(p[0].ParameterType, output.GenericArguments[0]))
                {
                    view = ArraySpan(vm, output, (Array?)args[0]);
                }
                else
                {
                    return false;
                }

                if (args is [_, System.Range bounds])
                {
                    if (view.Storage == null && !bounds.Equals(default(System.Range)))
                        throw new ArgumentNullException(view.ReadOnly ? "text" : "array");
                    var (start, length) = bounds.GetOffsetAndLength(view.Length);
                    result = view.Slice(start, length);
                }
                else if (args is [_, Index index])
                {
                    if (view.Storage == null && !index.Equals(Index.Start) && !view.ReadOnly)
                        throw new ArgumentNullException("array");
                    int start = index.GetOffset(view.Length);
                    if (view.ReadOnly && (view.Storage == null && !index.Equals(Index.Start) || (uint)start > (uint)view.Length))
                        throw new ArgumentOutOfRangeException("startIndex");
                    result = view.Slice(start, unchecked(view.Length - start));
                }
                else result = Range(view, args);
                return true;
            }
            if (method.DeclaringType is not GenericInstanceType type || !IsSpanType(type) || method.HasGenericParameters)
            {
                return false;
            }

            var element = type.GenericArguments[0];
            if (!method.HasThis)
            {
                if (name == "get_Empty" && args.Length == 0 && Matches(method.ReturnType, type))
                {
                    result = DefaultSpan(type); return true;
                }
                if (name == "op_Implicit" && args.Length == 1 && ArrayParameter(p[0].ParameterType, element) && Matches(method.ReturnType, type))
                {
                    result = ArraySpan(vm, type, (Array?)args[0]); return true;
                }
                if (name == "op_Implicit" && args is [BclSpan input] && OpenName(type) == SpanName &&
                    Matches(input.Type, type) && Matches(p[0].ParameterType, type) &&
                    IsFrameworkGeneric(method.ReturnType, ReadOnlySpanName, element))
                {
                    result = input with { SpanType = (GenericInstanceType)method.ReturnType }; return true;
                }
                return false;
            }
            if (name == ".ctor" && method.ReturnType.MetadataType == MetadataType.Void && (construct || target is VmReference))
            {
                BclSpan created;
                if (p.Count is 1 or 3 && ArrayParameter(p[0].ParameterType, element) && p.Skip(1).All(x => x.ParameterType.MetadataType == MetadataType.Int32))
                {
                    created = Range(ArraySpan(vm, type, (Array?)args[0]), args);
                }
                else if (p.Count == 2 && p[0].ParameterType is PointerType { ElementType.MetadataType: MetadataType.Void } &&
                                    p[1].ParameterType.MetadataType == MetadataType.Int32)
                {
                    if (ContainsSpanReferences(vm, element, 0))
                    {
                        throw new ArgumentException("Cannot construct a pointer-backed span containing references.");
                    }

                    var length = (int)args[1]!;
                    PortableHostGuards.ThrowIfNegative(length);
                    int stride = vm.MemorySize(element);
                    if (length == 0 && (args[0] is null || args[0] is nint zero && zero == 0))
                    {
                        created = new(type, null, 0, 0);
                    }
                    else
                    {
                        var pointer = vm.AsPointer(args[0]);
                        if (!pointer.CanAccess((long)length * stride))
                        {
                            throw new VmFaultException("Span exceeds the guest memory region.");
                        }

                        created = new(type, pointer, 0, length, stride);
                    }
                }
                else if (p.Count == 1 && p[0].ParameterType is ByReferenceType byref && Matches(byref.ElementType, element) &&
                    args[0] is VmReference single)
                {
                    created = new(type, single, 0, 1);
                }
                else
                {
                    return false;
                }

                if (construct)
                {
                    result = created;
                }
                else
                {
                    ((VmReference)target!).Value = created;
                }

                return true;
            }
            if (receiver is not BclSpan span || !Matches(span.Type, type))
            {
                return false;
            }

            var returns = method.ReturnType.MetadataType;
            switch (name, args.Length)
            {
                case ("GetEnumerator", 0) when IsFrameworkGeneric(method.ReturnType, span.ReadOnly ? ReadOnlyEnumeratorName : SpanEnumeratorName, element):
                    result = new SpanCursor(method.ReturnType, span); return true;
                case ("get_Length", 0) when returns == MetadataType.Int32: result = span.Length; return true;
                case ("get_IsEmpty", 0) when returns == MetadataType.Boolean: result = span.Length == 0; return true;
                case ("get_Item", 1) when p[0].ParameterType.MetadataType == MetadataType.Int32 && method.ReturnType is ByReferenceType item &&
                    Matches(item.ElementType, element):
                    result = span.Address(vm, (int)args[0]!); return true;
                case ("GetPinnableReference", 0) when method.ReturnType is ByReferenceType pin && Matches(pin.ElementType, element):
                    result = span.Length == 0 ? null : span.Address(vm, 0); return true;
                case ("Slice", 1 or 2) when Matches(method.ReturnType, type) && p.All(x => x.ParameterType.MetadataType == MetadataType.Int32):
                    int start = (int)args[0]!;
                    result = span.Slice(start, args.Length == 1 ? unchecked(span.Length - start) : (int)args[1]!); return true;
                case ("Clear", 0) when !span.ReadOnly && returns == MetadataType.Void:
                case ("Fill", 1) when !span.ReadOnly && returns == MetadataType.Void && Matches(p[0].ParameterType, element):
                    var value = args.Length == 0 ? vm.Default(element, GenericContext.Empty) : args[0];
                    for (int i = 0; i < span.Length; i++) { vm.Tick(); span.Address(vm, i).Value = CopyElement(vm, element, value); }
                    return true;
                case ("TryCopyTo", 1) when returns == MetadataType.Boolean:
                case ("CopyTo", 1) when returns == MetadataType.Void:
                    if (!IsFrameworkGeneric(p[0].ParameterType, SpanName, element) || args[0] is not BclSpan dest ||
                        !Matches(dest.Type, p[0].ParameterType))
                    {
                        return false;
                    }

                    if (span.Length > dest.Length)
                    {
                        if (name == "CopyTo")
                        {
                            throw new ArgumentException("The destination span is too short.");
                        }

                        result = false; return true;
                    }
                    CopySpan(vm, span, dest);
                    if (name == "TryCopyTo")
                    {
                        result = true;
                    }

                    return true;
                case ("ToArray", 0) when ArrayParameter(method.ReturnType, element):
                    if (span.Length == 0)
                    {
                        result = vm.EmptyArray(element, GenericContext.Empty);
                        return true;
                    }

                    var copy = vm.NewArray(element, GenericContext.Empty, span.Length);
                    for (int i = 0; i < span.Length; i++) { vm.Tick(); copy.SetValue(CopyElement(vm, element, span.Address(vm, i).Value), i); }
                    result = copy; return true;
                case ("ToString", 0) when returns == MetadataType.String: result = SpanText(vm, span); return true;
            }
            return false;
        }

        private static bool ArrayParameter(TypeReference type, TypeReference element) =>
            type is ArrayType { IsVector: true } array && Matches(array.ElementType, element);

        internal static bool ContainsSpanReferences(ManagedVm vm, TypeReference type, int depth)
        {
            if (depth > 64)
            {
                throw new VmFaultException("Invalid recursive span element type.");
            }

            if (type is PointerType or FunctionPointerType)
            {
                return false;
            }

            if (!type.IsValueType || type is ByReferenceType)
            {
                return true;
            }

            if (type.IsPrimitive || type.MetadataType is MetadataType.IntPtr or MetadataType.UIntPtr)
            {
                return false;
            }

            if (vm.InlineShape(type) is { } inline)
            {
                return ContainsSpanReferences(vm, inline.Element, depth + 1);
            }

            if ((vm.FindGuestType(type) ?? FrameworkTypeDefinition(type)) is not { IsEnum: false } definition)
            {
                return false;
            }

            var context = GenericContext.For(type);
            foreach (var field in definition.Fields)
            {
                vm.Tick();
                if (!field.IsStatic && ContainsSpanReferences(vm, vm.ResolveType(field.FieldType, context), depth + 1))
                {
                    return true;
                }
            }
            return false;
        }

        private static BclSpan ArraySpan(ManagedVm vm, GenericInstanceType type, Array? array)
        {
            var element = type.GenericArguments[0];
            if (array != null && (array.Rank != 1 || vm.ArrayElementType(array) is not { } actual ||
                !(Matches(actual, element) || OpenName(type) == ReadOnlySpanName && !actual.IsValueType && !element.IsValueType &&
                  vm.IsGuestAssignable(actual, element))))
            {
                throw new ArrayTypeMismatchException();
            }

            return new(type, array, 0, array?.Length ?? 0);
        }

        private static BclSpan Range(BclSpan view, object?[] args) => args.Length switch
        {
            1 => view,
            2 => view.Slice((int)args[1]!, unchecked(view.Length - (int)args[1]!)),
            _ => view.Slice((int)args[1]!, (int)args[2]!)
        };

        private static void CopySpan(ManagedVm vm, BclSpan source, BclSpan destination)
        {
            if (source.Length == 0)
            {
                return;
            }

            if (source.Storage is Array origin && destination.Storage is Array array)
            {
                for (int i = 0; i < source.Length; i += 256)
                {
                    vm.Tick();
                }

                CopyArray(vm, origin, source.Start, array, destination.Start, source.Length);
                return;
            }
            if (source.Storage is VmPointer from && destination.Storage is VmPointer to)
            {
                int bytes = checked(source.Length * source.Stride);
                vm.ChargeBlock(bytes);
                var buffer = new byte[bytes];
                from.Add((long)source.Start * source.Stride).Access(buffer, false);
                to.Add((long)destination.Start * destination.Stride).Access(buffer, true);
                return;
            }
            // A pointer can also point into an array visible through another descriptor.
            // Snapshot mixed storage to preserve memmove semantics on overlapping views.
            CheckLength(source.Length);
            var snapshot = new object?[source.Length];
            for (int i = 0; i < snapshot.Length; i++)
            {
                vm.Tick();
                snapshot[i] = CopyElement(vm, source.Element, source.Address(vm, i).Value);
            }
            for (int i = 0; i < snapshot.Length; i++)
            {
                vm.Tick();
                destination.Address(vm, i).Value = snapshot[i];
            }
        }

        private static string SpanText(ManagedVm vm, BclSpan span)
        {
            if (span.Element.MetadataType != MetadataType.Char)
            {
                return (span.ReadOnly ? "System.ReadOnlySpan<" : "System.Span<") + span.Element.Name + ">[" + span.Length + "]";
            }

            if (span.Storage is string text)
            {
                return text.Substring(span.Start, span.Length);
            }

            if (span.Storage is char[] chars)
            {
                return new string(chars, span.Start, span.Length);
            }

            return PortableHostUtilities.CreateString(span.Length, (vm, span), static (result, state) =>
                        {
                            for (int i = 0; i < result.Length; i++) { state.vm.Tick(); result[i] = (char)state.span.Address(state.vm, i).Value!; }
                        });
        }
    }
}
