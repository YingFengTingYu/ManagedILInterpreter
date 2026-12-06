using System.Runtime.CompilerServices;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        internal const string TypeFilterName = "System.Reflection.TypeFilter";
        private static readonly ConditionalWeakTable<ManagedVm, ModuleNameFilters> NameFilters = new();

        private static bool IsModuleFindTypes(MethodReference method) =>
            method.Name == "FindTypes" && method.HasThis && ValidScalarSignature(method) &&
            ReflectionType(method.DeclaringType, "System.Reflection.Module") && ModuleSignatureType(method.ReturnType, "System.Type[]") &&
            method.Parameters is [var filter, var criteria] && ReflectionType(filter.ParameterType, TypeFilterName) &&
            CapabilityType(criteria.ParameterType, "System.Object");

        private static Array FindModuleTypes(ManagedVm vm, MethodReference method, object module, BclDelegate? filter, object? criteria)
        {
            var getTypes = KeyMethod(method.DeclaringType, "GetTypes", method.ReturnType);
            var types = (Array?)vm.Call(getTypes, GenericContext.Empty, module, [], true) ?? throw new NullReferenceException();
            if (filter == null) return types;
            int count = types.Length;
            for (int i = 0; i < types.Length; i++)
            {
                if (InvokeDelegate(vm, filter, [types.GetValue(i), criteria]) is false)
                {
                    // An override can expose its own array and observe each rejected entry.
                    types.SetValue(null, i);
                    count--;
                }
            }
            // When every type matches the CLR retains the RuntimeType[] produced by GetTypes.
            if (count == types.Length) return types;
            var selected = vm.NewArray(((ArrayType)method.ReturnType).ElementType, GenericContext.Empty, count);
            int index = 0;
            vm.ChargeBlock(types.Length);
            foreach (var type in types)
            {
                if (type != null) selected.SetValue(type, index++);
            }
            return selected;
        }

        // Materialize the two readonly delegates with their original target and method identities.
        // The catalog records the ldftn operands so this does not depend on compiler-generated names.
        private sealed class ModuleNameFilters : IFrameworkValue
        {
            public TypeReference Type => Catalog.Value.ExactTypeFilter.DeclaringType;
            internal BclDelegate Exact { get; }
            internal BclDelegate IgnoreCase { get; }

            internal ModuleNameFilters(ManagedVm vm)
            {
                Exact = Bind(Catalog.Value.ExactTypeFilter);
                IgnoreCase = Bind(Catalog.Value.IgnoreCaseTypeFilter);

                BclDelegate Bind(MethodDefinition method)
                {
                    var type = method.Module.GetType(TypeFilterName);
                    var reflected = new BclMethod(method, method.DeclaringType, method.DeclaringType);
                    var pointer = vm.FunctionPointer(method, GenericContext.Empty, null, method);
                    return new BclDelegate(type, new Invocation(this, pointer, Definition: method, ReflectedMethod: reflected));
                }
            }

            internal bool TryInvoke(ManagedVm vm, MethodReference method, object?[] args, out object? result)
            {
                result = null;
                if (args.Length != 2 || !method.HasThis) return false;
                StringComparison comparison;
                if (method.FullName == Catalog.Value.ExactTypeFilter.FullName) comparison = StringComparison.Ordinal;
                else if (method.FullName == Catalog.Value.IgnoreCaseTypeFilter.FullName) comparison = StringComparison.OrdinalIgnoreCase;
                else return false;
                if (args[1] is not string pattern) throw new System.Reflection.InvalidFilterCriteriaException();
                var name = args[0] is BclType type ? ShapeName(type.Metadata) :
                    (string)vm.Call(KeyMethod(method.Parameters[0].ParameterType, "get_Name", method.Module.TypeSystem.String),
                        GenericContext.Empty, args[0], [], true)!;
                result = pattern.EndsWith('*') ? name.AsSpan().StartsWith(pattern.AsSpan(0, pattern.Length - 1), comparison) :
                    name.Equals(pattern, comparison);
                return true;
            }
        }
    }
}
