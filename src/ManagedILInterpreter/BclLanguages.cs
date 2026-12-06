using System.Runtime.CompilerServices;
using Microsoft.VisualBasic.CompilerServices;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        // FSharp.Core represents [] as a real node whose TailOrNull is null. Compiled
        // pattern matches inspect that property directly instead of calling IsEmpty.
        private sealed class FSharpList(TypeReference type, object? head = null, FSharpList? tail = null) : IFrameworkValue
        {
            public TypeReference Type { get; } = type;
            public object? Head { get; } = head;
            public FSharpList? Tail { get; } = tail;
            public bool Empty => Tail is null;
        }

        private static readonly ConditionalWeakTable<ManagedVm, ManagedVm.AssemblyTypeCache<string, FSharpList>> EmptyFSharpLists = new();

        private static FSharpList EmptyFSharpList(ManagedVm vm, TypeReference type)
        {
            var descriptor = CacheFrameworkDescriptor(type);
            var lists = EmptyFSharpLists.GetOrCreateValue(vm).For(descriptor);
            var key = ManagedVm.TypeKey(descriptor);
            if (!lists.TryGetValue(key, out var list)) lists.Add(key, list = new FSharpList(descriptor));
            return list;
        }

        private static bool TryLanguage(ManagedVm vm, MethodReference method, GenericContext generics,
            object? target, object?[] args, out object? result)
        {
            result = null;
            var owner = OpenName(method.DeclaringType);
            if (owner is "Microsoft.VisualBasic.CompilerServices.ProjectData" or "Microsoft.VisualBasic.Information" or
                "Microsoft.VisualBasic.ErrObject" or "Microsoft.VisualBasic.Conversion")
                return TryVisualBasicError(vm, method, target, args, out result);
            if (owner == "Microsoft.VisualBasic.CompilerServices.Operators")
            {
                if (method.Name == "CompareString" && args.Length == 3)
                {
                    result = Operators.CompareString((string?)args[0], (string?)args[1], (bool)args[2]!);
                    return true;
                }
                if (method.Name == "ConcatenateObject" && args.Length == 2 && args.All(a => a is string or null))
                {
                    result = (string?)args[0] + (string?)args[1]; return true;
                }
            }
            // VB accepts its own numeric and boolean string formats. Let its scalar
            // conversion helpers perform those conversions with their actual semantics.
            if (owner == "Microsoft.VisualBasic.CompilerServices.Conversions" && args.Length == 1
                && args[0] is null or string or bool or char or int or uint or long or ulong or short or ushort or byte or sbyte or float or double)
            {
                switch (method.Name)
                {
                    case "ToInteger": result = Conversions.ToInteger(args[0]); return true;
                    case "ToLong": result = Conversions.ToLong(args[0]); return true;
                    case "ToDouble": result = Conversions.ToDouble(args[0]); return true;
                    case "ToBoolean": result = Conversions.ToBoolean(args[0]); return true;
                    case "ToString": result = Conversions.ToString(args[0]); return true;
                }
            }
            if (owner == "Microsoft.FSharp.Core.FSharpFunc`2" && method.Name == ".ctor" && args.Length == 0)
            {
                return true;
            }

            if (owner == "Microsoft.FSharp.Collections.FSharpList`1")
            {
                var type = vm.ResolveType(method.DeclaringType, generics);
                switch (method.Name)
                {
                    case "get_Empty" when args.Length == 0: result = EmptyFSharpList(vm, type); return true;
                    case "Cons" when args is [_, FSharpList tail]:
                        result = new FSharpList(type, vm.Copy(args[0]), tail); return true;
                }
                if (target is not FSharpList list)
                {
                    return false;
                }

                switch (method.Name)
                {
                    case "get_IsEmpty": result = list.Empty; return true;
                    case "get_TailOrNull": result = list.Tail; return true;
                    case "get_HeadOrDefault":
                        result = list.Empty ? vm.Default(((GenericInstanceType)type).GenericArguments[0], GenericContext.Empty) : vm.Copy(list.Head);
                        return true;
                    case "get_Head" when !list.Empty: result = vm.Copy(list.Head); return true;
                    case "get_Tail" when !list.Empty: result = list.Tail; return true;
                    case "get_Head" or "get_Tail": throw new InvalidOperationException("The input list was empty.");
                    case "get_Length":
                        int length = 0;
                        for (var node = list; !node.Empty; node = node.Tail!) { vm.Tick(); length++; }
                        result = length; return true;
                }
            }
            if (owner == "Microsoft.FSharp.Collections.ListModule" && method is GenericInstanceMethod { GenericArguments.Count: 1 } replicate &&
                method.Name == "Replicate" && !method.HasThis && args is [int count, var value] &&
                method.Parameters is [var countParameter, var item] && CapabilityType(countParameter.ParameterType, "System.Int32") &&
                method.ReturnType is GenericInstanceType { ElementType.FullName: "Microsoft.FSharp.Collections.FSharpList`1", GenericArguments.Count: 1 } listType &&
                PackageAssemblies.IsFSharp(PackageAssemblies.Scope(method.DeclaringType)) && PackageAssemblies.IsFSharp(PackageAssemblies.Scope(listType)) &&
                Matches(item.ParameterType, replicate.GenericArguments[0]) && Matches(listType.GenericArguments[0], item.ParameterType))
            {
                if (count < 0) throw new ArgumentException("The input must be non-negative.", nameof(count));
                CheckLength(count);
                var repeated = EmptyFSharpList(vm, listType);
                for (int i = 0; i < count; i++)
                {
                    vm.Tick();
                    repeated = new FSharpList(listType, vm.Copy(value), repeated);
                }
                result = repeated;
                return true;
            }
            if (owner == "Microsoft.FSharp.Collections.ListModule" && method is GenericInstanceMethod generic &&
                method.Name == "Map" && args is [GuestObject closure, FSharpList source] && generic.GenericArguments.Count == 2)
            {
                var invoke = vm.FindGuestType(closure.Type)?.Methods.SingleOrDefault(m => m.Name == "Invoke" && m.Parameters.Count == 1)
                    ?? throw new VmFaultException($"F# function type '{closure.Type}' has no unary Invoke method.");
                var targetType = new GenericInstanceType(source.Type.GetElementType());
                targetType.GenericArguments.Add(vm.ResolveType(generic.GenericArguments[1], generics));
                var mapped = new List<object?>();
                for (var node = source; !node.Empty; node = node.Tail!)
                {
                    vm.Tick();
                    CheckLength(mapped.Count + 1);
                    mapped.Add(vm.Call(invoke, GenericContext.For(closure.Type), closure, [vm.Copy(node.Head)]));
                }
                var list = EmptyFSharpList(vm, targetType);
                for (int i = mapped.Count - 1; i >= 0; i--)
                {
                    list = new FSharpList(targetType, vm.Copy(mapped[i]), list);
                }

                result = list; return true;
            }
            return false;
        }
    }
}
