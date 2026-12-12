using System;
using System.Collections.Generic;
using System.IO;
using Mono.Cecil;

namespace ManagedILInterpreter;

/// <summary>Single-threaded, offline interpreter for trusted integer rule DLLs on WP7.</summary>
public sealed class Int32Session
{
    private readonly ModuleDefinition module;
    private readonly Dictionary<MethodDefinition, Int32Plan> plans = new Dictionary<MethodDefinition, Int32Plan>();
    private readonly int limit;
    private int[] slots = new int[0];

    public int LastInstructionCount { get; private set; }

    public Int32Session(byte[] image, int instructionLimit = 1_000_000)
    {
        if (image == null) throw new ArgumentNullException("image");
        if (image.Length > 1024 * 1024) throw new ArgumentException("Image exceeds 1 MiB.");
        if (instructionLimit <= 0) throw new ArgumentOutOfRangeException("instructionLimit");
        limit = instructionLimit;
        // Cecil 0.9.6 copies the PE sections when reading the module.
        using (var stream = new MemoryStream(image, false))
            module = ModuleDefinition.ReadModule(stream);
        if (module.Assembly == null || module.Types.Count == 0 || module.Types[0].Name != "<Module>")
            throw new NotSupportedException("Expected a managed assembly.");
        RejectInitializer(module.Types[0]);
    }

    private static void RejectInitializer(TypeDefinition type)
    {
        foreach (var method in type.Methods)
            if (method.Name == ".cctor") throw new NotSupportedException("Initializers require the full interpreter.");
    }

    public int InvokeStatic(string typeName, string methodName, params int[] arguments)
    {
        LastInstructionCount = 0;
        if (arguments == null) throw new ArgumentNullException("arguments");
        var type = module.GetType(typeName);
        if (type == null || !type.IsPublic || type.HasGenericParameters)
            throw new NotSupportedException("Expected a public non-generic top-level type.");
        RejectInitializer(type);
        MethodDefinition? selected = null;
        foreach (var method in type.Methods)
        {
            if (!method.IsPublic || method.Name != methodName || method.Parameters.Count != arguments.Length ||
                !Int32Plan.HasSignature(method)) continue;
            if (selected != null) throw new NotSupportedException("Ambiguous entry point.");
            selected = method;
        }
        if (selected == null) throw new NotSupportedException("Expected public static Int32 method with Int32 arguments.");
        if (!plans.TryGetValue(selected, out var plan))
        {
            plan = Int32Plan.TryCreate(selected, _ => true) ??
                throw new NotSupportedException("Unsupported integer IL in " + selected.FullName);
            if (plans.Count < 128) plans.Add(selected, plan);
        }
        if (slots.Length < plan.Slots) slots = new int[plan.Slots];
        Array.Copy(arguments, slots, arguments.Length);
        var budget = new Budget { Limit = limit };
        try
        {
            budget.Tick();
            return plan.Run(ref budget, slots);
        }
        finally { LastInstructionCount = budget.Count; }
    }

    private struct Budget : IInt32Budget
    {
        internal int Limit, Count;
        public void Tick()
        {
            if (Count == Limit) throw new InvalidOperationException("Instruction budget exceeded.");
            Count++;
        }
        public void EnterCall() => Tick();
        public void Fault(MethodDefinition method, int instruction) { }
    }
}
