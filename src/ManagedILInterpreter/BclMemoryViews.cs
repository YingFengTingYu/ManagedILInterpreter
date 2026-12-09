using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const string MemoryName = "System.Memory`1";
        private const string ReadOnlyMemoryName = "System.ReadOnlyMemory`1";

        private readonly record struct MemoryView(GenericInstanceType MemoryType, object? Storage = null,
            int Start = 0, int Length = 0) : IFrameworkValue
        {
            public TypeReference Type => MemoryType;
            public TypeReference Element => MemoryType.GenericArguments[0];

            public bool Equals(MemoryView other) => Matches(Element, other.Element) && ReferenceEquals(Storage, other.Storage) &&
                Start == other.Start && Length == other.Length;

            public override int GetHashCode() => Storage == null ? 0 :
                HashCode.Combine(RuntimeHelpers.GetHashCode(Storage), Start, Length);

            public MemoryView Slice(int start, int length)
            {
                if ((uint)start > (uint)Length || (uint)length > (uint)(Length - start))
                {
                    throw new ArgumentOutOfRangeException(nameof(start));
                }

                return this with { Start = Start + start, Length = length };
            }
        }

        internal static object? DefaultMemoryView(TypeReference type) =>
            IsMemoryView(type, MemoryName) || IsMemoryView(type, ReadOnlyMemoryName) ? new MemoryView((GenericInstanceType)type) : null;

        private static bool IsByteType(TypeReference type) => type.MetadataType == MetadataType.Byte && ScalarPlatformType(type);

        private static bool IsByteArray(TypeReference type) => type is ArrayType { IsVector: true } array && IsByteType(array.ElementType);

        private static bool IsByteMemory(TypeReference type, string name) => IsMemoryView(type, name) &&
            IsByteType(((GenericInstanceType)type).GenericArguments[0]);

        private static bool IsMemoryView(TypeReference type, string name) =>
            type is GenericInstanceType { GenericArguments: [var element] } && OpenName(type) == name && ScalarPlatformType(type) &&
            IsMemoryElement(element);

        private static bool IsMemoryElement(TypeReference type) =>
            type is not (ByReferenceType or PointerType or FunctionPointerType or GenericParameter) &&
            type.MetadataType is not (MetadataType.Void or MetadataType.TypedByReference) &&
            !IsSpanLikeType(type) && !IsArgumentListType(type);

        private static bool MemoryInt(TypeReference type) => type.MetadataType == MetadataType.Int32 && ScalarPlatformType(type);

        private static bool TryMemoryView(ManagedVm vm, MethodReference method, object? target, object?[] args, bool construct, out object? result)
        {
            result = null;
            var owner = method.DeclaringType;
            var name = method.Name;
            var returns = method.ReturnType;
            var parameters = method.Parameters;
            bool ReturnsScalar(MetadataType scalar) => returns.MetadataType == scalar && ScalarPlatformType(returns);
            if (method.ExplicitThis)
            {
                return false;
            }

            if (name == "AsMemory" && CapabilityType(owner, "System.MemoryExtensions", "System.Memory"))
            {
                return TryAsMemory(vm, method, args, out result);
            }

            bool writable = IsMemoryView(owner, MemoryName);
            bool readOnly = IsMemoryView(owner, ReadOnlyMemoryName);
            if (!writable && !readOnly && target is not MemoryView ||
                method.CallingConvention != MethodCallingConvention.Default || method is MethodSpecification || method.HasGenericParameters)
            {
                return false;
            }

            if (!writable && !readOnly)
            {
                return target is MemoryView boxed && TryMemoryViewObject(vm, method, boxed, args, out result);
            }

            var type = (GenericInstanceType)owner;
            var element = type.GenericArguments[0];
            if (!method.HasThis)
            {
                if (name == "get_Empty" && parameters.Count == 0 && Matches(returns, type))
                {
                    result = new MemoryView(type);
                    return true;
                }
                if (name == "op_Implicit" && parameters is [{ ParameterType: var input }])
                {
                    if (ArrayParameter(input, element) && Matches(returns, type))
                    {
                        result = ArrayMemory(vm, type, (Array?)args[0]);
                        return true;
                    }
                    if (Matches(returns, type) && IsArraySegment(input, ArraySegmentName) && IsFrameworkGeneric(input, ArraySegmentName, element) &&
                        args[0] is SegmentView segment && Matches(segment.Type, input))
                    {
                        result = SegmentMemory(vm, type, segment, 0, segment.Count);
                        return true;
                    }
                    if (writable && Matches(input, type) && IsMemoryView(returns, ReadOnlyMemoryName) &&
                        IsFrameworkGeneric(returns, ReadOnlyMemoryName, element) && args[0] is MemoryView memory && Matches(memory.Type, type))
                    {
                        result = memory with { MemoryType = (GenericInstanceType)returns };
                        return true;
                    }
                }
                return false;
            }

            if ((construct || target is VmReference) && name == ".ctor" && ReturnsScalar(MetadataType.Void) &&
                parameters.Count is 1 or 3 && ArrayParameter(parameters[0].ParameterType, element) &&
                parameters.Skip(1).All(p => MemoryInt(p.ParameterType)))
            {
                var view = ArrayMemory(vm, type, (Array?)args[0]);
                if (parameters.Count == 3)
                {
                    view = ArrayMemorySlice(view, (int)args[1]!, (int)args[2]!);
                }
                if (construct)
                {
                    result = view;
                }
                else
                {
                    ((VmReference)target!).Value = view;
                }
                return true;
            }

            if (target is not MemoryView source || !Matches(source.Type, type))
            {
                return false;
            }

            switch (name, parameters.Count)
            {
                case ("get_Length", 0) when ReturnsScalar(MetadataType.Int32):
                    result = source.Length;
                    return true;
                case ("get_IsEmpty", 0) when ReturnsScalar(MetadataType.Boolean):
                    result = source.Length == 0;
                    return true;
                case ("get_Span", 0) when IsSpanType(returns) && IsFrameworkGeneric(returns, writable ? SpanName : ReadOnlySpanName, element):
                    result = MemorySpan(vm, source, (GenericInstanceType)returns);
                    return true;
                case ("Slice", 1 or 2) when Matches(returns, type) && parameters.All(p => MemoryInt(p.ParameterType)):
                    int start = (int)args[0]!;
                    result = source.Slice(start, args.Length == 1 ? unchecked(source.Length - start) : (int)args[1]!);
                    return true;
                case ("ToArray", 0) when ArrayParameter(returns, element):
                    if (source.Length == 0)
                    {
                        result = vm.EmptyArray(element, GenericContext.Empty);
                        return true;
                    }
                    vm.ChargeBlock(source.Length);
                    var array = vm.NewArray(element, GenericContext.Empty, source.Length, initializeValueElements: false);
                    CopyMemory(vm, source, array, 0);
                    result = array;
                    return true;
                case ("CopyTo", 1) when ReturnsScalar(MetadataType.Void):
                case ("TryCopyTo", 1) when ReturnsScalar(MetadataType.Boolean):
                    if (!IsMemoryView(parameters[0].ParameterType, MemoryName) || !IsFrameworkGeneric(parameters[0].ParameterType, MemoryName, element) ||
                        args[0] is not MemoryView destination || !Matches(destination.Type, parameters[0].ParameterType))
                    {
                        return false;
                    }
                    if (source.Length > destination.Length && name == "CopyTo")
                    {
                        throw new ArgumentException("The destination is too short.", "destination");
                    }
                    bool fits = source.Length <= destination.Length;
                    if (fits && source.Length > 0)
                    {
                        vm.ChargeBlock(source.Length);
                        CopyMemory(vm, source, (Array)destination.Storage!, destination.Start);
                    }
                    if (name == "TryCopyTo")
                    {
                        result = fits;
                    }
                    return true;
                case ("Equals", 1) when ReturnsScalar(MetadataType.Boolean) &&
                    (Matches(parameters[0].ParameterType, type) || CapabilityType(parameters[0].ParameterType, "System.Object")):
                    result = args[0] is MemoryView other && source.Equals(other);
                    return true;
                case ("GetHashCode", 0) when ReturnsScalar(MetadataType.Int32):
                    result = source.GetHashCode();
                    return true;
                case ("ToString", 0) when ReturnsScalar(MetadataType.String):
                    result = MemoryText(vm, source);
                    return true;
                default:
                    return false;
            }
        }

        private static bool TryMemoryViewObject(ManagedVm vm, MethodReference method, MemoryView source, object?[] args, out object? result)
        {
            result = null;
            if (method.HasThis && method.Name == "Equals" && method.Parameters is [{ ParameterType: var input }] &&
                IsFrameworkGeneric(method.DeclaringType, "System.IEquatable`1", source.Type) && Matches(input, source.Type) &&
                CapabilityType(method.ReturnType, "System.Boolean"))
            {
                result = args[0] is MemoryView other && source.Equals(other);
                return true;
            }

            if (method.HasThis && method.Name == "ToString" && method.Parameters.Count == 0 && ValidScalarSignature(method) &&
                method.ReturnType.MetadataType == MetadataType.String && method.DeclaringType.FullName is "System.Object" or "System.ValueType")
            {
                result = MemoryText(vm, source);
                return true;
            }
            return false;
        }

        private static bool TryAsMemory(ManagedVm vm, MethodReference method, object?[] args, out object? result)
        {
            result = null;
            var parameters = method.Parameters;
            if (method.HasThis || parameters.Count is < 1 or > 3 || method.ReturnType is not GenericInstanceType output)
            {
                return false;
            }

            var input = parameters[0].ParameterType;
            var offset = parameters.Count > 1 ? parameters[1].ParameterType : null;
            bool index = offset != null && CapabilityType(offset, "System.Index");
            bool range = offset != null && CapabilityType(offset, "System.Range");
            if (parameters.Count == 2 && !(index || range || MemoryInt(offset!)) ||
                parameters.Count == 3 && (!MemoryInt(offset!) || !MemoryInt(parameters[2].ParameterType)))
            {
                return false;
            }

            if (method is GenericInstanceMethod { CallingConvention: MethodCallingConvention.Generic, GenericArguments: [var element] } generic &&
                generic.ElementMethod.GenericParameters.Count == 1 &&
                IsMemoryView(output, MemoryName) && IsFrameworkGeneric(output, MemoryName, element))
            {
                if (IsArraySegment(input, ArraySegmentName) && IsFrameworkGeneric(input, ArraySegmentName, element) &&
                    !index && !range && args[0] is SegmentView segment && Matches(segment.Type, input))
                {
                    int start = parameters.Count == 1 ? 0 : (int)args[1]!;
                    int length = parameters.Count == 3 ? (int)args[2]! : unchecked(segment.Count - start);
                    result = SegmentMemory(vm, output, segment, start, length);
                    return true;
                }
                if (!ArrayParameter(input, element))
                {
                    return false;
                }

                var array = (Array?)args[0];
                if (range)
                {
                    var bounds = (Range)args[1]!;
                    if (array == null && !bounds.Equals(default(Range)))
                    {
                        throw new ArgumentNullException(nameof(array));
                    }
                    var (start, length) = bounds.GetOffsetAndLength(array?.Length ?? 0);
                    result = ArrayMemorySlice(ArrayMemory(vm, output, array), start, length);
                    return true;
                }

                var view = ArrayMemory(vm, output, array);
                if (index)
                {
                    var start = (Index)args[1]!;
                    if (array == null && !start.Equals(Index.Start))
                    {
                        throw new ArgumentNullException(nameof(array));
                    }
                    int p = start.GetOffset(view.Length);
                    view = ArrayMemorySlice(view, p, unchecked(view.Length - p));
                }
                else if (parameters.Count > 1)
                {
                    int start = (int)args[1]!;
                    view = ArrayMemorySlice(view, start, parameters.Count == 2 ? unchecked(view.Length - start) : (int)args[2]!);
                }
                result = view;
                return true;
            }

            if (!method.HasGenericParameters && method is not MethodSpecification && method.CallingConvention == MethodCallingConvention.Default &&
                CapabilityType(input, "System.String") && IsMemoryView(output, ReadOnlyMemoryName) &&
                CapabilityType(output.GenericArguments[0], "System.Char"))
            {
                var text = (string?)args[0];
                ReadOnlyMemory<char> characters = parameters.Count switch
                {
                    1 => text.AsMemory(),
                    2 when index => PortableHostUtilities.StringAsMemory(text, (Index)args[1]!),
                    2 when range => PortableHostUtilities.StringAsMemory(text, (Range)args[1]!),
                    2 => text.AsMemory((int)args[1]!),
                    _ => text.AsMemory((int)args[1]!, (int)args[2]!)
                };
                MemoryMarshal.TryGetString(characters, out var backing, out int start, out int length);
                result = new MemoryView(output, backing, start, length);
                return true;
            }
            return false;
        }

        private static MemoryView SegmentMemory(ManagedVm vm, GenericInstanceType type, SegmentView segment, int start, int length)
        {
            CheckSegmentWindow(segment.Count, start, length);
            return ArrayMemory(vm, type, segment.Array) with { Start = segment.Offset + start, Length = length };
        }

        private static MemoryView ArrayMemory(ManagedVm vm, GenericInstanceType type, Array? array)
        {
            var element = type.GenericArguments[0];
            if (array == null)
            {
                return new(type);
            }

            var actual = MemoryArrayElement(vm, type.Module, array);
            if (!PortableHostCollections.IsSzArray(array.GetType()) || actual == null || !(Matches(actual, element) || IntegerArrayAlias(vm, actual, element) ||
                OpenName(type) == ReadOnlyMemoryName && !actual.IsValueType && !element.IsValueType &&
                vm.IsGuestAssignable(new ArrayType(actual), new ArrayType(element))))
            {
                throw new ArrayTypeMismatchException();
            }

            return new(type, array, 0, array.Length);
        }

        internal static TypeReference? MemoryArrayElement(ManagedVm vm, ModuleDefinition module, Array array)
        {
            if (vm.ArrayElementType(array) is { } tracked)
            {
                return tracked;
            }

            // Some framework calls return host vectors directly. Their concrete types
            // identify the elements without inferring a guest type from boxed values.
            var element = array switch
            {
                string[] => module.TypeSystem.String,
                byte[] when array.GetType() == typeof(byte[]) => module.TypeSystem.Byte,
                _ => null
            };
            if (element != null)
            {
                vm.TrackScalarArray(new ArrayType(element), array);
            }
            return element;
        }

        private static MemoryView ArrayMemorySlice(MemoryView view, int start, int length)
        {
            if ((uint)start > (uint)view.Length || (uint)length > (uint)(view.Length - start))
            {
                throw new ArgumentOutOfRangeException();
            }
            return view with { Start = start, Length = length };
        }

        private static bool IntegerArrayAlias(ManagedVm vm, TypeReference? actual, TypeReference element) => actual != null &&
            !Matches(actual, element) && vm.IntegerArrayElementSize(actual) is > 0 and var size && size == vm.IntegerArrayElementSize(element);

        private static BclSpan MemorySpan(ManagedVm vm, MemoryView memory, GenericInstanceType type)
        {
            var span = new BclSpan(type, memory.Storage, memory.Start, memory.Length);
            if (span.Length == 0 || span.Storage is not Array array || !IntegerArrayAlias(vm, vm.ArrayElementType(array), span.Element))
            {
                return span;
            }

            // CLI array aliases with different integer element types share the same bits.
            int stride = vm.MemorySize(span.Element);
            var data = vm.AsPointer(span.Reference(vm)).Restrict((long)span.Length * stride);
            return new BclSpan(type, data, 0, span.Length, stride);
        }

        private static void CopyMemory(ManagedVm vm, MemoryView source, Array destination, int start)
        {
            if (source.Storage is string text)
            {
                text.AsSpan(source.Start, source.Length).CopyTo(((char[])destination).AsSpan(start));
            }
            else
            {
                var array = (Array)source.Storage!;
                if (IntegerArrayAlias(vm, vm.ArrayElementType(array), source.Element) ||
                    IntegerArrayAlias(vm, vm.ArrayElementType(destination), source.Element))
                {
                    var type = MakeContract(source.Element, "System", "Span`1");
                    var input = new BclSpan(type, array, source.Start, source.Length);
                    var output = new BclSpan(type, destination, start, source.Length);
                    int size = checked(source.Length * vm.MemorySize(source.Element));
                    vm.ChargeBlock(size);
                    var bytes = new byte[size];
                    vm.AsPointer(input.Address(vm, 0)).Access(bytes, false);
                    vm.AsPointer(output.Address(vm, 0)).Access(bytes, true);
                }
                else
                {
                    CopyArray(vm, array, source.Start, destination, start, source.Length);
                }
            }
        }

        private static string MemoryText(ManagedVm vm, MemoryView memory)
        {
            if (!CapabilityType(memory.Element, "System.Char"))
            {
                string name = OpenName(memory.Type) == MemoryName ? "System.Memory" : "System.ReadOnlyMemory";
                return $"{name}<{memory.Element.Name}>[{memory.Length}]";
            }
            if (memory.Storage is string text)
            {
                vm.ChargeBlock(checked(memory.Length * sizeof(char)));
                return text.Substring(memory.Start, memory.Length);
            }
            if (memory.Length == 0)
            {
                return string.Empty;
            }

            vm.ChargeBlock(checked(memory.Length * sizeof(char)));
            return new string((char[])memory.Storage!, memory.Start, memory.Length);
        }
    }
}
