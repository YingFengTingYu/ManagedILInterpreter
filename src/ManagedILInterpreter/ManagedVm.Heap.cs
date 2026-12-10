using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal partial class ManagedVm
    {
        private readonly Dictionary<VmMemoryBlock, (int Length, bool CoTask)> allocations = [];
        private int heapBytes;
        internal int RawHeapBytes => heapBytes;
        internal const int RawHeapLimit = 16 * MaxBlockBytes;

        internal static bool IsHeapApi(MethodReference method)
        {
            if (method.DeclaringType.FullName != "System.Runtime.InteropServices.Marshal" || method.HasThis)
            {
                return false;
            }

            return method.Name switch
            {
                "AllocHGlobal" or "AllocCoTaskMem" => method.Parameters.Count == 1,
                "ReAllocHGlobal" or "ReAllocCoTaskMem" => method.Parameters.Count == 2,
                "FreeHGlobal" or "FreeCoTaskMem" => method.Parameters.Count == 1,
                "ReadByte" or "ReadInt16" or "ReadInt32" or "ReadInt64" or "ReadIntPtr" =>
                    method.Parameters.Count is 1 or 2 && method.Parameters[0].ParameterType.MetadataType == MetadataType.IntPtr,
                "WriteByte" or "WriteInt16" or "WriteInt32" or "WriteInt64" or "WriteIntPtr" =>
                    method.Parameters.Count is 2 or 3 && method.Parameters[0].ParameterType.MetadataType == MetadataType.IntPtr,
                "Copy" => method.Parameters.Count == 4 && method.Parameters.Any(p => p.ParameterType is ArrayType),
                _ => false
            };
        }

        private object? HeapApi(MethodReference method, object?[] args)
        {
            bool coTask = method.Name.Contains("CoTask", StringComparison.Ordinal);
            if (method.Name.StartsWith("Alloc", StringComparison.Ordinal))
            {
                return AllocateHeap(Integral(args[0]!), coTask);
            }

            if (method.Name.StartsWith("Free", StringComparison.Ordinal))
            {
                if (args[0] is nint zero && zero == 0)
                {
                    return null;
                }

                FreeHeap(args[0], coTask);
                return null;
            }
            if (method.Name.StartsWith("ReAlloc", StringComparison.Ordinal))
            {
                if (args[0] is nint zero && zero == 0)
                {
                    return AllocateHeap(Integral(args[1]!), coTask);
                }

                var old = HeapBlock(args[0], coTask);
                var previous = allocations[old].Length;
                var replacement = AllocateHeap(Integral(args[1]!), coTask, previous);
                var bytes = new byte[Math.Min(previous, replacement.Length)];
                old.Pointer.Access(bytes, false);
                replacement.Access(bytes, true);
                MoveMarshalOwner(old, replacement);
                allocations.Remove(old);
                old.Release();
                return replacement;
            }
            if (method.Name == "Copy")
            {
                bool fromArray = args[0] is Array;
                var array = (Array?)args[fromArray ? 0 : 1] ?? throw new ArgumentNullException("array");
                int index = (int)args[fromArray ? 1 : 2]!, count = (int)args[3]!;
                var element = ((ArrayType)method.Parameters[fromArray ? 0 : 1].ParameterType).ElementType;
                int unit = MemorySize(element);
                if (index < 0 || count < 0 || count > array.Length - index)
                {
                    throw new ArgumentOutOfRangeException();
                }

                if (count == 0)
                {
                    return null;
                }

                int length = checked(unit * count);
                ChargeBlock(length);
                var data = new byte[length];
                var location = AsPointer(args[fromArray ? 2 : 0]);
                var vector = AsPointer(new VmReference(() => array.GetValue(index), v => array.SetValue(v, index), element, array, index));
                (fromArray ? vector : location).Access(data, false);
                (fromArray ? location : vector).Access(data, true);
                return null;
            }
            bool write = method.Name.StartsWith("Write", StringComparison.Ordinal);
            var type = write ? method.Parameters[^1].ParameterType : method.ReturnType;
            int offset = args.Length == (write ? 3 : 2) ? (int)args[1]! : 0;
            var destination = AsPointer(args[0]).Add(offset);
            if (method.Name is "WriteIntPtr" or "ReadIntPtr")
            {
                var data = new byte[GuestPointerSize];
                if (write)
                {
                    ulong bits = args[^1] is VmPointer value ? MarshalAddress(value) : unchecked((ulong)(nuint)(nint)Integral(args[^1]!));
                    StoreMarshalAddress(data, bits);
                    destination.Access(data, true);
                    return null;
                }
                destination.Access(data, false);
                ulong raw = LoadMarshalAddress(data);
                return (object?)MarshalPointer(raw) ?? unchecked((nint)(nuint)raw);
            }
            var address = MemoryAddress(destination, type);
            if (!write)
            {
                return address.Value;
            }

            address.Value = args[^1];
            return null;
        }

        private VmMemoryBlock HeapBlock(object? value, bool coTask)
        {
            if (value is not VmPointer { Owner: VmMemoryBlock block, Offset: 0 } ||
                !allocations.TryGetValue(block, out var entry) || entry.CoTask != coTask)
            {
                throw new VmFaultException("Expected a live guest allocation from the matching allocator.");
            }

            return block;
        }

        internal void FreeHeap(object? pointer, bool coTask)
        {
            var block = HeapBlock(pointer, coTask);
            ReleaseMarshalOwner(block);
            ForgetMarshalAddress(block);
            heapBytes -= allocations[block].Length;
            allocations.Remove(block);
            block.Release();
        }

        internal VmPointer AllocateHeap(long size, bool coTask, int replacing = 0)
        {
            if (size < 0 || size > MaxBlockBytes || allocations.Count >= 16_384 ||
                heapBytes - replacing + size > RawHeapLimit)
            {
                throw new VmLimitException("Guest heap allocation exceeds the byte budget.");
            }

            var block = new VmMemoryBlock((int)size, "Guest heap memory has been released.");
            allocations.Add(block, ((int)size, coTask));
            heapBytes += (int)size - replacing;
            return block.Pointer;
        }
    }
}
