using Mono.Cecil;
using Mono.Cecil.Cil;

namespace ManagedILInterpreter
{
    internal partial class ManagedVm
    {
        // Keep structural IL checks on the whole method, but only follow calls on paths
        // allowed by the framework and guest domain capabilities.
        private HashSet<Instruction>? ReachablePlatformInstructions(MethodDefinition method)
        {
            bool framework = PackageAssemblies.IsFramework(method.Module.Assembly.Name);
            var body = method.Body;
            Dictionary<Instruction, Instruction>? knownEdges = null;
            foreach (var branch in body.Instructions)
            {
                var code = branch.OpCode.Code;
                if (code is not (Code.Brtrue or Code.Brtrue_S or Code.Brfalse or Code.Brfalse_S) ||
                    branch.Previous is not { Operand: MethodReference getter } call ||
                    !((framework && call.OpCode.Code == Code.Call && ReturnsDynamicCodeCapability(getter)) ||
                      ReadsGuestDomainTrust(call, getter))) continue;
                var successor = code is Code.Brfalse or Code.Brfalse_S ? branch.Operand as Instruction : branch.Next;
                if (successor != null) (knownEdges ??= [])[branch] = successor;
            }
            if (knownEdges == null) return null;

            // A branch or handler may supply a different stack value at the conditional.
            foreach (var instruction in body.Instructions)
            {
                if (instruction.Operand is Instruction target) RemoveEntry(target);
                if (instruction.Operand is Instruction[] targets)
                    foreach (var entry in targets) RemoveEntry(entry);
            }
            var pending = new Stack<Instruction>();
            pending.Push(body.Instructions[0]);
            foreach (var handler in body.ExceptionHandlers)
            {
                AddHandler(handler.FilterStart);
                AddHandler(handler.HandlerStart);
            }
            if (knownEdges.Count == 0) return null;
            var reachable = new HashSet<Instruction>();
            while (pending.TryPop(out var current))
            {
                if (!reachable.Add(current)) continue;
                if (knownEdges.TryGetValue(current, out var successor))
                {
                    pending.Push(successor);
                    continue;
                }
                if (current.Operand is Instruction jump) pending.Push(jump);
                if (current.Operand is Instruction[] jumps)
                    foreach (var entry in jumps) pending.Push(entry);
                if (current.OpCode.FlowControl is not (FlowControl.Branch or FlowControl.Return or FlowControl.Throw) &&
                    current.Next != null) pending.Push(current.Next);
            }
            return reachable;

            void AddHandler(Instruction? entry)
            {
                if (entry == null) return;
                RemoveEntry(entry);
                pending.Push(entry);
            }

            void RemoveEntry(Instruction entry)
            {
                knownEdges.Remove(entry);
                if (entry.OpCode.Code == Code.Callvirt && entry.Next is { } branch) knownEdges.Remove(branch);
            }
        }

        private bool ReadsGuestDomainTrust(Instruction call, MethodReference getter) =>
            call.OpCode.Code == Code.Callvirt && ManagedBcl.IsGuestDomainTrustGetter(getter) &&
            call.Previous is { OpCode.Code: Code.Call, Operand: MethodReference current } &&
            ManagedBcl.IsGuestCurrentDomainGetter(current) && FindGuestType(getter.DeclaringType) == null;

        private bool ReturnsDynamicCodeCapability(MethodReference getter)
        {
            if (getter.HasThis || getter.HasParameters || getter.ReturnType.MetadataType != MetadataType.Boolean)
                return false;
            if (IsDynamicCodeFlag(getter)) return true;
            // Recognize an exact forwarding getter in a game-provided framework library.
            if (FindGuestType(getter.DeclaringType) == null ||
                FindMethod(getter, getter.DeclaringType) is not { Method.HasBody: true } target ||
                target.Method.Body.HasExceptionHandlers) return false;
            return target.Method.Body.Instructions is
                [{ OpCode.Code: Code.Call, Operand: MethodReference forwarded }, { OpCode.Code: Code.Ret }] &&
                IsDynamicCodeFlag(forwarded);
        }

        private bool IsDynamicCodeFlag(MethodReference method) =>
            method.DeclaringType.FullName == "System.Runtime.CompilerServices.RuntimeFeature" &&
            method.Name is "get_IsDynamicCodeSupported" or "get_IsDynamicCodeCompiled" &&
            FindGuestType(method.DeclaringType) == null && ManagedBcl.IsRuntimeCapabilityCall(method);
    }
}
