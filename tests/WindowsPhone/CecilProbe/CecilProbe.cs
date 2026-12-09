using System;
using System.IO;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Wp7CecilProbe
{
    public static class Reader
    {
        public static string Inspect(byte[] image)
        {
            FrameTimerChecks.Verify();
            using (var stream = HostViewChecks.CheckAndViewGuest(image).OpenRead())
            {
                var module = ModuleDefinition.ReadModule(stream, new ReaderParameters {
                    ReadingMode = ReadingMode.Deferred,
                    ReadSymbols = false
                });
                var entry = module.GetType("Wp7Guest.Entry");
                if (entry == null)
                    throw new InvalidOperationException("The expected guest type was not found.");

                var add = FindMethod(entry, "Run");
                var loop = FindMethod(entry, "GenericLoopAndCatch");
                if (add.Parameters.Count != 2 || !HasCode(add, Code.Add) || !HasCode(add, Code.Ret))
                    throw new InvalidOperationException("Unexpected addition method body.");

                bool list = false;
                foreach (var i in loop.Body.Instructions)
                {
                    var target = i.Operand as MethodReference;
                    var declaring = target == null ? null : target.DeclaringType as GenericInstanceType;
                    if (declaring != null && declaring.ElementType.FullName == "System.Collections.Generic.List`1" &&
                        declaring.GenericArguments.Count == 1 && declaring.GenericArguments[0].FullName == "System.Int32")
                        list = true;
                }

                bool exception = false;
                foreach (var handler in loop.Body.ExceptionHandlers)
                    if (handler.HandlerType == ExceptionHandlerType.Catch &&
                        handler.CatchType.FullName == "System.ArgumentOutOfRangeException")
                        exception = true;

                if (!list || !exception)
                    throw new InvalidOperationException("Generic List<int> operand or expected catch region was not decoded.");

                return "ADD=" + add.Body.Instructions.Count + "|LOOP=" + loop.Body.Instructions.Count +
                    "|HANDLERS=" + loop.Body.ExceptionHandlers.Count;
            }
        }

        private static MethodDefinition FindMethod(TypeDefinition owner, string name)
        {
            foreach (var method in owner.Methods)
                if (method.Name == name && method.HasBody)
                    return method;
            throw new InvalidOperationException("Missing method body: " + name);
        }

        private static bool HasCode(MethodDefinition method, Code code)
        {
            foreach (var instruction in method.Body.Instructions)
                if (instruction.OpCode.Code == code)
                    return true;
            return false;
        }
    }
}
