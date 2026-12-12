using ManagedILInterpreter;
using PortableGuest;

internal static class Checks
{
    private static int Invoke(IlSession vm, string name, params int[] values) =>
        (int)vm.InvokeStatic(typeof(Rules).FullName, name, typeof(int),
            values.Select(_ => typeof(int)).ToArray(), values.Cast<object>().ToArray());

    internal static void Run(IlSession vm, IlPackage package)
    {
        int[] edges = [int.MinValue, -101, -1, 0, 1, 31, 32, 99, int.MaxValue];
        foreach (int a in edges)
        {
            if (Invoke(vm, nameof(Rules.FieldCopies), a) != Rules.FieldCopies(a))
                throw new Exception("Cached field initialization, copy, inheritance or writeback mismatch");
            if (Invoke(vm, nameof(Rules.StructAliases), a) != Rules.StructAliases(a))
                throw new Exception("Recursive struct calls, box identity or scalar copy mismatch");
            if (Invoke(vm, nameof(Rules.StackSnapshots), a) != Rules.StackSnapshots(a))
                throw new Exception("Struct assignment, retained slot address or boxed copy mismatch");
            foreach (int b in edges)
            {
                if (Invoke(vm, nameof(Rules.Compare), a, b) != Rules.Compare(a, b) ||
                    Invoke(vm, nameof(Rules.ScalarCalls), a, b) != Rules.ScalarCalls(a, b) ||
                    Invoke(vm, nameof(Rules.Wide), a, b) != Rules.Wide(a, b) ||
                    Invoke(vm, nameof(Rules.WideMix), a, b) != Rules.WideMix(a, b) ||
                    Invoke(vm, nameof(Rules.WideCast), a, b) != Rules.WideCast(a, b) ||
                    Invoke(vm, nameof(Rules.StackWide), a, b) != Rules.StackWide(a, b) ||
                    Invoke(vm, nameof(Rules.Mix), a, b) != Rules.Mix(a, b) ||
                    Invoke(vm, nameof(Rules.Nested), a, b) != Rules.Nested(a, b))
                    throw new Exception($"Integer parity failed at {a}, {b}");
            }
        }
        foreach (int input in new[] { 3, 5, int.MaxValue, int.MinValue, 9 })
            if (Invoke(vm, nameof(Rules.WideCatch), input) != Rules.WideCatch(input))
                throw new Exception("Checked conversion or exception propagation mismatch");

        foreach (int mode in new[] { 0, 1, 2, 3, 4, 5, 0 })
            if (Invoke(vm, nameof(Rules.ScalarFailure), mode) != Rules.ScalarFailure(mode))
                throw new Exception("Cached scalar exception or recovery mismatch at " + mode);
        CheckLoopLimits(vm, package, nameof(Rules.StructLoop), Rules.StructLoop, ".get_Raw ", "..ctor ");
        CheckLoopLimits(vm, package, nameof(Rules.StackLoop), Rules.StackLoop, ".Blend ");
        CheckLoopLimits(vm, package, nameof(Rules.ScalarLoop), Rules.ScalarLoop, ".Product ", ".CompareWide ");
        using var structDepth = IlSession.Load(package, new IlLimits(1000, TimeSpan.FromSeconds(10), 2));
        for (int n = 0; n < 3; n++) Invoke(structDepth, nameof(Rules.StructLoop), 0);
        ExpectFailure(() => Invoke(structDepth, nameof(Rules.StructLoop), 1), "depth");
        using var numeric = IlSession.Load(package, new IlLimits(128, TimeSpan.FromSeconds(10)));
        int cold = Invoke(numeric, nameof(Rules.WideLoop), 1);
        var cost = numeric.LastInstructionCount;
        for (int i = 0; i < 3; i++)
            if (Invoke(numeric, nameof(Rules.WideLoop), 1) != cold ||
                cold != Rules.WideLoop(1) || numeric.LastInstructionCount != cost)
                throw new Exception("Numeric call count changed after warmup");
        var stopped = ExpectFailure(() => Invoke(numeric, nameof(Rules.WideLoop), 100), "instructions");
        var trace = IlSession.GetGuestStackTrace(stopped) ?? "";
        if (numeric.LastInstructionCount != 129 || !trace.Contains(".Spin ") || !trace.Contains(".Twice ") ||
            !trace.Contains(".WideLoop ") || Invoke(numeric, nameof(Rules.WideLoop), 1) != cold)
            throw new Exception("Numeric budget, trace or recovery mismatch " + trace);

        using var nearDepth = IlSession.Load(package, new IlLimits(1000, TimeSpan.FromSeconds(10), 3));
        for (int i = 0; i < 3; i++)
            if (Invoke(nearDepth, nameof(Rules.WideLoop), 0) != Rules.WideLoop(0))
                throw new Exception("Unexpected numeric fallback");
        ExpectFailure(() => Invoke(nearDepth, nameof(Rules.WideLoop), 1), "depth");
        foreach (int selector in new[] { 1, 0, 1, 0 })
        {
            if (Invoke(vm, nameof(Rules.StructCopy), selector) != Rules.StructCopy(selector) ||
                Invoke(vm, nameof(Rules.StructLoop), selector + 17) != Rules.StructLoop(selector + 17))
                throw new Exception("Struct getter, mutation, tuple or box alias mismatch");
            if (Invoke(vm, nameof(Rules.Reuse), selector) != Rules.Reuse(selector))
                throw new Exception("Frame reuse, reentry, value copies or exception recovery mismatch");
            if (Invoke(vm, nameof(Rules.ListSpan), selector) != Rules.ListSpan(selector))
                throw new Exception("List span alias mismatch");
            if (Invoke(vm, nameof(Rules.Dispatch), selector) != Rules.Dispatch(selector))
                throw new Exception("Interface, override or generic binding mismatch");
        }
        if (Invoke(vm, nameof(Rules.Recursive), 5) != 5 || Invoke(vm, nameof(Rules.CheckedAdd), 2, 3) != 5)
            throw new Exception("Ordinary dispatch fallback");
        ExpectFailure(() => Invoke(vm, nameof(Rules.CheckedAdd), int.MaxValue, 1), "Overflow");
        ExpectFailure(() => Invoke(vm, nameof(Rules.WideOverflow), int.MaxValue), "Overflow");
        ExpectFailure(() => vm.InvokeStatic(typeof(Initialized).FullName, "Identity", typeof(int), [typeof(int)], 1),
            "initializ");

        using var shallow = IlSession.Load(package, new IlLimits(1000, TimeSpan.FromSeconds(10), 1));
        if (Invoke(shallow, "Calls", 0) != 17) throw new Exception("Unreached call rejected");
        ExpectFailure(() => Invoke(shallow, "Calls", 1), "depth");
        ExpectFailure(() => Invoke(shallow, nameof(Rules.Wide), 1, 2), "depth");

        using var wideLimit = IlSession.Load(package, new IlLimits(3, TimeSpan.FromSeconds(10)));
        ExpectFailure(() => Invoke(wideLimit, nameof(Rules.Wide), 1, 2), "instructions");
        if (wideLimit.LastInstructionCount != 4) throw new Exception("Wide dispatch budget");

        var limit = new IlLimits(16, TimeSpan.FromSeconds(10));
        using var limited = IlSession.Load(package, limit);
        var failure = ExpectFailure(() => Invoke(limited, "Calls", 10), "instructions");
        string stack = IlSession.GetGuestStackTrace(failure) ?? "";
        if (limited.LastInstructionCount != 17 || !stack.Contains(".Step ") || !stack.Contains(".Calls ") ||
            Invoke(limited, "Calls", 0) != 17) throw new Exception("Budget, trace or recovery mismatch " + stack);

        Console.WriteLine("PASS integer parity, fallback, dispatch, initializers, budgets and guest stack");
    }

