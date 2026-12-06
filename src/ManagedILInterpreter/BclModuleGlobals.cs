using System.Reflection;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private static bool IsModuleGlobalsApi(MethodReference site)
        {
            if (!site.HasThis || site.ExplicitThis || site.HasGenericParameters || site is MethodSpecification ||
                site.CallingConvention != MethodCallingConvention.Default || !ReflectionType(site.DeclaringType, "System.Reflection.Module"))
            {
                return false;
            }

            (string Result, string[] Parameters)? signature = (site.Name, site.Parameters.Count) switch
            {
                ("GetFields", 0) => ("System.Reflection.FieldInfo[]", []),
                ("GetFields", 1) => ("System.Reflection.FieldInfo[]", ["System.Reflection.BindingFlags"]),
                ("GetField", 1) => ("System.Reflection.FieldInfo", ["System.String"]),
                ("GetField", 2) => ("System.Reflection.FieldInfo", ["System.String", "System.Reflection.BindingFlags"]),
                ("GetMethods", 0) => ("System.Reflection.MethodInfo[]", []),
                ("GetMethods", 1) => ("System.Reflection.MethodInfo[]", ["System.Reflection.BindingFlags"]),
                ("GetMethod", 1) => ("System.Reflection.MethodInfo", ["System.String"]),
                ("GetMethod", 2) => ("System.Reflection.MethodInfo", ["System.String", "System.Type[]"]),
                ("GetMethod", 6) => ("System.Reflection.MethodInfo", ["System.String", "System.Reflection.BindingFlags",
                    "System.Reflection.Binder", "System.Reflection.CallingConventions", "System.Type[]", "System.Reflection.ParameterModifier[]"]),
                _ => null
            };
            return signature is { } api && ModuleSignatureType(site.ReturnType, api.Result) &&
                site.Parameters.Zip(api.Parameters).All(pair => ModuleSignatureType(pair.First.ParameterType, pair.Second));
        }

        private static bool ModuleSignatureType(TypeReference type, string name) => name.EndsWith("[]", StringComparison.Ordinal)
            ? type is ArrayType { IsVector: true } array && ReflectionType(array.ElementType, name[..^2]) : ReflectionType(type, name);

        internal static bool IsModuleGlobalType(TypeDefinition type) =>
            type.MetadataToken.RID == 1 && type.Name == "<Module>" && type.Namespace.Length == 0 && type.DeclaringType == null;

        private static BclType? ReflectedMemberOwner(ManagedVm vm, TypeDefinition definition, TypeReference owner) =>
            !vm.Profile.MonoCompatibility && IsModuleGlobalType(definition) ? null : new BclType(owner);

        private static bool TryModuleGlobals(ManagedVm vm, MethodReference site, ModuleDefinition module, object?[] args, out object? result)
        {
            result = null;
            bool many = site.Name is "GetFields" or "GetMethods";
            bool fields = site.Name is "GetField" or "GetFields";
            var query = new MemberLookup { Flags = BindingFlags.Static | BindingFlags.Public };
            if (!many)
            {
                query.Name = (string?)args[0] ?? throw new ArgumentNullException("name");
            }
            if (args.ElementAtOrDefault(many ? 0 : 1) is int flags)
            {
                query.Flags = (BindingFlags)flags;
            }

            if (!fields && !many && args.Length != 1)
            {
                if (MemberLookup.From(site, args) is not { } methodQuery)
                {
                    return false;
                }
                methodQuery.Flags = query.Flags;
                query = methodQuery;
            }

            var global = module.Types.Count != 0 && IsModuleGlobalType(module.Types[0]) ? module.Types[0] : null;
            var matches = new List<object>();
            if (global != null && fields)
            {
                List<object>? literals = null;
                foreach (var field in global.Fields)
                {
                    vm.Tick();
                    if (field.IsStatic && query.Accept(field.Name, field.IsPublic, field.IsPrivate, true, false))
                    {
                        var reflected = new BclField(field, global, global);
                        if (many && !vm.Profile.MonoCompatibility && field.IsLiteral) (literals ??= []).Add(reflected);
                        else matches.Add(reflected);
                    }
                }
                if (literals != null) matches.AddRange(literals);
            }
            else if (global != null)
            {
                foreach (var method in global.Methods)
                {
                    vm.Tick();
                    if (method.IsStatic && !method.IsConstructor && query.Accept(method.Name, method.IsPublic, method.IsPrivate, true, false) &&
                        query.AcceptParameters(vm, method, GenericContext.Empty))
                    {
                        matches.Add(new BclMethod(method, global, global));
                    }
                }
            }

            if (many)
            {
                var array = vm.NewArray(((ArrayType)site.ReturnType).ElementType, GenericContext.Empty, matches.Count);
                for (int i = 0; i < matches.Count; i++)
                {
                    array.SetValue(matches[i], i);
                }
                result = array;
            }
            else if (query.HasSignature)
            {
                result = SelectLookupMember(vm, site, query, matches);
            }
            else
            {
                result = SingleLookupMember(query, matches);
            }
            return true;
        }
    }
}
