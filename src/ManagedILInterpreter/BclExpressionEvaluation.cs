using System.Linq.Expressions;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private static bool ExpressionMember(ManagedVm vm, MethodReference site, Expr node, object?[] args, out object? result)
        {
            result = null;
            switch (node, site.Name)
            {
                case (_, "get_NodeType"): result = (int)node.Kind; return true;
                case (_, "get_Type"): result = new BclType(node.Result); return true;
                case (ExprParameter p, "get_Name"): result = p.Name; return true;
                case (ExprParameter p, "get_IsByRef"): result = p.ByRef; return true;
                case (ExprConstant c, "get_Value"): result = c.Value; return true;
                case (ExprField f, "get_Member"): result = f.Member; return true;
                case (ExprField f, "get_Expression"): result = f.Receiver; return true;
                case (ExprCall c, "get_Method"): result = c.Method; return true;
                case (ExprCall c, "get_Object"): result = c.Receiver; return true;
                case (ExprCall c, "get_Arguments"): result = new MetadataList(site.ReturnType, c.Args); return true;
                case (ExprBinary b, "get_Left"): result = b.Left; return true;
                case (ExprBinary b, "get_Right"): result = b.Right; return true;
                case (ExprBinary b, "get_Method"): result = b.Method; return true;
                case (ExprLambda l, "get_Body"): result = l.Body; return true;
                case (ExprLambda l, "get_Parameters"): result = new MetadataList(site.ReturnType, l.Parameters); return true;
                case (ExprLambda l, "get_ReturnType"): result = new BclType(DelegateShape(vm, l.Result)!.Value.Return); return true;
                case (ExprLambda l, "Compile") when args.Length == 0 || args is [bool]:
                    ValidateExpression(vm, l);
                    result = new BclDelegate(l.Result, new Invocation(null, null, Lambda: l));
                    return true;
                default: return false;
            }
        }

        private static void ValidateExpression(ManagedVm vm, ExprLambda lambda)
        {
            var parameters = lambda.Parameters.ToHashSet();
            void Visit(Expr node, int depth)
            {
                vm.Tick();
                if (depth > 96)
                {
                    throw new VmLimitException("Mod expression tree is nested too deeply.");
                }

                switch (node)
                {
                    case ExprParameter p when !parameters.Contains(p): throw new InvalidOperationException("Unbound expression parameter.");
                    case ExprField { Receiver: { } receiver }: Visit(receiver, depth + 1); break;
                    case ExprBinary b: Visit(b.Left, depth + 1); Visit(b.Right, depth + 1); break;
                    case ExprCall call:
                        if (call.Receiver != null)
                        {
                            Visit(call.Receiver, depth + 1);
                        }

                        foreach (var child in call.Args)
                        {
                            Visit(child, depth + 1);
                        }

                        break;
                }
            }
            Visit(lambda.Body, 0);
        }

        private static object? EvaluateLambda(ManagedVm vm, ExprLambda lambda, object?[] args)
        {
            if (args.Length != lambda.Parameters.Length)
            {
                throw new ArgumentException("Wrong expression argument count.");
            }

            var bindings = new Dictionary<ExprParameter, VmReference>();
            for (int i = 0; i < args.Length; i++)
            {
                var parameter = lambda.Parameters[i];
                object? local = CopyElement(vm, parameter.Result, args[i]);
                bindings.Add(parameter, parameter.ByRef ? (VmReference)args[i]! : new VmReference(() => local, v => local = v, parameter.Result));
            }
            object? Evaluate(Expr node, bool address = false)
            {
                vm.Tick();
                switch (node)
                {
                    case ExprParameter parameter:
                        var variable = bindings[parameter];
                        return address ? variable : CopyElement(vm, parameter.Result, variable.Value);
                    case ExprConstant constant when !address: return CopyElement(vm, constant.Result, constant.Value);
                    case ExprField field:
                        var target = field.Receiver == null ? null : Evaluate(field.Receiver, field.Receiver.Result.IsValueType);
                        var member = field.Member;
                        var site = new FieldReference(member.Metadata.Name, member.Metadata.FieldType, member.DeclaringType);
                        var context = GenericContext.For(member.DeclaringType);
                        return address ? new VmReference(() => vm.ReadField(site, context, target),
                            v => vm.WriteField(site, context, target, v), field.Result) : CopyElement(vm, field.Result, vm.ReadField(site, context, target));
                    case ExprCall call when !address:
                        var receiver = call.Receiver == null ? null : Evaluate(call.Receiver, call.Receiver.Result.IsValueType);
                        var inputs = new object?[call.Args.Length];
                        for (int i = 0; i < inputs.Length; i++)
                        {
                            inputs[i] = Evaluate(call.Args[i], call.Method.Metadata.Parameters[i].ParameterType is ByReferenceType);
                        }

                        return Call(call.Method, receiver, inputs);
                    case ExprBinary binary when !address:
                        var left = Evaluate(binary.Left);
                        var right = Evaluate(binary.Right);
                        if (binary.Method is BclMethod op)
                        {
                            return Call(op, null, [left, right]);
                        }

                        if (binary.Method is StringOperator text)
                        {
                            return text.Inequality != string.Equals((string?)left, (string?)right, StringComparison.Ordinal);
                        }

                        bool equal = !binary.Left.Result.IsValueType ? ReferenceEquals(left, right) : (left, right) switch
                        {
                            (double x, double y) => x == y,
                            (float x, float y) => x == y,
                            (GuestEnum a, GuestEnum b) => Equals(a.Value, b.Value),
                            _ => Equals(left, right)
                        };
                        return (binary.Kind == ExpressionType.NotEqual) != equal;
                    default: throw new VmFaultException("Unsupported expression value or address.");
                }
            }
            object? Call(BclMethod method, object? target, object?[] values) => vm.Call(
                ReflectedSite(method.Metadata, method.DeclaringType, method.MethodArguments), GenericContext.Empty,
                target, values, method.Metadata.IsVirtual, reflectedDefinition: method.Metadata);
            return Evaluate(lambda.Body);
        }
    }
}
