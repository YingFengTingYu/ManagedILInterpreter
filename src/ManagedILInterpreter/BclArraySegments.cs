using System.Runtime.CompilerServices;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal partial class ManagedVm
    {
        private readonly Dictionary<string, Array> emptySegmentArrays = new(StringComparer.Ordinal);

        internal Array EmptySegmentArray(TypeReference element)
        {
            var key = TypeKey(element);
            if (!emptySegmentArrays.TryGetValue(key, out var array))
            {
                emptySegmentArrays.Add(key, array = NewArray(element, GenericContext.Empty, 0));
            }
            return array;
        }
    }

    internal static partial class ManagedBcl
    {
        private const string ArraySegmentName = "System.ArraySegment`1";
        private const string SegmentEnumeratorName = ArraySegmentName + "/Enumerator";

        private readonly record struct SegmentView(GenericInstanceType SegmentType, Array? Array = null,
            int Offset = 0, int Count = 0) : IFrameworkValue
        {
            public TypeReference Type => SegmentType;
            public TypeReference Element => SegmentType.GenericArguments[0];

            public bool Equals(SegmentView other) => Matches(Type, other.Type) && ReferenceEquals(Array, other.Array) &&
                Offset == other.Offset && Count == other.Count;

            public override int GetHashCode() => Array == null ? 0 :
                HashCode.Combine(RuntimeHelpers.GetHashCode(Array), Offset, Count);

            public Array RequireArray() => Array ?? throw new InvalidOperationException("The array segment has no underlying array.");

            public int ArrayIndex(int index)
            {
                if ((uint)index >= (uint)Count)
                {
                    throw new ArgumentOutOfRangeException(nameof(index));
                }
                return Offset + index;
            }

            public object? Read(ManagedVm vm, int index) =>
                vm.ConvertValue(CopyElement(vm, Element, Array!.GetValue(ArrayIndex(index))), Element, GenericContext.Empty);
        }

        private sealed class SegmentCursor(GenericInstanceType type, SegmentView segment) : IFrameworkValue
        {
            private int index = -1;
            public TypeReference Type => type;
            public SegmentCursor Copy() => (SegmentCursor)MemberwiseClone();

            public bool MoveNext()
            {
                if (index < segment.Count)
                {
                    index++;
                }
                return index < segment.Count;
            }

            public object? Current(ManagedVm vm)
            {
                if ((uint)index >= (uint)segment.Count)
                {
                    throw new InvalidOperationException("The enumerator is outside the array segment.");
                }
                return segment.Read(vm, index);
            }
        }

        private static bool IsArraySegment(TypeReference type, string name) =>
            type is GenericInstanceType { GenericArguments: [var element] } && OpenName(type) == name && ScalarPlatformType(type) &&
            IsMemoryElement(element);

        internal static object? DefaultArraySegment(TypeReference type)
        {
            if (IsArraySegment(type, ArraySegmentName))
            {
                return new SegmentView((GenericInstanceType)type);
            }
            return IsArraySegment(type, SegmentEnumeratorName) ? new SegmentCursor((GenericInstanceType)type, default) : null;
        }

        private static bool TryArraySegment(ManagedVm vm, MethodReference method, object? target, object?[] args, bool construct, out object? result)
        {
            result = null;
            var owner = method.DeclaringType;
            var name = method.Name;
            var returns = method.ReturnType;
            var parameters = method.Parameters;
            if (method.ExplicitThis)
            {
                return false;
            }
            if (name == "AsSpan" && CapabilityType(owner, "System.MemoryExtensions", "System.Memory"))
            {
                return TrySegmentSpan(vm, method, args, out result);
            }
            if (method.CallingConvention != MethodCallingConvention.Default || method is MethodSpecification || method.HasGenericParameters)
            {
                return false;
            }
            if (target is SegmentCursor cursor)
            {
                return TrySegmentCursor(vm, method, cursor, out result);
            }
            if (!IsArraySegment(owner, ArraySegmentName))
            {
                if (target is SegmentView boxed && method.HasThis && name == "Equals" && parameters is [{ ParameterType: var input }] &&
                    IsFrameworkGeneric(owner, "System.IEquatable`1", boxed.Type) && Matches(input, boxed.Type) &&
                    CapabilityType(returns, "System.Boolean"))
                {
                    result = args[0] is SegmentView other && boxed.Equals(other);
                    return true;
                }
                return false;
            }

            var type = (GenericInstanceType)owner;
            var element = type.GenericArguments[0];
            if (!method.HasThis)
            {
                switch (name, parameters.Count)
                {
                    case ("get_Empty", 0) when Matches(returns, type):
                        result = new SegmentView(type, vm.EmptySegmentArray(element));
                        return true;
                    case ("op_Implicit", 1) when Matches(returns, type) && ArrayParameter(parameters[0].ParameterType, element):
                        result = args[0] is Array vector ? CreateSegment(vm, type, vector, 0, vector.Length) : new SegmentView(type);
                        return true;
                    case ("op_Equality" or "op_Inequality", 2) when CapabilityType(returns, "System.Boolean") &&
                        parameters.All(p => Matches(p.ParameterType, type)) && args is [SegmentView left, SegmentView right] &&
                        Matches(left.Type, type) && Matches(right.Type, type):
                        result = left.Equals(right) == (name == "op_Equality");
                        return true;
                }
                return false;
            }

            if ((construct || target is VmReference) && name == ".ctor" && CapabilityType(returns, "System.Void") &&
                parameters.Count is 1 or 3 && ArrayParameter(parameters[0].ParameterType, element) &&
                parameters.Skip(1).All(p => MemoryInt(p.ParameterType)))
            {
                var array = (Array?)args[0] ?? throw new ArgumentNullException("array");
                var segment = CreateSegment(vm, type, array, parameters.Count == 1 ? 0 : (int)args[1]!,
                    parameters.Count == 1 ? array.Length : (int)args[2]!);
                if (construct)
                {
                    result = segment;
                }
                else
                {
                    ((VmReference)target!).Value = segment;
                }
                return true;
            }

            return target is SegmentView source && Matches(source.Type, type) && InvokeSegmentView(vm, method, source, args, out result);
        }

        private static bool InvokeSegmentView(ManagedVm vm, MethodReference method, SegmentView source, object?[] args, out object? result)
        {
            result = null;
            var name = method.Name;
            var returns = method.ReturnType;
            var parameters = method.Parameters;
            var element = source.Element;
            switch (name, parameters.Count)
            {
                case ("get_Array", 0) when ArrayParameter(returns, element):
                    result = source.Array;
                    return true;
                case ("get_Offset", 0) when MemoryInt(returns):
                    result = source.Offset;
                    return true;
                case ("get_Count", 0) when MemoryInt(returns):
                    result = source.Count;
                    return true;
                case ("get_Item", 1) when Matches(returns, element) && MemoryInt(parameters[0].ParameterType):
                    result = source.Read(vm, (int)args[0]!);
                    return true;
                case ("set_Item", 2) when CapabilityType(returns, "System.Void") && MemoryInt(parameters[0].ParameterType) &&
                    Matches(parameters[1].ParameterType, element):
                    int arrayIndex = source.ArrayIndex((int)args[0]!);
                    var actual = vm.ArrayElementType(source.Array!) ?? element;
                    if (!actual.IsValueType && args[1] != null && !vm.IsInstance(args[1], actual, GenericContext.Empty))
                    {
                        throw new ArrayTypeMismatchException();
                    }
                    source.Array!.SetValue(vm.ConvertValue(CopyElement(vm, actual, args[1]), actual, GenericContext.Empty), arrayIndex);
                    return true;
                case ("Slice", 1 or 2) when Matches(returns, source.Type) && parameters.All(p => MemoryInt(p.ParameterType)):
                    source.RequireArray();
                    int index = (int)args[0]!;
                    int count = parameters.Count == 1 ? unchecked(source.Count - index) : (int)args[1]!;
                    if ((uint)index > (uint)source.Count || (uint)count > (uint)(source.Count - index))
                    {
                        throw new ArgumentOutOfRangeException(nameof(index));
                    }
                    result = source with { Offset = source.Offset + index, Count = count };
                    return true;
                case ("ToArray", 0) when ArrayParameter(returns, element):
                    var original = source.RequireArray();
                    if (source.Count == 0)
                    {
                        result = vm.EmptyArray(element, GenericContext.Empty);
                        return true;
                    }
                    vm.ChargeBlock(source.Count);
                    var copy = vm.NewArray(element, GenericContext.Empty, source.Count, initializeValueElements: false);
                    CopyArray(vm, original, source.Offset, copy, 0, source.Count);
                    result = copy;
                    return true;
                case ("CopyTo", 1 or 2) when CapabilityType(returns, "System.Void"):
                    return TrySegmentCopy(vm, method, source, args);
                case ("GetEnumerator", 0) when IsArraySegment(returns, SegmentEnumeratorName) && IsFrameworkGeneric(returns, SegmentEnumeratorName, element):
                    source.RequireArray();
                    result = new SegmentCursor((GenericInstanceType)returns, source);
                    return true;
                case ("Equals", 1) when CapabilityType(returns, "System.Boolean") &&
                    (Matches(parameters[0].ParameterType, source.Type) || CapabilityType(parameters[0].ParameterType, "System.Object")):
                    result = args[0] is SegmentView other && source.Equals(other);
                    return true;
                case ("GetHashCode", 0) when MemoryInt(returns):
                    result = source.GetHashCode();
                    return true;
                default:
                    return false;
            }
        }

        private static bool TrySegmentCursor(ManagedVm vm, MethodReference method, SegmentCursor cursor, out object? result)
        {
            result = null;
            var owner = method.DeclaringType;
            var returns = method.ReturnType;
            if (!method.HasThis || method.Parameters.Count != 0)
            {
                return false;
            }
            if (method.Name == "Dispose" && CapabilityType(returns, "System.Void") &&
                (Matches(owner, cursor.Type) || CapabilityType(owner, "System.IDisposable")))
            {
                return true;
            }
            if (!Matches(owner, cursor.Type))
            {
                return false;
            }
            switch (method.Name)
            {
                case "MoveNext" when CapabilityType(returns, "System.Boolean"):
                    result = cursor.MoveNext();
                    return true;
                case "get_Current" when Matches(returns, ((GenericInstanceType)cursor.Type).GenericArguments[0]):
                    result = cursor.Current(vm);
                    return true;
                default:
                    return false;
            }
        }

        private static bool TrySegmentCopy(ManagedVm vm, MethodReference method, SegmentView source, object?[] args)
        {
            var input = method.Parameters[0].ParameterType;
            if (ArrayParameter(input, source.Element) && (args.Length == 1 || MemoryInt(method.Parameters[1].ParameterType)))
            {
                var original = source.RequireArray();
                var destinationArray = (Array?)args[0] ?? throw new ArgumentNullException("destinationArray");
                int destinationIndex = args.Length == 1 ? 0 : (int)args[1]!;
                ArgumentOutOfRangeException.ThrowIfNegative(destinationIndex);
                if (source.Count > destinationArray.Length - destinationIndex)
                {
                    throw new ArgumentException("The destination array is too short.", nameof(destinationArray));
                }
                vm.ChargeBlock(source.Count);
                CopyArray(vm, original, source.Offset, destinationArray, destinationIndex, source.Count);
                return true;
            }
            if (args is [SegmentView destination] && Matches(input, source.Type) && Matches(destination.Type, source.Type))
            {
                var original = source.RequireArray();
                var array = destination.RequireArray();
                if (source.Count > destination.Count)
                {
                    throw new ArgumentException("The destination segment is too short.", nameof(destination));
                }
                vm.ChargeBlock(source.Count);
                CopyArray(vm, original, source.Offset, array, destination.Offset, source.Count);
                return true;
            }
            return false;
        }

        private static SegmentView CreateSegment(ManagedVm vm, GenericInstanceType type, Array array, int offset, int count)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(offset);
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            if (count > array.Length - offset)
            {
                throw new ArgumentException("The offset and count exceed the array's length.");
            }
            if (!array.GetType().IsSZArray || MemoryArrayElement(vm, type.Module, array) is not { } actual ||
                !vm.IsGuestAssignable(new ArrayType(actual), new ArrayType(type.GenericArguments[0])))
            {
                throw new ArrayTypeMismatchException();
            }
            return new(type, array, offset, count);
        }

        private static void CheckSegmentWindow(int count, int start, int length)
        {
            if ((uint)start > (uint)count)
            {
                throw new ArgumentOutOfRangeException(nameof(start));
            }
            if ((uint)length > (uint)(count - start))
            {
                throw new ArgumentOutOfRangeException(nameof(length));
            }
        }

        private static bool TrySegmentSpan(ManagedVm vm, MethodReference method, object?[] args, out object? result)
        {
            result = null;
            var parameters = method.Parameters;
            if (method is not GenericInstanceMethod { HasThis: false, CallingConvention: MethodCallingConvention.Generic,
                    GenericArguments: [var element] } generic || generic.ElementMethod.GenericParameters.Count != 1 ||
                parameters.Count is < 1 or > 3 || args[0] is not SegmentView segment ||
                !IsArraySegment(parameters[0].ParameterType, ArraySegmentName) ||
                !IsFrameworkGeneric(parameters[0].ParameterType, ArraySegmentName, element) || !Matches(segment.Type, parameters[0].ParameterType) ||
                !IsSpanType(method.ReturnType) || !IsFrameworkGeneric(method.ReturnType, SpanName, element))
            {
                return false;
            }

            int start = 0, length = segment.Count;
            if (parameters.Count == 2 && CapabilityType(parameters[1].ParameterType, "System.Range"))
            {
                (start, length) = ((Range)args[1]!).GetOffsetAndLength(segment.Count);
            }
            else if (parameters.Count == 2 && CapabilityType(parameters[1].ParameterType, "System.Index"))
            {
                start = ((Index)args[1]!).GetOffset(segment.Count);
                length = unchecked(segment.Count - start);
            }
            else if (parameters.Count is 2 or 3)
            {
                if (!parameters.Skip(1).All(p => MemoryInt(p.ParameterType)))
                {
                    return false;
                }
                start = (int)args[1]!;
                length = parameters.Count == 2 ? unchecked(segment.Count - start) : (int)args[2]!;
            }

            var type = MakeContract(element, "System", "Memory`1");
            result = MemorySpan(vm, SegmentMemory(vm, type, segment, start, length), (GenericInstanceType)method.ReturnType);
            return true;
        }
    }
}
