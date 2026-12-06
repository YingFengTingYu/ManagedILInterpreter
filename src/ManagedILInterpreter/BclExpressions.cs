using System.Linq.Expressions;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const string ExpressionNs = "System.Linq.Expressions.";
        private abstract class Expr(TypeReference type, TypeReference result, ExpressionType kind) : IFrameworkValue
        {
            public TypeReference Type { get; } = type;
            public TypeReference Result { get; } = result;
            public ExpressionType Kind { get; } = kind;
        }
        private sealed class ExprParameter(TypeReference type, TypeReference result, string? name) :
            Expr(type, result is ByReferenceType reference ? reference.ElementType : result, ExpressionType.Parameter)
        {
            public string? Name { get; } = name;
            public bool ByRef { get; } = result is ByReferenceType;
        }
        private sealed class ExprConstant(TypeReference type, TypeReference result, object? value) : Expr(type, result, ExpressionType.Constant)
        { public object? Value { get; } = value; }
        private sealed class ExprField(TypeReference type, TypeReference result, BclField member, Expr? receiver) : Expr(type, result, ExpressionType.MemberAccess)
        { public BclField Member { get; } = member; public Expr? Receiver { get; } = receiver; }
        private sealed class ExprCall(TypeReference type, TypeReference result, BclMethod method, Expr? receiver, Expr[] args) :
            Expr(type, result, ExpressionType.Call)
        { public BclMethod Method { get; } = method; public Expr? Receiver { get; } = receiver; public Expr[] Args { get; } = args; }
        private sealed class ExprBinary(TypeReference type, ExpressionType kind, Expr left, Expr right, object? method) :
            Expr(type, type.Module.TypeSystem.Boolean, kind)
        { public Expr Left { get; } = left; public Expr Right { get; } = right; public object? Method { get; } = method; }
        private sealed class ExprLambda(TypeReference type, TypeReference shape, Expr body, ExprParameter[] parameters) :
            Expr(type, shape, ExpressionType.Lambda)
        { public Expr Body { get; } = body; public ExprParameter[] Parameters { get; } = parameters; }
        private sealed record StringOperator(TypeReference Type, bool Inequality) : IFrameworkValue;

        // The caller's generic environment is available at ldtoken, before the handle
        // crosses a method boundary. RVA fields retain their Cecil token for InitializeArray.
        internal static object MetadataToken(ManagedVm vm, object operand, GenericContext g) => operand switch
        {
            TypeReference t => new VmTypeHandle(vm.ResolveType(t, g)),
            FieldReference f when f.DeclaringType.ContainsGenericParameter =>
                new FieldReference(f.Name, f.FieldType, vm.ResolveType(f.DeclaringType, g)),
            MethodReference m when vm.MetadataMethod(m, g) is { } match => new GuestMethodHandle(new BclMethod(
                match.Method, match.Type, match.Type, m is GenericInstanceMethod closed ?
                    closed.GenericArguments.Select(t => vm.ResolveType(t, g)).ToArray() : null)),
            _ => operand
        };

        private static bool TryExpression(ManagedVm vm, MethodReference site, object? target, object?[] args, out object? result)
        {
            result = null;
            var owner = OpenName(site.DeclaringType);
            if (site.Name == "GetMethodFromHandle" && owner == "System.Reflection.MethodBase" && args is [MethodReference m] &&
                m.DeclaringType.MetadataType == MetadataType.String && m.Name is "op_Equality" or "op_Inequality" &&
                !m.HasThis && m.Parameters.Count == 2 && m.Parameters.All(p => p.ParameterType.MetadataType == MetadataType.String) &&
                m.ReturnType.MetadataType == MetadataType.Boolean)
            {
                result = StringEquality(site, m.Name == "op_Inequality"); return true;
            }
            if (target is StringOperator intrinsic && owner is "System.Reflection.MemberInfo" or "System.Reflection.MethodInfo" or "System.Reflection.MethodBase")
            {
                switch (site.Name)
                {
                    case "get_Name": result = intrinsic.Inequality ? "op_Inequality" : "op_Equality"; return true;
                    case "get_DeclaringType" or "get_ReflectedType": result = new BclType(site.Module.TypeSystem.String); return true;
                    case "get_ReturnType": result = new BclType(site.Module.TypeSystem.Boolean); return true;
                    case "get_IsStatic" or "get_IsPublic": result = true; return true;
                }
            }
            if (!owner.StartsWith(ExpressionNs, StringComparison.Ordinal))
            {
                return false;
            }

            if (target is Expr expression)
            {
                return ExpressionMember(vm, site, expression, args, out result);
            }

            if (owner != ExpressionNs + "Expression" || site.HasThis)
            {
                return false;
            }

            var type = site.ReturnType;
            var system = site.Module.TypeSystem;
            switch (site.Name, args.Length)
            {
                case ("Parameter", 1 or 2):
                    var parameter = (args[0] as BclType)?.Metadata ?? throw new ArgumentNullException("type");
                    if (parameter.MetadataType == MetadataType.Void)
                    {
                        throw new ArgumentException("A parameter cannot have type void.");
                    }

                    result = new ExprParameter(type, parameter, args.Length == 2 ? (string?)args[1] : null);
                    return true;
                case ("Constant", 1 or 2):
                    var value = args[0];
                    var declared = args.Length == 2 ? (args[1] as BclType)?.Metadata ?? throw new ArgumentNullException("type") :
                        value is null ? system.Object : RuntimeTypeOf(vm, site.Module, value) ?? throw new ArgumentException("Unknown constant type.");
                    if (value == null ? declared.IsValueType && ManagedVm.NullableElement(declared) == null :
                        !vm.IsInstance(value, declared, GenericContext.Empty))
                    {
                        throw new ArgumentException("Constant does not match its type.");
                    }

                    result = new ExprConstant(type, declared, value); return true;
                case ("Field", 2) when args[1] is BclField field:
                    var receiver = (Expr?)args[0];
                    CheckExpressionReceiver(vm, field.Metadata.IsStatic, field.DeclaringType, receiver);
                    result = new ExprField(type, vm.ResolveType(field.Metadata.FieldType, GenericContext.For(field.DeclaringType)), field, receiver);
                    return true;
                case ("Equal" or "NotEqual" or "ReferenceEqual" or "ReferenceNotEqual", 2 or 4):
                    var left = (Expr?)args[0] ?? throw new ArgumentNullException("left");
                    var right = (Expr?)args[1] ?? throw new ArgumentNullException("right");
                    result = ExpressionEquality(vm, site, left, right, args.Length == 4 ? args[3] : null);
                    return true;
                case ("Call", >= 1):
                    bool instance = site.Parameters[0].ParameterType.FullName == ExpressionNs + "Expression";
                    int offset = instance ? 2 : 1;
                    if (args.Length < offset || args[offset - 1] is not BclMethod called)
                    {
                        return false;
                    }

                    var targetNode = instance ? (Expr?)args[0] : null;
                    CheckExpressionReceiver(vm, called.Metadata.IsStatic, called.DeclaringType, targetNode);
                    var arguments = args.Length == offset + 1 && args[^1] is Array data ? data.Cast<Expr>().ToArray() :
                        args.Skip(offset).Cast<Expr>().ToArray();
                    var scope = GenericContext.For(called.DeclaringType) with { Methods = called.MethodArguments ?? [] };
                    if (called.Metadata.Parameters.Count != arguments.Length)
                    {
                        throw new ArgumentException("Method argument count differs.");
                    }

                    for (int i = 0; i < arguments.Length; i++)
                    {
                        var required = vm.ResolveType(called.Metadata.Parameters[i].ParameterType, scope);
                        if (!ExpressionCompatible(vm, arguments[i].Result, required is ByReferenceType address ? address.ElementType : required))
                        {
                            throw new ArgumentException("Expression argument does not match the method.");
                        }
                    }
                    result = new ExprCall(type, vm.ResolveType(called.Metadata.ReturnType, scope), called, targetNode, arguments);
                    return true;
                case ("Lambda", 2 or 3):
                    var shape = site is GenericInstanceMethod gen ? gen.GenericArguments[0] : (args[0] as BclType)?.Metadata;
                    if (shape == null || args[^2] is not Expr body || args[^1] is not Array list)
                    {
                        return false;
                    }

                    var signature = DelegateShape(vm, shape) ?? throw new ArgumentException("Expected a delegate type.");
                    var inputs = list.Cast<ExprParameter>().ToArray();
                    if (inputs.Length != signature.Parameters.Length || inputs.Distinct().Count() != inputs.Length ||
                        !ExpressionCompatible(vm, body.Result, signature.Return) && signature.Return.MetadataType != MetadataType.Void)
                    {
                        throw new ArgumentException("Lambda signature does not match its delegate.");
                    }

                    for (int i = 0; i < inputs.Length; i++)
                    {
                        if (!ExpressionCompatible(vm, signature.Parameters[i], inputs[i].ByRef ? new ByReferenceType(inputs[i].Result) : inputs[i].Result))
                        {
                            throw new ArgumentException("Lambda parameter does not match its delegate.");
                        }
                    }

                    result = new ExprLambda(MakeContract(shape, "System.Linq.Expressions", "Expression`1"), shape, body, inputs);
                    return true;
                default: return false;
            }
        }

        private static bool ExpressionCompatible(ManagedVm vm, TypeReference from, TypeReference to) =>
            Matches(from, to) || !from.IsValueType && !to.IsValueType && vm.IsGuestAssignable(from, to);

        private static void CheckExpressionReceiver(ManagedVm vm, bool isStatic, TypeReference expected, Expr? receiver)
        {
            if (isStatic ? receiver != null : receiver == null || !vm.IsGuestAssignable(receiver.Result, expected))
            {
                throw new ArgumentException("Invalid expression receiver for the specified member.");
            }
        }

        private static StringOperator StringEquality(MethodReference site, bool not) => new(
            new TypeReference("System.Reflection", "MethodInfo", site.Module, site.Module.TypeSystem.CoreLibrary), not);

        private static Expr ExpressionEquality(ManagedVm vm, MethodReference site, Expr left, Expr right, object? method)
        {
            bool reference = site.Name.StartsWith("Reference", StringComparison.Ordinal);
            bool negative = site.Name.EndsWith("NotEqual", StringComparison.Ordinal);
            if (!reference && method == null)
            {
                var name = negative ? "op_Inequality" : "op_Equality";
                foreach (var owner in new[] { left.Result, right.Result })
                {
                    var g = GenericContext.For(owner);
                    var op = vm.FindGuestType(owner)?.Methods.FirstOrDefault(m => m.IsStatic && m.Name == name && m.Parameters.Count == 2 &&
                        Matches(vm.ResolveType(m.Parameters[0].ParameterType, g), left.Result) && Matches(vm.ResolveType(m.Parameters[1].ParameterType, g), right.Result));
                    if (op != null) { method = new BclMethod(op, owner, owner); break; }
                }
                if (left.Result.MetadataType == MetadataType.String && right.Result.MetadataType == MetadataType.String)
                {
                    method = StringEquality(site, negative);
                }
            }
            if (method is BclMethod opMethod)
            {
                var m = opMethod.Metadata;
                var g = GenericContext.For(opMethod.DeclaringType) with { Methods = opMethod.MethodArguments ?? [] };
                if (!m.IsStatic || m.Parameters.Count != 2 || m.ReturnType.MetadataType != MetadataType.Boolean ||
                    !ExpressionCompatible(vm, left.Result, vm.ResolveType(m.Parameters[0].ParameterType, g)) ||
                    !ExpressionCompatible(vm, right.Result, vm.ResolveType(m.Parameters[1].ParameterType, g)))
                {
                    throw new ArgumentException("Invalid equality operator.");
                }
            }
            else if (method is not null and not StringOperator)
            {
                throw new ArgumentException("Unsupported equality operator.");
            }
            else if (method == null && (reference && (left.Result.IsValueType || right.Result.IsValueType) ||
                            !ExpressionCompatible(vm, left.Result, right.Result) && !ExpressionCompatible(vm, right.Result, left.Result) ||
                            left.Result.IsValueType && !left.Result.IsPrimitive && vm.FindGuestType(left.Result)?.IsEnum != true))
            {
                throw new InvalidOperationException("Equality is undefined for these expression types.");
            }

            return new ExprBinary(site.ReturnType, negative ? ExpressionType.NotEqual : ExpressionType.Equal, left, right, method);
        }
    }
}
