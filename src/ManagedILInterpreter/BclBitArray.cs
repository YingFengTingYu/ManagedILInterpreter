using System.Collections;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const string BitArrayName = "System.Collections.BitArray";
        private sealed record BitArrayValue(TypeReference Type, BitArray Bits) : IFrameworkValue;

        private static bool TryBitArray(ManagedVm vm, MethodReference site, object? target, object?[] args,
            bool construct, out object? result)
        {
            result = null;
            if (site.DeclaringType.FullName != BitArrayName || !site.HasThis ||
                FrameworkTypeDefinition(site.DeclaringType) is not { Module.Assembly.Name.Name: "System.Private.CoreLib" } definition ||
                !IsPublicCollectionMember(vm, site, definition))
            {
                return false;
            }

            if (construct && site.Name == ".ctor")
            {
                if (args is [int] or [int, bool])
                {
                    int count = (int)args[0]!;
                    CheckLength(count);
                    ChargeBits(vm, count);
                    result = new BitArrayValue(site.DeclaringType, new BitArray(count, args is [_, true]));
                    return true;
                }
                if (site.Parameters is [{ ParameterType.FullName: BitArrayName }])
                {
                    var source = (BitArrayValue?)args[0] ?? throw new ArgumentNullException("bits");
                    ChargeBits(vm, source.Bits.Length);
                    result = new BitArrayValue(site.DeclaringType, new BitArray(source.Bits));
                    return true;
                }
                return false;
            }

            if (target is not BitArrayValue value)
            {
                return false;
            }

            switch (site.Name)
            {
                case "get_Length": result = value.Bits.Length; return true;
                case "Get" or "get_Item": result = value.Bits.Get((int)args[0]!); return true;
                case "Set" or "set_Item": value.Bits.Set((int)args[0]!, (bool)args[1]!); return true;
                case "SetAll":
                    ChargeBits(vm, value.Bits.Length);
                    value.Bits.SetAll((bool)args[0]!);
                    return true;
                case "And" or "Or":
                    var other = (BitArrayValue?)args[0] ?? throw new ArgumentNullException("value");
                    if (value.Bits.Length == other.Bits.Length)
                    {
                        ChargeBits(vm, value.Bits.Length);
                    }
                    if (site.Name == "And") value.Bits.And(other.Bits);
                    else value.Bits.Or(other.Bits);
                    result = value;
                    return true;
                default: return false;
            }
        }

        private static void ChargeBits(ManagedVm vm, int bits) => vm.ChargeBlock((bits + 31) / 32 * sizeof(int));
    }
}
