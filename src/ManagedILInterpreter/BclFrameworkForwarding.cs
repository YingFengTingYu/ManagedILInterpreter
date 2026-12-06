using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        internal static (MethodReference Site, TypeReference Constraint)? FrameworkForwardedCall(MethodDefinition method,
            GenericContext context) => Catalog.IsValueCreated ? Catalog.Value.ForwardedCall(method, context) : null;

        private sealed partial class FrameworkCatalog
        {
            private readonly Dictionary<(ModuleDefinition Module, int Token), Forwarding> forwarding = [];

            private readonly record struct Argument(byte Kind, int Index, string? Assembly = null, string? Name = null)
            {
                internal TypeReference Bind(FrameworkCatalog catalog, GenericContext context) => Kind switch
                {
                    0 => context.Types[Index],
                    1 => context.Methods[Index],
                    _ => catalog.Find(Assembly!, Name!) ?? throw new InvalidOperationException($"Missing framework forwarding type '{Name}'.")
                };
            }

            private sealed record Forwarding(Argument Constraint, string Assembly, string Type, int Token,
                Argument[] TypeArguments, Argument[] MethodArguments);

            private void ReadForwarding(BinaryReader reader, ModuleDefinition module)
            {
                int count = reader.ReadInt32();
                for (int i = 0; i < count; i++)
                {
                    var key = (module, reader.ReadInt32());
                    var constraint = ReadArgument(reader);
                    string assembly = reader.ReadString();
                    string type = reader.ReadString();
                    int token = reader.ReadInt32();
                    forwarding.Add(key, new Forwarding(constraint, assembly, type, token, ReadArguments(reader), ReadArguments(reader)));
                }
            }

            private static Argument[] ReadArguments(BinaryReader reader)
            {
                var arguments = new Argument[reader.ReadInt32()];
                for (int i = 0; i < arguments.Length; i++)
                {
                    arguments[i] = ReadArgument(reader);
                }
                return arguments;
            }

            private static Argument ReadArgument(BinaryReader reader) => reader.ReadByte() switch
            {
                0 => new(0, reader.ReadInt32()),
                1 => new(1, reader.ReadInt32()),
                2 => new(2, 0, reader.ReadString(), reader.ReadString()),
                _ => throw new InvalidOperationException("Invalid framework forwarding argument.")
            };

            internal (MethodReference Site, TypeReference Constraint)? ForwardedCall(MethodDefinition source, GenericContext context)
            {
                if (!forwarding.TryGetValue((source.Module, source.MetadataToken.ToInt32()), out var call))
                {
                    return null;
                }

                var definition = Find(call.Assembly, call.Type);
                var target = definition?.Methods.FirstOrDefault(method =>
                    OriginalToken(method.Module, method.MetadataToken.ToInt32()) == call.Token)
                    ?? throw new InvalidOperationException($"Missing framework forwarding method in '{call.Type}'.");
                TypeReference owner = target.DeclaringType;
                if (call.TypeArguments.Length != 0)
                {
                    var instance = new GenericInstanceType(owner);
                    foreach (var argument in call.TypeArguments)
                    {
                        instance.GenericArguments.Add(argument.Bind(this, context));
                    }
                    owner = instance;
                }

                var site = new MethodReference(target.Name, target.ReturnType, owner) { CallingConvention = target.CallingConvention };
                foreach (var parameter in target.Parameters)
                {
                    site.Parameters.Add(new ParameterDefinition(parameter.ParameterType));
                }
                foreach (var parameter in target.GenericParameters)
                {
                    site.GenericParameters.Add(new GenericParameter(parameter.Name, site));
                }

                var constrained = call.Constraint.Bind(this, context);
                if (call.MethodArguments.Length == 0)
                {
                    return (site, constrained);
                }

                var methodInstance = new GenericInstanceMethod(site);
                foreach (var argument in call.MethodArguments)
                {
                    methodInstance.GenericArguments.Add(argument.Bind(this, context));
                }
                return (methodInstance, constrained);
            }
        }
    }
}
