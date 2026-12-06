using System.Reflection;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal partial class ManagedVm
    {
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<TypeDefinition, ILookup<string, MethodDefinition>> methodsByName = new();

        internal IEnumerable<MethodDefinition> MethodCandidates(TypeDefinition type, string? exactName)
        {
            if (exactName == null || PackageAssemblies.IsEmitModule(type.Module)) return type.Methods;
            if (!methodsByName.TryGetValue(type, out var index))
            {
                index = type.Methods.ToLookup(method => { Tick(); return method.Name; }, StringComparer.Ordinal);
                methodsByName.Add(type, index);
            }
            return index[exactName];
        }
    }

    internal static partial class ManagedBcl
    {
        private sealed class MemberLookup
        {
            public string? Name;
            public bool Prefix;
            public BindingFlags Flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static;
            public TypeReference? PropertyType;
            public int? GenericArity;
            public object? Binder;
            public Array? Types;
            public BclType? ReturnType;
            public Array? Modifiers;
            public bool HasSignature => Types != null || ReturnType != null;

            public static MemberLookup? From(MethodReference request, object?[] args)
            {
                var query = new MemberLookup();
                for (int i = 0; i < args.Length; i++)
                {
                    switch (request.Parameters[i].ParameterType.FullName, args[i])
                    {
                        case ("System.String", string name): query.Name = name; break;
                        case ("System.Reflection.BindingFlags", int flags): query.Flags = (BindingFlags)flags; break;
                        case ("System.Type", BclType type): query.ReturnType = type; query.PropertyType = type.Metadata; break;
                        case ("System.Type", null): break;
                        case ("System.Type[]", Array types):
                            query.Types = types;
                            if (request.Name != "GetProperty")
                            {
                                for (int j = 0; j < types.Length; j++)
                                {
                                    if (types.GetValue(j) == null) throw new ArgumentNullException("types");
                                }
                            }
                            break;
                        case ("System.Int32", int arity):
                            ArgumentOutOfRangeException.ThrowIfNegative(arity, "genericParameterCount");
                            query.GenericArity = arity;
                            break;
                        case ("System.String", null): throw new ArgumentNullException("name");
                        case ("System.Type[]", null): throw new ArgumentNullException("types");
                        case ("System.Reflection.ParameterModifier[]", null or Array): query.Modifiers = (Array?)args[i]; break;
                        case ("System.Reflection.Binder", null): break;
                        case ("System.Reflection.Binder", { } binder)
                            when ReflectionType(request.Parameters[i].ParameterType, "System.Reflection.Binder"):
                            if (!IsDefaultBinder(binder)) query.Binder = binder;
                            break;
                        case ("System.Reflection.CallingConventions", int): break;
                        default: return null;
                    }
                }
                return query;
            }

            public bool Accept(string name, bool isPublic, bool isPrivate, bool isStatic, bool inherited)
            {
                if (inherited && (isPrivate || isStatic && !Flags.HasFlag(BindingFlags.FlattenHierarchy)))
                {
                    return false;
                }

                return Flags.HasFlag(isPublic ? BindingFlags.Public : BindingFlags.NonPublic)
                                    && Flags.HasFlag(isStatic ? BindingFlags.Static : BindingFlags.Instance)
                                    && MatchesName(name);
            }

            public bool MatchesName(string name)
            {
                if (Name == null) return true;
                return MatchesName(name, Name);
            }

            public bool MatchesName(string name, string pattern)
            {
                var comparison = Flags.HasFlag(BindingFlags.IgnoreCase) ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                return Prefix ? name.StartsWith(pattern, comparison) : string.Equals(name, pattern, comparison);
            }

            public bool AcceptParameters(ManagedVm vm, MethodReference method, GenericContext context)
            {
                if (Types == null) return true;
                int requested = Types.Length;
                int declared = method.Parameters.Count;
                if (requested == declared)
                    return !Flags.HasFlag(BindingFlags.ExactBinding) || Flags.HasFlag(BindingFlags.InvokeMethod) ||
                        MatchingParameters(vm, method.Parameters, context);

                const BindingFlags invoke = BindingFlags.InvokeMethod | BindingFlags.CreateInstance |
                    BindingFlags.GetProperty | BindingFlags.SetProperty;
                if ((Flags & invoke) == 0) return false;
                if (requested > declared && method.CallingConvention == MethodCallingConvention.VarArg) return true;
                if (requested < declared && Flags.HasFlag(BindingFlags.OptionalParamBinding) &&
                    method.Parameters[requested].IsOptional) return true;
                return declared > 0 && requested >= declared - 1 &&
                    method.Parameters[declared - 1] is { ParameterType: ArrayType } last &&
                    last.CustomAttributes.Any(a => ReflectionType(a.AttributeType, "System.ParamArrayAttribute"));
            }

            public bool MatchingParameters(ManagedVm vm, IList<ParameterDefinition> parameters, GenericContext context)
            {
                if (Types == null) return true;
                for (int i = 0; i < Types.Length; i++)
                {
                    if (i >= parameters.Count || Types.GetValue(i) is not BclType supplied ||
                        ReflectionKey(vm.ResolveType(parameters[i].ParameterType, context)) != ReflectionKey(supplied.Metadata))
                        return false;
                }
                return true;
            }

            public bool AcceptProperty(int indexes) => Types == null || Types.Length == indexes;
        }

        private static object? SelectLookupMember(ManagedVm vm, MethodReference site, MemberLookup query, List<object> candidates)
        {
            if (candidates.Count == 0) return null;

            if (site.Name == "GetProperty")
            {
                static (IList<ParameterDefinition> Indexes, TypeReference Type, GenericContext Context) Signature(object candidate)
                {
                    if (candidate is BclProperty property)
                        return (property.Metadata.Parameters, property.Metadata.PropertyType, GenericContext.For(property.DeclaringType));
                    var getter = ((BoundProperty)candidate).Getter.Site;
                    return (getter.Parameters, getter.ReturnType, GenericContext.Empty);
                }

                if (query.Types is null or { Length: 0 })
                {
                    if (candidates.Count == 1)
                    {
                        var (_, type, context) = Signature(candidates[0]);
                        return query.PropertyType == null || Matches(vm.ResolveType(type, context), query.PropertyType) ? candidates[0] : null;
                    }
                    if (query.PropertyType == null) throw new AmbiguousMatchException(query.Name);
                }
                if (query.Flags.HasFlag(BindingFlags.ExactBinding))
                {
                    var exact = candidates.Where(candidate =>
                    {
                        var (indexes, type, context) = Signature(candidate);
                        return query.MatchingParameters(vm, indexes, context) &&
                            (query.PropertyType == null || Matches(vm.ResolveType(type, context), query.PropertyType));
                    }).ToList();
                    return SingleLookupMember(query, exact);
                }

                var properties = LookupCandidateArray(vm, site, candidates);
                return query.Binder is { } propertyBinder
                    ? CallBinder(vm, propertyBinder, "SelectProperty",
                        [(int)query.Flags, properties, query.ReturnType, query.Types, query.Modifiers])
                    : SelectDefaultProperty(vm, properties, query.PropertyType, BinderTypes(query.Types, "indexes", allowNull: true));
            }

            bool constructor = site.Name == "GetConstructor";
            if (query.Types is { Length: 0 } && candidates.Count == 1 &&
                (!constructor || LookupMethodSignature(candidates[0]).Method.Parameters.Count == 0)) return candidates[0];
            if (constructor && query.Flags.HasFlag(BindingFlags.ExactBinding))
            {
                var exact = candidates.Where(candidate =>
                {
                    var (method, context) = LookupMethodSignature(candidate);
                    return method.Parameters.Count != 0 && query.MatchingParameters(vm, method.Parameters, context);
                }).ToList();
                return SingleLookupMember(query, exact);
            }

            var methods = LookupCandidateArray(vm, site, candidates);
            var selected = query.Binder is { } methodBinder
                ? CallBinder(vm, methodBinder, "SelectMethod", [(int)query.Flags, methods, query.Types, query.Modifiers])
                : SelectDefaultMethod(vm, methods, BinderTypes(query.Types, "types", allowNull: false)!);
            return vm.IsInstance(selected, site.ReturnType, GenericContext.Empty) ? selected : null;
        }

        private static (MethodReference Method, GenericContext Context) LookupMethodSignature(object value) => value switch
        {
            BclMethod method => (method.Metadata, GenericContext.For(method.DeclaringType)),
            MappedMethod method => (method.Site, GenericContext.Empty),
            _ => throw new VmFaultException("Invalid reflection method candidate."),
        };

        private static object? SingleLookupMember(MemberLookup query, List<object> candidates) =>
            candidates.Count > 1 ? throw new AmbiguousMatchException(query.Name) : candidates.FirstOrDefault();

        private static Array LookupCandidateArray(ManagedVm vm, MethodReference site, List<object> candidates)
        {
            var array = vm.NewArray(site.ReturnType, GenericContext.Empty, candidates.Count);
            for (int i = 0; i < candidates.Count; i++) array.SetValue(candidates[i], i);
            return array;
        }

        // GetMembers uses the same filtering, hiding and override rules as the typed queries.
        // Its member categories follow the desktop RuntimeType order.
        private static bool AllGuestMembers(ManagedVm vm, MethodReference site, TypeReference type, TypeDefinition? definition,
            object?[] args, out object? result, bool declaredOnly = false)
        {
            var found = new List<object?>();
            foreach (var (_, name, _) in MemberGroups)
            {
                var query = new MethodReference(name, site.ReturnType, site.DeclaringType) { HasThis = true };
                foreach (var parameter in site.Parameters)
                {
                    query.Parameters.Add(new ParameterDefinition(parameter.ParameterType));
                }

                object? members;
                bool handled = declaredOnly ? LookupDeclaredTypeMember(vm, query, type, definition, args, out members) :
                    name == "GetNestedTypes" ? TryTypeShape(vm, query, type, definition, args, out members) :
                    FindMember(vm, query, type, definition!, args, out members);
                if (!handled || members is not Array group) { result = null; return false; }
                foreach (var member in group) { vm.Tick(); found.Add(member); }
            }
            var values = vm.NewArray(((ArrayType)site.ReturnType).ElementType, GenericContext.Empty, found.Count);
            for (int i = 0; i < found.Count; i++)
            {
                values.SetValue(found[i], i);
            }

            result = values; return true;
        }

        private static bool FindMember(ManagedVm vm, MethodReference site, TypeReference type, TypeDefinition definition,
            object?[] args, out object? result, TypeReference? reflected = null, MemberLookup? namedQuery = null,
            List<object>? collected = null)
        {
            result = null;
            var query = namedQuery ?? MemberLookup.From(site, args);
            if (query is null)
            {
                return false;
            }

            bool many = site.Name is "GetFields" or "GetMethods" or "GetProperties" or "GetConstructors" or "GetEvents";
            var matches = collected ?? new List<object>();
            var reflectedType = reflected ?? type;
            var hidden = new HashSet<string>(StringComparer.Ordinal);
            var declaringDepths = new Dictionary<string, int>(StringComparer.Ordinal);
            var overridden = new HashSet<string>(StringComparer.Ordinal);
            for (int depth = 0; ; depth++)
            {
                if (depth >= 256)
                {
                    throw new VmFaultException("Invalid guest inheritance depth.");
                }

                var context = GenericContext.For(type);
                bool Accept(string name, bool pub, bool priv, bool stat)
                {
                    vm.Tick();
                    bool inherited = depth != 0 || reflected is ArrayType ||
                        reflected is GenericParameter && (site.Name is "GetMethods" or "GetFields");
                    return (!inherited || !query.Flags.HasFlag(BindingFlags.DeclaredOnly)) &&
                        query.Accept(name, pub, priv, stat, inherited);
                }
                TypeReference[] Parameters(IEnumerable<ParameterDefinition> p) =>
                    p.Select(parameter => vm.ResolveType(parameter.ParameterType, context)).ToArray();
                static string Signature(string name, TypeReference[] parameters) =>
                    name + "(" + string.Join(",", parameters.Select(ManagedVm.TypeKey)) + ")";

                switch (site.Name)
                {
                    case "GetEvent" or "GetEvents":
                        foreach (var e in definition.Events)
                        {
                            var entry = new GuestEvent(e, type, reflectedType);
                            if ((entry.Add ?? entry.Remove ?? entry.Raise) is not { } accessor ||
                                !Accept(e.Name, entry.Add?.IsPublic == true || entry.Remove?.IsPublic == true || entry.Raise?.IsPublic == true,
                                    false, accessor.IsStatic))
                            {
                                continue;
                            }

                            if (hidden.Add(e.Name))
                            {
                                matches.Add(entry);
                            }
                        }
                        break;
                    case "GetConstructor" or "GetConstructors":
                        foreach (var m in definition.Methods)
                        {
                            if (m.IsConstructor && Accept(m.Name, m.IsPublic, m.IsPrivate, m.IsStatic) && query.AcceptParameters(vm, m, context))
                            {
                                matches.Add(new BclMethod(m, type, reflectedType));
                            }
                        }
                        break;
                    case "GetField" or "GetFields":
                        foreach (var f in definition.Fields)
                        {
                            if (Accept(f.Name, f.IsPublic, f.IsPrivate, f.IsStatic))
                            {
                                matches.Add(new BclField(f, type, reflectedType));
                            }
                        }

                        break;
                    case "GetMethod" or "GetMethods":
                        string? exactName = query.Prefix || query.Flags.HasFlag(BindingFlags.IgnoreCase) ? null : query.Name;
                        foreach (var m in vm.MethodCandidates(definition, exactName))
                        {
                            if (m.IsConstructor || !Accept(m.Name, m.IsPublic, m.IsPrivate && !m.IsVirtual, m.IsStatic)
                                || query.GenericArity is { } arity && arity != m.GenericParameters.Count)
                            {
                                continue;
                            }

                            if (!query.AcceptParameters(vm, m, context))
                            {
                                continue;
                            }

                            var parameters = Parameters(m.Parameters);
                            var signature = Signature(m.Name + "`" + m.GenericParameters.Count, parameters);
                            // Single-method lookup prefers the nearest declaration of the same signature.
                            // GetMethods also includes hidden, non-overridden base methods.
                            if (!many && !query.HasSignature && declaringDepths.TryGetValue(signature, out var declaringDepth) && declaringDepth != depth)
                            {
                                continue;
                            }
                            declaringDepths.TryAdd(signature, depth);

                            if (m.IsVirtual)
                            {
                                bool skip = overridden.Contains(signature);
                                if (m.IsNewSlot)
                                {
                                    overridden.Remove(signature);
                                }
                                else
                                {
                                    overridden.Add(signature);
                                }

                                if (skip)
                                {
                                    continue;
                                }
                            }
                            matches.Add(new BclMethod(m, type, reflectedType));
                        }
                        break;
                    case "GetProperty" or "GetProperties":
                        foreach (var p in definition.Properties)
                        {
                            var property = new BclProperty(p, type, reflectedType);
                            var accessor = property.Getter ?? property.Setter;
                            if (accessor == null || !Accept(p.Name, property.Getter?.IsPublic == true || property.Setter?.IsPublic == true,
                                false, accessor.IsStatic))
                            {
                                continue;
                            }

                            var parameters = Parameters(p.Parameters);
                            var propertyType = vm.ResolveType(p.PropertyType, context);
                            if (!query.AcceptProperty(p.Parameters.Count))
                            {
                                continue;
                            }

                            if (hidden.Add(Signature(p.Name, parameters) + ":" + ManagedVm.TypeKey(propertyType)))
                            {
                                matches.Add(property);
                            }
                        }
                        break;
                }
                if (site.Name is "GetConstructor" or "GetConstructors" || site.Name == "GetField" && matches.Count != 0 || query.Flags.HasFlag(BindingFlags.DeclaredOnly)
                    || definition.BaseType is null)
                {
                    break;
                }

                type = vm.ResolveType(definition.BaseType, context);
                if ((vm.FindGuestType(type) ?? FrameworkTypeDefinition(type)) is not { } parent)
                {
                    break;
                }

                definition = parent;
            }
            if (collected != null)
            {
                return true;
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
