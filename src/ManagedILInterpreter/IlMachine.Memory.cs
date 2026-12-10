using Mono.Cecil;
using Mono.Cecil.Cil;

namespace ManagedILInterpreter
{
    internal static partial class IlMachine
    {
        private sealed partial class Frame
        {
            private void Block(Code code)
            {
                long count = Bits(Pop());
                if (code == Code.Localloc)
                {
                    Vm.ReserveBlock(count);
                    if (count == 0)
                    {
                        stack.Push((nint)0);
                    }
                    else
                    {
                        var block = new VmMemoryBlock((int)count, "Guest stack memory has left its frame.");
                        (stackBlocks ??= []).Add(block);
                        stack.Push(block.Pointer);
                    }
                    return;
                }
                if (count < 0 || count > ManagedVm.MaxBlockBytes)
                {
                    throw new VmLimitException("Invalid guest block size.");
                }

                var source = Pop();
                var destination = Pop();
                if (count == 0)
                {
                    return;
                }

                Vm.ChargeBlock((int)count);
                var bytes = new byte[(int)count];
                if (code == Code.Cpblk)
                {
                    Vm.AsPointer(source).Access(bytes, false);
                }
                else
                {
                    Array.Fill(bytes, unchecked((byte)Bits(source)));
                }

                Vm.AsPointer(destination).Access(bytes, true);
            }

            private VmReference TypedAddress(object? address, TypeReference type)
            {
                type = Vm.ResolveType(type, generics);
                // Known framework enums store signed 32-bit values. The matching indirect
                // opcodes can access those bits directly through the typed slot.
                bool enumIndirect = (type.MetadataType, current.OpCode.Code) is
                    (MetadataType.Int32, Code.Ldind_I4 or Code.Stind_I4) or (MetadataType.UInt32, Code.Ldind_U4);
                // A managed bool slot uses byte indirect opcodes even when its enclosing value
                // contains references and has no transferable byte layout.
                bool booleanIndirect = current.OpCode.Code is Code.Ldind_I1 or Code.Ldind_U1 or Code.Stind_I1;
                bool matchingIntegerSlot = address is VmReference { ElementType: { } slotType } &&
                    (current.OpCode.Code, slotType.MetadataType) is
                        (Code.Ldind_I1 or Code.Ldind_U1 or Code.Stind_I1, MetadataType.Byte or MetadataType.SByte) or
                        (Code.Ldind_I2 or Code.Ldind_U2 or Code.Stind_I2, MetadataType.Int16 or MetadataType.UInt16 or MetadataType.Char) or
                        (Code.Ldind_I4 or Code.Ldind_U4 or Code.Stind_I4, MetadataType.Int32 or MetadataType.UInt32) or
                        (Code.Ldind_I8 or Code.Stind_I8, MetadataType.Int64 or MetadataType.UInt64);
                if (address is VmReference slot &&
                    (slot.ElementType == null || ManagedVm.TypeKey(type) == ManagedVm.TypeKey(slot.ElementType) ||
                    matchingIntegerSlot ||
                    booleanIndirect && slot.ElementType.MetadataType == MetadataType.Boolean ||
                    enumIndirect && ManagedBcl.IsBoundEnumType(slot.ElementType)))
                {
                    return slot;
                }

                if (address == null || address is nint n && n == 0)
                {
                    throw new NullReferenceException();
                }

                return Vm.MemoryAddress(Vm.AsPointer(address), type);
            }

            private TypeReference IndirectType(Code code)
            {
                var types = Method.Module.TypeSystem;
                return code switch
                {
                    Code.Ldind_I or Code.Stind_I => types.IntPtr,
                    Code.Ldind_I1 or Code.Stind_I1 => types.SByte,
                    Code.Ldind_U1 => types.Byte,
                    Code.Ldind_I2 or Code.Stind_I2 => types.Int16,
                    Code.Ldind_U2 => types.UInt16,
                    Code.Ldind_I4 or Code.Stind_I4 => types.Int32,
                    Code.Ldind_U4 => types.UInt32,
                    Code.Ldind_I8 or Code.Stind_I8 => types.Int64,
                    Code.Ldind_R4 or Code.Stind_R4 => types.Single,
                    Code.Ldind_R8 or Code.Stind_R8 => types.Double,
                    _ => throw Invalid($"No indirect type for {code}")
                };
            }

            private object PointerArithmetic(Code code, object? left, object? right)
            {
                if (left is AlignedSlot slot && code is Code.And or Code.Or)
                {
                    long mask = Bits(right);
                    if (code == Code.And && mask is >= 0 and < 8) return (nint)(slot.Tag & mask);
                    if (code == Code.And && ~mask is >= 0 and < 8) return new AlignedSlot(slot.Slot, slot.Tag & (int)mask);
                    if (code == Code.Or && mask is >= 0 and < 8) return new AlignedSlot(slot.Slot, slot.Tag | (int)mask);
                    throw Invalid("Invalid tag mask for a runtime handle");
                }
                if (code is Code.Xor or Code.Shl or Code.Shr or Code.Shr_Un or Code.Or &&
                    (left is VmPointer { SymbolicId: not null } || right is VmPointer { SymbolicId: not null }))
                {
                    nint Number(object? value) => value is VmPointer { SymbolicId: { } id } p
                        ? checked(id + (nint)p.Offset) : (nint)Bits(value);
                    return Binary<nint, nuint>(code, Number(left), Number(right));
                }
                if (left is VmReference or VmPointer && right is VmReference or VmPointer)
                {
                    var a = Vm.AsPointer(left);
                    var b = Vm.AsPointer(right);
                    if (code != Code.Sub || !a.SameRegion(b))
                    {
                        throw Invalid("Cannot subtract unrelated guest addresses");
                    }

                    return checked((nint)(a.Offset - b.Offset));
                }
                return code switch
                {
                    Code.And when left is VmPointer p && right is int or nint && Bits(right) >= 0 && Bits(right) < p.Alignment =>
                        (nint)(p.Offset & Bits(right)),
                    Code.Add or Code.Add_Ovf or Code.Add_Ovf_Un when left is VmReference or VmPointer =>
                        Vm.AsPointer(left).Add(Bits(right)),
                    Code.Add or Code.Add_Ovf or Code.Add_Ovf_Un => Vm.AsPointer(right).Add(Bits(left)),
                    Code.Sub or Code.Sub_Ovf or Code.Sub_Ovf_Un when left is VmReference or VmPointer =>
                        Vm.AsPointer(left).Add(checked(-Bits(right))),
                    _ => throw Invalid($"Unsupported managed-address arithmetic '{code}'")
                };
            }
        }
    }
}
