using System.Numerics;
using System.Runtime.CompilerServices;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal partial class ManagedVm
    {
        internal ManagedBcl.ArrayPools? ArrayPools { get; set; }
    }

    internal static partial class ManagedBcl
    {
        private const string ArrayPoolName = "System.Buffers.ArrayPool`1";
        private const string SharedArrayPoolName = "System.Buffers.SharedArrayPool`1";
        private const int SmallestPooledArray = 16;
        private const int MaxCachedArrayPoolBytes = 4 * ManagedVm.MaxBlockBytes;

        internal sealed class ArrayPools
        {
            internal readonly Dictionary<string, GuestArrayPool> Pools = new(StringComparer.Ordinal);
            internal int CachedBytes;
        }

        internal sealed class ArrayPoolLoan
        {
            internal bool Active = true;
        }

        internal sealed class GuestArrayPool(GenericInstanceType type, ArrayPools owner) : IFrameworkValue
        {
            public TypeReference Type => type;
            internal TypeReference Element => type.GenericArguments[0];
            internal ArrayPools Owner => owner;
            internal readonly Dictionary<int, Array> Cached = [];
            internal readonly ConditionalWeakTable<Array, ArrayPoolLoan> Loans = new();
            internal int? ElementBytes;
        }

        internal static void ReleaseArrayPools(ManagedVm vm)
        {
            if (vm.ArrayPools is not { } state) return;
            vm.ArrayPools = null;
            foreach (var pool in state.Pools.Values)
            {
                pool.Cached.Clear();
                pool.Loans.Clear();
            }
            state.Pools.Clear();
            state.CachedBytes = 0;
        }

        private static TypeDefinition ArrayPoolDefinition(string name) =>
            Catalog.Value.FindExported("System.Private.CoreLib", name)!;

        private static bool ArrayPoolIdentity(TypeReference type, string name)
        {
            if (type.FullName != name || type is TypeSpecification or GenericParameter) return false;
            if (type is TypeDefinition definition) return definition == ArrayPoolDefinition(name);
            var scope = PackageAssemblies.Scope(type);
            return PackageAssemblies.IsFramework(scope) && Catalog.Value.FindExported(scope.Name, name) == ArrayPoolDefinition(name);
        }

        private static GenericInstanceType ClosedArrayPool(string name, TypeReference element)
        {
            var type = new GenericInstanceType(ArrayPoolDefinition(name));
            type.GenericArguments.Add(element);
            return type;
        }

        internal static TypeReference? ArrayPoolFrameworkBase(TypeReference type) =>
            type is GenericInstanceType { GenericArguments.Count: 1 } shared && ArrayPoolIdentity(shared.ElementType, SharedArrayPoolName) ?
                ClosedArrayPool(ArrayPoolName, shared.GenericArguments[0]) : null;

        private static bool TryArrayPool(ManagedVm vm, MethodReference method, object? target, object?[] args, bool construct, out object? result)
        {
            result = null;
            if (construct || method.ExplicitThis || method.CallingConvention != MethodCallingConvention.Default ||
                method.HasGenericParameters || method is MethodSpecification || method.Parameters.Count != args.Length ||
                method.DeclaringType is not GenericInstanceType { GenericArguments.Count: 1 } owner ||
                owner.ContainsGenericParameter)
            {
                return false;
            }

            var element = owner.GenericArguments[0];
            bool isBase = ArrayPoolIdentity(owner.ElementType, ArrayPoolName);
            if (!isBase && !ArrayPoolIdentity(owner.ElementType, SharedArrayPoolName)) return false;
            if (element is ByReferenceType or PointerType or FunctionPointerType ||
                element.MetadataType is MetadataType.Void or MetadataType.TypedByReference || IsSpanLikeType(element))
            {
                return false;
            }
            if (isBase && !method.HasThis && method.Name == "get_Shared" && args.Length == 0 &&
                method.ReturnType is GenericInstanceType { GenericArguments.Count: 1 } returned &&
                ArrayPoolIdentity(returned.ElementType, ArrayPoolName) && Matches(returned.GenericArguments[0], element))
            {
                result = SharedArrayPool(vm, element);
                return true;
            }

            if (!method.HasThis || target is not GuestArrayPool receiver || !Matches(receiver.Element, element) ||
                !ReferenceEquals(receiver.Owner, vm.ArrayPools))
            {
                return false;
            }

            switch (method.Name, args)
            {
                case ("Rent", [int minimumLength]) when CapabilityType(method.Parameters[0].ParameterType, "System.Int32") &&
                    PoolVector(method.ReturnType, element):
                    result = RentArray(vm, receiver, minimumLength);
                    return true;
                case ("Return", [Array or null, bool clearArray]) when CapabilityType(method.ReturnType, "System.Void") &&
                    PoolVector(method.Parameters[0].ParameterType, element) &&
                    CapabilityType(method.Parameters[1].ParameterType, "System.Boolean"):
                    ReturnArray(vm, receiver, (Array?)args[0], clearArray);
                    return true;
                default:
                    return false;
            }
        }

        private static bool PoolVector(TypeReference type, TypeReference element) =>
            type is ArrayType { IsVector: true } array && Matches(array.ElementType, element);

        private static GuestArrayPool SharedArrayPool(ManagedVm vm, TypeReference element)
        {
            var state = vm.ArrayPools ??= new ArrayPools();
            string key = ManagedVm.TypeKey(element);
            if (!state.Pools.TryGetValue(key, out var pool))
            {
                state.Pools.Add(key, pool = new GuestArrayPool(ClosedArrayPool(SharedArrayPoolName, element), state));
            }
            return pool;
        }

        private static uint PoolBucketLength(int length) => BitOperations.RoundUpToPowerOf2((uint)Math.Max(SmallestPooledArray, length));

        private static bool FitsArrayBudget(long length, int elementBytes) =>
            length <= MaxCollectionLength && length * elementBytes <= ManagedVm.MaxBlockBytes;

        private static int PoolElementBytes(ManagedVm vm, TypeReference type)
        {
            if (type.IsValueType && (type.IsPrimitive && type.MetadataType is not (MetadataType.IntPtr or MetadataType.UIntPtr) ||
                IsWideNumericType(type) || IsBigIntegerType(type)))
            {
                return vm.SizeOf(type);
            }
            if (!type.IsValueType) return IntPtr.Size;

            // Other value types occupy individual object slots in VM arrays. Explicit-layout
            // and inline values can also have backing storage of the declared managed size.
            var definition = vm.FindGuestType(type);
            int size = definition is { IsExplicitLayout: true } || vm.InlineShape(type) != null ?
                vm.SizeOf(type) : Math.Max(0, definition?.ClassSize ?? 0);
            return (int)Math.Min(ManagedVm.MaxBlockBytes + 1L, size + 16L * IntPtr.Size);
        }

        private static Array RentArray(ManagedVm vm, GuestArrayPool pool, int minimumLength)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(minimumLength);
            if (minimumLength == 0) return vm.EmptyArray(pool.Element, GenericContext.Empty);

            int elementBytes = pool.ElementBytes ??= PoolElementBytes(vm, pool.Element);
            if (!FitsArrayBudget(minimumLength, elementBytes))
            {
                throw new VmLimitException("Array pool buffer exceeds the mod allocation budget.");
            }

            int rounded = (int)PoolBucketLength(minimumLength);
            bool canPool = FitsArrayBudget(rounded, elementBytes);
            int length = canPool ? rounded : minimumLength;
            int bytes = length * elementBytes;
            if (canPool && pool.Cached.Remove(length, out var array))
            {
                pool.Owner.CachedBytes -= bytes;
                pool.Loans.GetValue(array, static _ => new ArrayPoolLoan()).Active = true;
                return array;
            }

            vm.ChargeBlock(bytes);
            array = vm.NewArray(pool.Element, GenericContext.Empty, length);
            pool.Loans.Add(array, new ArrayPoolLoan());
            return array;
        }

        private static void ReturnArray(ManagedVm vm, GuestArrayPool pool, Array? array, bool clearArray)
        {
            ArgumentNullException.ThrowIfNull(array);
            if (array.Rank != 1 || array.GetLowerBound(0) != 0 || vm.ArrayElementType(array) is not { } element ||
                !vm.IsGuestAssignable(new ArrayType(element), new ArrayType(pool.Element)))
            {
                throw new ArgumentException("The array has the wrong element type for this pool.", nameof(array));
            }

            int length = array.Length;
            if (length == 0) return;
            int poolElementBytes = pool.ElementBytes ??= PoolElementBytes(vm, pool.Element);
            int elementBytes = Matches(element, pool.Element) ? poolElementBytes : PoolElementBytes(vm, element);
            long bytes = (long)length * elementBytes;
            uint bucketLength = PoolBucketLength(length);
            bool own = pool.Loans.TryGetValue(array, out var loan);
            if (own && !loan!.Active)
            {
                throw new ArgumentException("The array has already been returned to this pool.", nameof(array));
            }

            // Rounded rentals use normal buckets. A request near the VM limit can instead
            // receive its exact length, which may be returned but cannot be cached.
            if (clearArray)
            {
                if (bytes > ManagedVm.MaxBlockBytes)
                    throw new VmLimitException("Array pool clearing exceeds the mod byte budget.");
                vm.ChargeBlock((int)bytes);
                ClearArray(vm, array, 0, length);
            }
            if (bucketLength != (uint)length && (!own || FitsArrayBudget(bucketLength, poolElementBytes)))
            {
                throw new ArgumentException("The array length does not match a pool bucket.", nameof(array));
            }

            // A foreign or covariant array never becomes available to the pool. This also
            // keeps buffers from host APIs or a different mod VM out of the cache.
            if (!own) return;
            loan!.Active = false;
            if (bucketLength != (uint)length || !FitsArrayBudget(length, elementBytes)) return;

            int previouslyCached = pool.Cached.ContainsKey(length) ? (int)bytes : 0;
            if (pool.Owner.CachedBytes - previouslyCached + bytes > MaxCachedArrayPoolBytes) return;
            pool.Cached[length] = array;
            pool.Owner.CachedBytes += (int)bytes - previouslyCached;
        }
    }
}
