using Mono.Cecil;
using Mono.Cecil.Cil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private static TypeReference ReflectionRuntimeType(ModuleDefinition module, string name) =>
            Catalog.Value.FindExported("System.Private.CoreLib", "System.Reflection." + name) ??
            new TypeReference("System.Reflection", name, module, module.TypeSystem.CoreLibrary);

        private sealed class GuestBody(BclMethod method) : IFrameworkValue
        {
            public TypeReference Type { get; } = ReflectionRuntimeType(method.Metadata.Module, "RuntimeMethodBody");
            internal BclMethod Method => method;
            // Each GetMethodBody call owns its IL snapshot and the arrays behind its read-only views.
            internal Array? Il;
            internal Array? Locals;
            internal Array? Clauses;
        }

        private sealed class GuestLocal(BclMethod method, VariableDefinition variable, TypeReference type) : IFrameworkValue
        {
            public TypeReference Type => type;
            internal BclMethod Method => method;
            internal VariableDefinition Variable => variable;
        }

        private sealed class GuestClause(BclMethod method, ExceptionHandler handler, TypeReference type) : IFrameworkValue
        {
            public TypeReference Type => type;
            internal BclMethod Method => method;
            internal ExceptionHandler Handler => handler;
        }

        private static object BodyCollection(ManagedVm vm, TypeReference contract, ref Array? backing, int count,
            string runtimeElementName, Func<int, TypeReference, object> descriptor)
        {
            var element = ((GenericInstanceType)contract).GenericArguments[0];
            var viewType = MakeContract(element, "System.Collections.ObjectModel", "ReadOnlyCollection`1");
            if (count == 0)
            {
                return EmptyReadOnlyView(vm, viewType);
            }

            if (backing == null)
            {
                var runtimeElement = ReflectionRuntimeType(element.Module, runtimeElementName);
                var values = vm.NewArray(runtimeElement, GenericContext.Empty, count);
                for (int i = 0; i < count; i++)
                {
                    vm.Tick();
                    values.SetValue(descriptor(i, runtimeElement), i);
                }
                backing = values;
            }
            return new ReadOnlyView(viewType, backing);
        }

        private static bool TryBody(ManagedVm vm, MethodReference site, object? target, out object? result)
        {
            result = null;
            if (target is GuestBody descriptor && site.DeclaringType.FullName == "System.Reflection.MethodBody")
            {
                var definition = descriptor.Method.Metadata;
                var body = definition.Body;
                switch (site.Name)
                {
                    case "get_InitLocals": result = body.InitLocals; return true;
                    case "get_MaxStackSize": result = body.MaxStackSize; return true;
                    case "get_LocalSignatureMetadataToken": result = body.LocalVarToken.ToInt32(); return true;
                    case "GetILAsByteArray":
                        if (PackageAssemblies.IsEmitModule(definition.Module))
                            throw new NotSupportedException("IL bytes are unavailable for emitted methods.");
                        result = descriptor.Il ??= vm.TrackScalarArray((ArrayType)site.ReturnType, vm.Assemblies.MethodBytes(definition));
                        return true;
                    case "get_LocalVariables":
                        result = BodyCollection(vm, site.ReturnType, ref descriptor.Locals, body.Variables.Count, "RuntimeLocalVariableInfo",
                            (i, type) => new GuestLocal(descriptor.Method, body.Variables[i], type));
                        return true;
                    case "get_ExceptionHandlingClauses":
                        result = BodyCollection(vm, site.ReturnType, ref descriptor.Clauses, body.ExceptionHandlers.Count, "RuntimeExceptionHandlingClause",
                            (i, type) => new GuestClause(descriptor.Method, body.ExceptionHandlers[i], type));
                        return true;
                }
            }
            if (target is GuestLocal local && site.DeclaringType.FullName == "System.Reflection.LocalVariableInfo")
            {
                switch (site.Name)
                {
                    case "get_LocalIndex": result = local.Variable.Index; return true;
                    case "get_IsPinned": result = local.Variable.IsPinned; return true;
                    case "get_LocalType":
                        var signature = local.Variable.VariableType;
                        var scope = GenericContext.For(local.Method.DeclaringType) with { Methods = local.Method.MethodArguments ?? [] };
                        result = new BclType(vm.ResolveType(signature is PinnedType pinned ? pinned.ElementType : signature, scope));
                        return true;
                }
            }
            if (target is GuestClause clause && site.DeclaringType.FullName == "System.Reflection.ExceptionHandlingClause")
            {
                var h = clause.Handler;
                var method = clause.Method.Metadata;
                var body = method.Body;
                int size = body.CodeSize;
                if (PackageAssemblies.IsEmitModule(method.Module) && body.Instructions.Count != 0)
                {
                    var last = body.Instructions[^1];
                    size = last.Offset + last.GetSize();
                }
                switch (site.Name)
                {
                    case "get_Flags": result = (int)h.HandlerType; return true;
                    case "get_TryOffset": result = h.TryStart.Offset; return true;
                    case "get_TryLength": result = (h.TryEnd?.Offset ?? size) - h.TryStart.Offset; return true;
                    case "get_HandlerOffset": result = h.HandlerStart.Offset; return true;
                    case "get_HandlerLength": result = (h.HandlerEnd?.Offset ?? size) - h.HandlerStart.Offset; return true;
                    case "get_FilterOffset": result = h.FilterStart?.Offset ?? throw new InvalidOperationException(); return true;
                    case "get_CatchType":
                        if (h.HandlerType != ExceptionHandlerType.Catch)
                        {
                            throw new InvalidOperationException();
                        }

                        var scope = GenericContext.For(clause.Method.DeclaringType) with { Methods = clause.Method.MethodArguments ?? [] };
                        result = h.CatchType == null ? null : new BclType(vm.ResolveType(h.CatchType, scope)); return true;
                }
            }
            return false;
        }
    }
}
