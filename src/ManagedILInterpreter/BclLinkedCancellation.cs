using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private static bool SupportsLinkedCancellationSource(MethodReference method)
        {
            if (method.Name != "CreateLinkedTokenSource" || method.HasThis || !CancellationSignature(method) ||
                !IsCancellationSource(method.DeclaringType) || !IsCancellationSource(method.ReturnType))
            {
                return false;
            }

            return method.Parameters switch
            {
                [{ ParameterType: ArrayType { IsVector: true } array }] => IsCancellationToken(array.ElementType),
                [{ ParameterType: GenericInstanceType { GenericArguments.Count: 1 } span }] =>
                    OpenName(span) == ReadOnlySpanName && ScalarPlatformType(span) && IsCancellationToken(span.GenericArguments[0]),
                [{ ParameterType: var token }] => IsCancellationToken(token),
                [{ ParameterType: var first }, { ParameterType: var second }] => IsCancellationToken(first) && IsCancellationToken(second),
                _ => false
            };
        }

        private static bool TryCreateLinkedCancellationSource(ManagedVm vm, MethodReference method, object?[] args, out object? result)
        {
            result = null;
            if (!SupportsLinkedCancellationSource(method))
            {
                return false;
            }

            var child = new GuestCancellationSource(method.ReturnType);
            try
            {
                switch (method.Parameters[0].ParameterType)
                {
                    case ArrayType:
                        var array = (Array?)args[0] ?? throw new ArgumentNullException("tokens");
                        CheckCount(array.Length);
                        foreach (var token in array)
                        {
                            Link(token);
                        }
                        break;
                    case GenericInstanceType:
                        var span = (BclSpan)args[0]!;
                        CheckCount(span.Length);
                        for (int i = 0; i < span.Length; i++)
                        {
                            Link(span.Address(vm, i).Value);
                        }
                        break;
                    default:
                        foreach (var token in args)
                        {
                            Link(token);
                        }
                        break;
                }
            }
            catch
            {
                child.Dispose();
                throw;
            }
            result = child;
            return true;

            static void CheckCount(int count)
            {
                if (count == 0)
                {
                    throw new ArgumentException("No tokens were supplied.");
                }
                CheckLength(count);
            }

            void Link(object? value)
            {
                vm.Tick();
                if (value == null)
                {
                    throw new InvalidCastException("Expected a cancellation token.");
                }
                if (CancellationCanBeCanceled(value))
                {
                    child.AddLink(RegisterLinkedCancellation(vm, value, child));
                }
            }
        }
    }
}
