using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal partial class ManagedVm
    {
        private sealed class GuestHandle(HandleEntry? entry)
        {
            public HandleEntry? Entry { get; set; } = entry;
            public override bool Equals(object? obj) => obj is GuestHandle other && ReferenceEquals(Entry, other.Entry);
            public override int GetHashCode() => Entry?.GetHashCode() ?? 0;
        }
        private sealed class HandleEntry(int kind)
        {
            public int Kind => kind;
            private object? strong;
            private WeakReference? weak;
            public PinLease? Pin;
            public object? Target
            {
                get => kind < 2 ? weak?.Target : strong;
                set
                {
                    if (kind < 2)
                    {
                        weak = new WeakReference(value, trackResurrection: kind == 1);
                    }
                    else
                    {
                        strong = value;
                    }
                }
            }
            public void Release()
            {
                Pin?.Release();
                Pin = null;
                weak = null;
                strong = null;
            }
        }
        private sealed class PinLease(VmPointer location) : IVmPointerAlias
        {
            private VmPointer? backing = location;
            private readonly int length = location.Length - checked((int)location.Offset);
            public VmPointer Pointer => new(this, 0, length, Access);
            public void Release() => backing = null;
            public object Owner => backing?.Owner ?? this;
            private void Access(int offset, byte[] data, bool write) =>
                (backing ?? throw new VmFaultException("Guest pinned memory has been released.")).Add(offset).Access(data, write);
        }
        private readonly HashSet<HandleEntry> handles = [];
        internal AlignedSlot AllocateRuntimeSlot(object? target, int kind, TypeReference element)
        {
            if (handles.Count >= 16384) throw new VmLimitException("Guest GCHandle budget exceeded.");
            var entry = new HandleEntry(kind) { Target = target };
            handles.Add(entry);
            void Verify()
            {
                if (!handles.Contains(entry)) throw new VmFaultException("Expired guest GC handle.");
            }
            return new AlignedSlot(new VmReference(() => { Verify(); return entry.Target; },
                value => { Verify(); entry.Target = value; }, element, entry));
        }

        internal bool FreeRuntimeSlot(object? address)
        {
            if (address is not AlignedSlot { Tag: 0, Slot.Owner: HandleEntry entry } || !handles.Remove(entry))
                throw new VmFaultException("Invalid guest GC handle.");
            entry.Release();
            return true;
        }

        private const string HandleType = "System.Runtime.InteropServices.GCHandle";
        internal static bool IsHandleApi(MethodReference method) => method.DeclaringType.FullName == HandleType &&
            method.Name is "Alloc" or "Free" or "get_IsAllocated" or "get_Target" or "set_Target" or
                "AddrOfPinnedObject" or "ToIntPtr" or "FromIntPtr" or "op_Explicit" or "op_Equality" or "op_Inequality" or "Equals" or "GetHashCode";

        private object? HandleApi(MethodReference method, object? target, object?[] args)
        {
            HandleEntry Active(HandleEntry? entry) => entry != null && handles.Contains(entry) ? entry :
                throw new InvalidOperationException("The guest GCHandle is not allocated.");
            void Assign(HandleEntry entry, object? value)
            {
                var pin = entry.Kind == 3 && value != null ? new PinLease(PinTarget(method, value)) : null;
                entry.Pin?.Release();
                entry.Pin = pin;
                entry.Target = value;
            }
            var value = target is VmReference slot ? slot.Value : target;
            var entry = (value as GuestHandle)?.Entry;
            switch (method.Name)
            {
                case "Alloc":
                    int kind = args.Length == 2 ? (int)args[1]! : 2;
                    if ((uint)kind > 3)
                    {
                        throw new ArgumentOutOfRangeException("type");
                    }

                    if (handles.Count >= 16_384)
                    {
                        throw new VmLimitException("Guest GCHandle budget exceeded.");
                    }

                    var fresh = new HandleEntry(kind);
                    Assign(fresh, args[0]);
                    handles.Add(fresh);
                    return new GuestHandle(fresh);
                case "Free":
                    var live = Active(entry);
                    handles.Remove(live);
                    live.Release();
                    if (target is VmReference address)
                    {
                        address.Value = new GuestHandle(null);
                    }
                    else if (value is GuestHandle boxed)
                    {
                        boxed.Entry = null;
                    }

                    return null;
                case "get_IsAllocated": return entry != null;
                case "get_Target": return Active(entry).Target;
                case "set_Target": Assign(Active(entry), args[0]); return null;
                case "AddrOfPinnedObject":
                    if (Active(entry).Kind != 3)
                    {
                        throw new InvalidOperationException("The guest GCHandle is not pinned.");
                    }

                    return (object?)entry!.Pin?.Pointer ?? (nint)0;
                case "ToIntPtr":
                case "op_Explicit" when method.ReturnType.MetadataType == MetadataType.IntPtr:
                    var token = (args[0] as GuestHandle)?.Entry;
                    return token == null ? (nint)0 : new VmPointer(token, 0, 0,
                        (_, _, _) => throw new VmFaultException("A GCHandle token has no addressable bytes."));
                case "FromIntPtr":
                case "op_Explicit":
                    return new GuestHandle(Active(args[0] is VmPointer { Owner: HandleEntry owner, Offset: 0 } ? owner : null));
                case "op_Equality" or "op_Inequality":
                    return (method.Name == "op_Equality") == ReferenceEquals(((GuestHandle)args[0]!).Entry, ((GuestHandle)args[1]!).Entry);
                case "Equals": return args[0] is GuestHandle other && ReferenceEquals(entry, other.Entry);
                case "GetHashCode": return entry?.GetHashCode() ?? 0;
                default: throw new VmFaultException($"Unmapped GCHandle method '{method}'.");
            }
        }

        private VmPointer PinTarget(MethodReference method, object value)
        {
            if (value is string text)
            {
                return StringData(text);
            }
            if (value is Array array && ArrayElementType(array) is { } element)
            {
                if (!element.IsValueType)
                {
                    throw new ArgumentException("Cannot pin an array of references.");
                }

                return AsPointer(new VmReference(() => array.GetValue(0), v => array.SetValue(v, 0), element, array, 0));
            }
            var types = method.Module.TypeSystem;
            var type = value switch
            {
                GuestObject { IsStruct: true } obj => obj.Type,
                GuestEnum item => item.Type,
                bool => types.Boolean,
                char => types.Char,
                sbyte => types.SByte,
                byte => types.Byte,
                short => types.Int16,
                ushort => types.UInt16,
                int => types.Int32,
                uint => types.UInt32,
                long => types.Int64,
                ulong => types.UInt64,
                float => types.Single,
                double => types.Double,
                _ => throw new ArgumentException("The target contains managed references or has no guest layout.")
            };
            return AsPointer(Unbox(value, type, GenericContext.Empty).Typed(type));
        }

        private void ReleaseMemory()
        {
            foreach (var block in allocations.Keys)
            {
                block.Release();
            }

            allocations.Clear();
            marshalRecords.Clear();
            marshalRegions.Clear();
            marshalBases.Clear();
            foreach (var entry in handles)
            {
                entry.Release();
            }

            handles.Clear();
        }
    }
}