    private static void CheckLoopLimits(IlSession vm, IlPackage package, string loop, Func<int, int> direct,
        params string[] expectedFrames)
    {
        int one = Invoke(vm, loop, 1);
        long first = vm.LastInstructionCount;
        int two = Invoke(vm, loop, 2);
        long second = vm.LastInstructionCount;
        if (one != direct(1) || two != direct(2) || second <= first)
            throw new Exception($"Invalid {loop} cost");

        // Exhaust the budget at each instruction of one more loop iteration.
        // Warm the method before each failure to exercise the cached bindings.
        var missing = new HashSet<string>(expectedFrames);
        for (long limit = first; limit < second; limit++)
        {
            using var bounded = IlSession.Load(package, new IlLimits(limit, TimeSpan.FromSeconds(10)));
            for (int n = 0; n < 2; n++)
                if (Invoke(bounded, loop, 1) != one || bounded.LastInstructionCount != first)
                    throw new Exception($"{loop} instruction count changed after warmup");
            var failure = ExpectFailure(() => Invoke(bounded, loop, 2), "instructions");
            string trace = IlSession.GetGuestStackTrace(failure) ?? "";
            missing.RemoveWhere(trace.Contains);
            if (bounded.LastInstructionCount != limit + 1 || !trace.Contains("." + loop + " ") ||
                Invoke(bounded, loop, 1) != one)
                throw new Exception($"{loop} budget or recovery mismatch at {limit} {trace}");
        }
        if (missing.Count != 0) throw new Exception("Missing budget frames " + string.Join(", ", missing));
    }

    private static Exception ExpectFailure(Action test, string text)
    {
        try { test(); }
        catch (Exception ex) when (ex.ToString().Contains(text, StringComparison.OrdinalIgnoreCase)) { return ex; }
        throw new Exception("Expected failure containing " + text);
    }
}
