using System;
using ManagedILInterpreter;

internal static class Checks
{
    private const string Rules = "PortableGuest.Rules";

    internal static string Run(byte[] image)
    {
        var vm = new Int32Session(image);
        int damage = vm.InvokeStatic(Rules, "Damage", 100, 35, 10);
        if (damage != 75 || vm.InvokeStatic(Rules, "Damage", 3, 35, 10) != 0 ||
            vm.InvokeStatic(Rules, "Damage", 3, 1, 10) != 2)
            throw new Exception("Damage branches");
        int expected = 17;
        for (int i = 0; i < 1000; i++)
            expected = unchecked((expected ^ i) * 1664525 + 1013904223);
        int loop = vm.InvokeStatic(Rules, "Arithmetic", 1000);
        int calls = vm.InvokeStatic(Rules, "Calls", 1000);
        int ticks = vm.LastInstructionCount;
        if (expected != loop || expected != calls || vm.InvokeStatic(Rules, "Calls", 0) != 17)
            throw new Exception("Loop or direct call");
        if (vm.InvokeStatic(Rules, "Mix", -1, 32) != 0) throw new Exception("Shift");
        Reject(vm, Rules, "Step", 1, 2);
        Reject(vm, Rules, "ListSum", 5);
        Reject(vm, Rules, "CheckedAdd", 1, 2);
        Reject(vm, Rules, "Recursive", 2);
        Reject(vm, "PortableGuest.Initialized", "Identity", 1);
        var limited = new Int32Session(image, 32);
        try
        {
            limited.InvokeStatic(Rules, "Calls", 1000);
            throw new Exception("Budget ignored");
        }
        catch (InvalidOperationException)
        {
            if (limited.LastInstructionCount != 32 || limited.InvokeStatic(Rules, "Calls", 0) != 17)
                throw new Exception("Budget reset");
        }
        return "health=" + damage + " loop=" + loop + " calls=" + calls + " ticks=" + ticks;
    }

    private static void Reject(Int32Session vm, string type, string method, params int[] args)
    {
        try { vm.InvokeStatic(type, method, args); }
        catch (NotSupportedException) { return; }
        throw new Exception("Expected rejection of " + method);
    }
}
