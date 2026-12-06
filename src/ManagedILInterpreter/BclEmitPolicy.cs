using System.Security;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const string EmitNamespace = "System.Reflection.Emit";
        private const string DynamicMethodConstructor =
            "System.Void System.Reflection.Emit.DynamicMethod::.ctor(System.String,System.Type,System.Type[],System.Type,System.Boolean)";

        // Bind the public framework declaration before accepting any builder or operand.
        internal static bool IsEmitCall(ManagedVm vm, MethodReference site)
        {
            if (site.DeclaringType.Namespace != EmitNamespace || site is MethodSpecification || site.HasGenericParameters ||
                site.ExplicitThis || site.CallingConvention != MethodCallingConvention.Default)
            {
                return false;
            }

            string name = site.Name;
            bool emits = site.DeclaringType.Name switch
            {
                "AssemblyBuilder" => name is "DefineDynamicAssembly" or "DefineDynamicModule" or "GetDynamicModule" or "SetCustomAttribute",
                "ModuleBuilder" => name.StartsWith("Define", StringComparison.Ordinal) ||
                    name is "CreateGlobalFunctions" or "SetCustomAttribute",
                "TypeBuilder" or "EnumBuilder" => name == "IsCreated" || name.StartsWith("Define", StringComparison.Ordinal) ||
                    name is "AddInterfaceImplementation" or "CreateType" or "CreateTypeInfo" or "SetCustomAttribute" or "SetParent" ||
                    site.DeclaringType.Name == "TypeBuilder" && (site.HasThis ? name == "MakeGenericType" :
                        name is "GetMethod" or "GetConstructor" or "GetField"),
                "MethodBuilder" or "ConstructorBuilder" => name is "GetILGenerator" or "set_InitLocals" ||
                    name.StartsWith("Define", StringComparison.Ordinal) || name.StartsWith("Set", StringComparison.Ordinal),
                "FieldBuilder" or "PropertyBuilder" or "EventBuilder" or "ParameterBuilder" or "GenericTypeParameterBuilder" =>
                    name.StartsWith("Set", StringComparison.Ordinal) || name == "AddOtherMethod",
                "DynamicMethod" => name is ".ctor" or "GetILGenerator" or "GetDynamicILInfo" or "CreateDelegate" ||
                    name is "DefineParameter" or "set_InitLocals",
                "ILGenerator" => name.StartsWith("Emit", StringComparison.Ordinal) ||
                    name.StartsWith("Begin", StringComparison.Ordinal) || name.StartsWith("End", StringComparison.Ordinal) ||
                    name is "DeclareLocal" or "DefineLabel" or "MarkLabel" or "ThrowException" or "UsingNamespace" or "get_ILOffset",
                "DynamicILInfo" => name.StartsWith("Set", StringComparison.Ordinal) || name == "GetTokenFor",
                "OpCode" or "Label" or "LocalBuilder" => name.StartsWith("get_", StringComparison.Ordinal) ||
                    name is "Equals" or "GetHashCode" or "ToString" or "op_Equality" or "op_Inequality",
                _ => false
            };
            return emits && FrameworkTypeDefinition(site.DeclaringType) is { Module.Assembly.Name.Name: "System.Private.CoreLib" } type &&
                type.Methods.Any(method => method.IsPublic && method.Name == name &&
                    vm.MatchesSignature(site, GenericContext.Empty, method, GenericContext.Empty));
        }

        private static void RejectEmitCall(ManagedVm vm, MethodReference site, object?[] args, bool construct)
        {
            if (site.Name == "DefineDynamicAssembly" || construct && site.Name == ".ctor")
            {
                ArgumentNullException.ThrowIfNull(args[0], "name");
            }

            if (construct && site.FullName == DynamicMethodConstructor)
            {
                ArgumentNullException.ThrowIfNull(args[3], "owner");
                if (args[4] is true)
                {
                    if (args[3] is BclType { Metadata: var owner })
                    {
                        var definition = vm.FindGuestType(owner) ?? FrameworkTypeDefinition(owner);
                        if (owner is ArrayType or ByReferenceType or PointerType or FunctionPointerType or GenericParameter ||
                            owner.ContainsGenericParameter || definition?.IsInterface == true ||
                            owner is not GenericInstanceType && definition?.HasGenericParameters == true)
                        {
                            throw new ArgumentException("Invalid owner for a dynamic method.", "owner");
                        }
                    }

                    if (args[2] is Array parameters)
                    {
                        foreach (var parameter in parameters)
                        {
                            vm.Tick();
                            if (parameter is not BclType type || type.Metadata.MetadataType == MetadataType.Void)
                            {
                                throw new ArgumentException("Invalid type in the dynamic method signature.", "parameterTypes");
                            }
                        }
                    }

                    throw new SecurityException("The mod interpreter does not grant dynamic methods permission to skip visibility checks.");
                }
            }

            throw new PlatformNotSupportedException($"Unsupported Reflection.Emit operation in the mod interpreter: '{site.FullName}'.");
        }
    }
}
