using Mono.Cecil;

namespace ManagedILInterpreter
{
    // The backing vector uses the same typed storage and allocation limit as newarr.
    // Keeping shape in the VM avoids constructing unknown CLR array types under AOT.
    internal sealed class GuestRectangularArray(ArrayType type, Array storage, int[] lengths, int[] lowerBounds)
    {
        public ArrayType Type { get; } = type;
        public Array Storage { get; } = storage;
        public int Rank => lengths.Length;
        public int Length(int dimension) => lengths[dimension];
        public int LowerBound(int dimension) => lowerBounds[dimension];
        public int UpperBound(int dimension) => unchecked(lowerBounds[dimension] + lengths[dimension] - 1);

        public int Offset(ReadOnlySpan<int> indices)
        {
            if (indices.Length != Rank)
            {
                throw new ArgumentException("The number of indices must match the rank of the array.");
            }

            int offset = 0;
            for (int i = 0; i < indices.Length; i++)
            {
                long index = (long)indices[i] - lowerBounds[i];
                if ((ulong)index >= (uint)lengths[i])
                {
                    throw new IndexOutOfRangeException();
                }
                offset = offset * lengths[i] + (int)index;
            }
            return offset;
        }
    }

    internal partial class ManagedVm
    {
        private bool ArrayShapeCompatible(ArrayType actual, ArrayType expected, bool frameworkMetadata = false) =>
            actual.Rank == expected.Rank && actual.IsVector == expected.IsVector &&
            ArrayElementCompatible(actual.ElementType, expected.ElementType, frameworkMetadata);

        private bool ArrayElementCompatible(TypeReference actual, TypeReference expected, bool frameworkMetadata = false)
        {
            if (frameworkMetadata)
            {
                actual = ArrayMapElementType(actual);
                expected = ArrayMapElementType(expected);
            }

            if (AssignabilityKey(actual) == AssignabilityKey(expected))
            {
                return true;
            }
            if (actual is PointerType or FunctionPointerType || expected is PointerType or FunctionPointerType)
            {
                return false;
            }

            if (actual.IsValueType || expected.IsValueType || frameworkMetadata &&
                (HierarchyDefinition(actual, true)?.IsValueType == true || HierarchyDefinition(expected, true)?.IsValueType == true))
            {
                int size = IntegerArrayElementSize(actual);
                return size != 0 && size == IntegerArrayElementSize(expected);
            }

            if (actual is GenericParameter && !VarianceReference(actual, frameworkMetadata) ||
                expected is GenericParameter && !VarianceReference(expected, frameworkMetadata))
            {
                return false;
            }
            if (expected.MetadataType == MetadataType.Object)
            {
                return true;
            }

            if (actual is ArrayType nested && expected is ArrayType other)
            {
                return ArrayShapeCompatible(nested, other, frameworkMetadata);
            }

            return frameworkMetadata ? Assignable(actual, expected, 0, frameworkMetadata: true) : IsGuestAssignable(actual, expected);
        }

        private GuestRectangularArray NewRectangularArray(ArrayType shape, MethodReference ctor, object?[] args)
        {
            int rank = shape.Rank;
            if (shape.IsVector || rank is < 1 or > 32 || (args.Length != rank && args.Length != 2 * rank) ||
                ctor.Parameters.Any(p => p.ParameterType.MetadataType != MetadataType.Int32))
            {
                throw new VmFaultException($"Invalid array constructor '{ctor.FullName}'.");
            }

            var lengths = new int[rank];
            var lowerBounds = new int[rank];
            int parameter = 0;
            for (int i = 0; i < rank; i++)
            {
                if (args.Length == 2 * rank)
                {
                    lowerBounds[i] = (int)args[parameter++]!;
                }

                lengths[i] = (int)args[parameter++]!;
                if (lengths[i] < 0)
                {
                    throw new OverflowException();
                }
            }
            return AllocateRectangularArray(shape, lengths, lowerBounds);
        }

        internal GuestRectangularArray AllocateRectangularArray(ArrayType shape, int[] lengths, int[] lowerBounds)
        {
            for (int i = 0; i < lengths.Length; i++)
            {
                if ((long)lowerBounds[i] + lengths[i] - 1 > int.MaxValue)
                {
                    throw new ArgumentOutOfRangeException(paramName: null, "The lower bound and length exceed the range of Int32 indices.");
                }
            }
            int total = 0;
            if (!lengths.Contains(0))
            {
                total = 1;
                foreach (int length in lengths)
                {
                    total = checked(total * length);
                }
            }
            return new GuestRectangularArray(shape, NewArray(shape.ElementType, GenericContext.Empty, total), lengths, lowerBounds);
        }

        private object? CallArrayMethod(ArrayType shape, MethodReference method, GenericContext generics, object? target, object?[] args)
        {
            if (target is null)
            {
                throw new NullReferenceException();
            }

            Array? storage = target is GuestRectangularArray matrix ? matrix.Storage : target as Array;
            var actualShape = target is GuestRectangularArray rectangle ? rectangle.Type :
                storage != null && ArrayElementType(storage) is { } element ? new ArrayType(element) : null;
            if (!method.HasThis || storage == null || actualShape == null || shape.Rank is < 1 or > 32 || !ArrayShapeCompatible(actualShape, shape))
            {
                throw new VmFaultException($"Invalid array receiver for '{method.FullName}'.");
            }

            bool set = method.Name == "Set";
            if (args.Length != shape.Rank + (set ? 1 : 0) ||
                !method.Parameters.Take(shape.Rank).All(p => p.ParameterType.MetadataType == MetadataType.Int32))
            {
                throw new VmFaultException($"Invalid array access '{method.FullName}'.");
            }

            Span<int> indices = stackalloc int[shape.Rank];
            for (int i = 0; i < indices.Length; i++)
            {
                indices[i] = (int)args[i]!;
            }

            int offset = target is GuestRectangularArray multidimensional ? multidimensional.Offset(indices) : indices[0];
            if ((uint)offset >= (uint)storage.Length)
            {
                throw new IndexOutOfRangeException();
            }

            var actual = actualShape.ElementType;
            bool IsElement(TypeReference type) => TypeKey(ResolveType(type, generics)) == TypeKey(shape.ElementType);
            void Write(object? value)
            {
                if (!actual.IsValueType && value is not null && !IsInstance(value, actual, GenericContext.Empty))
                {
                    throw new ArrayTypeMismatchException();
                }

                storage.SetValue(ConvertValue(PublishString(value), actual, GenericContext.Empty), offset);
            }

            switch (method.Name)
            {
                case "Get" when IsElement(method.ReturnType):
                    return storage.GetValue(offset);
                case "Set" when method.ReturnType.MetadataType == MetadataType.Void && IsElement(method.Parameters[^1].ParameterType):
                    Write(args[^1]);
                    return null;
                case "Address" when method.ReturnType is ByReferenceType address && IsElement(address.ElementType):
                    if (TypeKey(actual) != TypeKey(shape.ElementType))
                    {
                        throw new ArrayTypeMismatchException();
                    }

                    return new VmReference(() => storage.GetValue(offset), Write, actual, storage, offset);
                default:
                    throw new VmFaultException($"Unsupported array member '{method.FullName}'.");
            }
        }
    }
}
