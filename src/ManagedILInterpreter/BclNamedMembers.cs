using System.Reflection;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private static readonly (MemberTypes Kind, string Query, string Element)[] MemberGroups =
        [
            (MemberTypes.Method, "GetMethods", "MethodInfo"),
            (MemberTypes.Constructor, "GetConstructors", "ConstructorInfo"),
            (MemberTypes.Property, "GetProperties", "PropertyInfo"),
            (MemberTypes.Event, "GetEvents", "EventInfo"),
            (MemberTypes.Field, "GetFields", "FieldInfo"),
            (MemberTypes.NestedType | MemberTypes.TypeInfo, "GetNestedTypes", "Type")
        ];

        private static bool TryNamedMembers(ManagedVm vm, MethodReference site, TypeReference type,
            TypeDefinition? definition, object?[] args, out object? result)
        {
            result = null;
            if (site.Name is not ("GetDefaultMembers" or "GetMember") || !site.HasThis || !ValidScalarSignature(site) ||
                !CapabilityType(site.DeclaringType, "System.Type") || site.ReturnType is not ArrayType { IsVector: true } returns ||
                !CapabilityType(returns.ElementType, "System.Reflection.MemberInfo")) return false;

            var flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static;
            var kinds = MemberTypes.All;
            string? name;
            var array = type as ArrayType;
            var lookupType = array == null ? type : new TypeReference("System", "Array", site.Module, site.Module.TypeSystem.CoreLibrary);
            if (type is GenericParameter && DefinitionLookupParent(vm, type, null) is { } constraint)
            {
                lookupType = constraint;
                definition = TypeDeclaration(vm, lookupType);
            }
            definition ??= FrameworkTypeDefinition(lookupType);
            if (site.Name == "GetDefaultMembers" && site.Parameters.Count == 0)
            {
                name = DefaultMemberName(vm, lookupType, definition);
                if (name == null)
                {
                    result = vm.EmptyArray(returns.ElementType, GenericContext.Empty);
                    return true;
                }
            }
            else if (site.Name == "GetMember" && site.Parameters.Count > 0 && CapabilityType(site.Parameters[0].ParameterType, "System.String"))
            {
                switch (site.Parameters.Count)
                {
                    case 1: break;
                    case 2 when CapabilityType(site.Parameters[1].ParameterType, "System.Reflection.BindingFlags"):
                        flags = (BindingFlags)(int)args[1]!; break;
                    case 3 when CapabilityType(site.Parameters[1].ParameterType, "System.Reflection.MemberTypes") &&
                        CapabilityType(site.Parameters[2].ParameterType, "System.Reflection.BindingFlags"):
                        kinds = (MemberTypes)(int)args[1]!;
                        flags = (BindingFlags)(int)args[2]!; break;
                    default: return false;
                }
                name = (string?)args[0] ?? throw new ArgumentNullException("name");
            }
            else return false;

            bool prefix = name.EndsWith('*');
            var query = new MemberLookup { Name = prefix ? name[..^1] : name, Flags = flags, Prefix = prefix };
            var found = new List<object?>();
            TypeReference resultElement = returns.ElementType;
            foreach (var (kind, operation, elementName) in MemberGroups)
            {
                if ((kind & kinds) == 0) continue;
                bool nested = operation == "GetNestedTypes";
                var element = new TypeReference(nested ? "System" : "System.Reflection", elementName, site.Module, site.Module.TypeSystem.CoreLibrary);
                if (nested ? kinds is MemberTypes.NestedType or MemberTypes.TypeInfo : kinds == kind) resultElement = element;
                if (definition == null) continue;
                if (nested)
                {
                    if (array != null) continue;
                    int dot = query.Name.LastIndexOf('.');
                    var enclosing = definition;
                    while (enclosing.DeclaringType != null) enclosing = enclosing.DeclaringType;
                    if (dot >= 0 && !string.Equals(enclosing.Namespace, query.Name[..dot], StringComparison.Ordinal)) continue;
                    var simpleName = query.Name[(dot + 1)..];
                    foreach (var child in definition.NestedTypes)
                    {
                        vm.Tick();
                        if (flags.HasFlag(child.IsNestedPublic ? BindingFlags.Public : BindingFlags.NonPublic) && query.MatchesName(child.Name, simpleName))
                            found.Add(InternType(vm, new BclType(child)));
                    }
                    continue;
                }

                var group = new MethodReference(operation, new ArrayType(element), site.DeclaringType) { HasThis = true };
                object? entries;
                bool handled;
                if (kind == MemberTypes.Constructor && type is GenericParameter) continue;
                if (kind == MemberTypes.Constructor && array != null)
                {
                    if (!query.MatchesName(".ctor")) continue;
                    group.Parameters.Add(new ParameterDefinition(new TypeReference("System.Reflection", "BindingFlags", site.Module,
                        site.Module.TypeSystem.CoreLibrary, true)));
                    handled = TryMappedMember(vm, group, new BclType(type), [(int)flags], out entries);
                }
                else if (kind == MemberTypes.Method && array != null)
                    handled = FindArrayMethods(vm, group, array, [], out entries, query);
                else
                    handled = FindMember(vm, group, lookupType, definition, [], out entries, type, query);
                if (!handled || entries is not Array members) return false;
                foreach (var member in members)
                {
                    vm.Tick();
                    found.Add(member);
                }
            }

            var output = vm.NewArray(resultElement, GenericContext.Empty, found.Count);
            for (int i = 0; i < found.Count; i++) output.SetValue(found[i], i);
            result = output;
            return true;
        }

        private static string? DefaultMemberName(ManagedVm vm, TypeReference type, TypeDefinition? definition)
        {
            for (int depth = 0; definition != null; depth++)
            {
                if (depth == 256) throw new VmFaultException("Invalid default member inheritance chain.");
                vm.Tick();
                var attribute = definition.CustomAttributes.FirstOrDefault(a =>
                    CapabilityType(a.AttributeType, "System.Reflection.DefaultMemberAttribute") && a.Constructor.Parameters.Count == 1 &&
                    CapabilityType(a.Constructor.Parameters[0].ParameterType, "System.String"));
                if (attribute != null) return attribute.ConstructorArguments[0].Value as string;
                if (definition.BaseType == null) break;
                type = vm.ResolveType(definition.BaseType, GenericContext.For(type));
                definition = vm.FindGuestType(type) ?? FrameworkTypeDefinition(type);
            }
            return null;
        }
    }
}
