using System.Reflection;
using System.Runtime.CompilerServices;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private static readonly ConditionalWeakTable<ArrayType, MappedMethod[]> arrayMethods = new();

        private static MappedMethod? ResolveArrayMember(ManagedVm vm, MethodReference site, ArrayType owner, GenericContext context)
        {
            var shape = (ArrayType)vm.ResolveType(owner, context);
            var candidates = site.Name == ".ctor" ? BuildArrayConstructors(shape) : arrayMethods.GetValue(shape, BuildArrayMethods);
            return candidates.FirstOrDefault(candidate => candidate.Site.DeclaringType is ArrayType &&
                candidate.Site.Name == site.Name && vm.MatchesSignature(site, context, candidate.Site, GenericContext.Empty));
        }

        private static IEnumerable<MappedMethod> BuildArrayConstructors(ArrayType shape)
        {
            var ts = shape.Module.TypeSystem;
            var count = shape.Rank;
            yield return Constructor(count);
            if (!shape.IsVector)
            {
                yield return Constructor(count * 2);
                yield break;
            }

            for (var nested = shape.ElementType as ArrayType; nested?.IsVector == true; nested = nested.ElementType as ArrayType)
            {
                if (++count > 64)
                {
                    throw new VmLimitException("Nested array constructor depth exceeded.");
                }
                yield return Constructor(count);
            }

            MappedMethod Constructor(int size)
            {
                var method = new MethodReference(".ctor", ts.Void, shape) { HasThis = true };
                for (int i = 0; i < size; i++)
                {
                    method.Parameters.Add(new ParameterDefinition("", 0, ts.Int32));
                }
                return new MappedMethod(method, shape);
            }
        }

        private static bool FindArrayMethods(ManagedVm vm, MethodReference site, ArrayType array, object?[] args,
            out object? result, MemberLookup? namedQuery = null)
        {
            result = null;
            if (!site.HasThis || (namedQuery ?? MemberLookup.From(site, args)) is not { } query)
            {
                return false;
            }
            var parent = new TypeReference("System", "Array", array.Module, array.Module.TypeSystem.CoreLibrary);
            var metadata = FrameworkTypeDefinition(parent);
            var methods = new List<object>();
            foreach (var member in arrayMethods.GetValue(array, BuildArrayMethods))
            {
                vm.Tick();
                bool inherited = member.Site.DeclaringType != member.Reflected;
                if (inherited && (metadata != null || query.Flags.HasFlag(BindingFlags.DeclaredOnly)) || query.GenericArity is > 0 ||
                    !query.Accept(member.Site.Name, member.IsPublic, !member.IsPublic && !member.IsFamily, !member.Site.HasThis, inherited) ||
                    !query.AcceptParameters(vm, member.Site, GenericContext.Empty))
                {
                    continue;
                }
                methods.Add(member);
            }
            if (site.Name == "GetMethod")
            {
                if (query.HasSignature)
                {
                    if (metadata != null && !query.Flags.HasFlag(BindingFlags.DeclaredOnly) &&
                        !FindMember(vm, site, parent, metadata, args, out _, array, query, methods)) return false;
                    result = SelectLookupMember(vm, site, query, methods);
                    return true;
                }
                if (methods.Count == 0 && metadata != null && !query.Flags.HasFlag(BindingFlags.DeclaredOnly))
                {
                    return FindMember(vm, site, parent, metadata, args, out result, array, query);
                }
                result = SingleLookupMember(query, methods);
                return true;
            }
            if (metadata != null && !query.Flags.HasFlag(BindingFlags.DeclaredOnly))
            {
                if (!FindMember(vm, site, parent, metadata, args, out var inherited, array, query) || inherited is not Array members)
                {
                    return false;
                }
                foreach (var member in members)
                {
                    vm.Tick();
                    methods.Add(member!);
                }
            }
            var items = vm.NewArray(((ArrayType)site.ReturnType).ElementType, GenericContext.Empty, methods.Count);
            for (int i = 0; i < methods.Count; i++)
            {
                items.SetValue(methods[i], i);
            }

            result = items;
            return true;
        }

        private static MappedMethod[] BuildArrayMethods(ArrayType shape)
        {
            if (shape.Rank is < 1 or > 32)
            {
                throw new ArgumentException("Invalid array rank.");
            }

            var ts = shape.Module.TypeSystem;
            var methods = new List<MappedMethod>();
            var parent = new TypeReference("System", "Array", shape.Module, ts.CoreLibrary);
            void AddAccessor(string name, TypeReference returns)
            {
                var member = new MethodReference(name, returns, shape) { HasThis = true };
                for (int i = 0; i < shape.Rank; i++)
                {
                    member.Parameters.Add(new ParameterDefinition(ts.Int32));
                }

                if (name == "Set")
                {
                    member.Parameters.Add(new ParameterDefinition(shape.ElementType));
                }

                methods.Add(new(member, shape, IsVirtual: false));
            }
            AddAccessor("Get", shape.ElementType);
            AddAccessor("Set", ts.Void);
            AddAccessor("Address", new ByReferenceType(shape.ElementType));
            const string properties = "ip- get_Length vSystem.Int32\nip- get_LongLength vSystem.Int64\nip- get_Rank vSystem.Int32\n" +
                "i-- GetLength vSystem.Int32 -vSystem.Int32 dimension\ni-- GetLongLength vSystem.Int64 -vSystem.Int32 dimension\n" +
                "i-- GetUpperBound vSystem.Int32 -vSystem.Int32 dimension\ni-- GetLowerBound vSystem.Int32 -vSystem.Int32 dimension\ni-v Clone cSystem.Object";
            methods.AddRange(ReadBoundMethods(parent, properties).Select(m => m with { Reflected = shape }));
            foreach (var name in new[] { "GetValue", "SetValue" })
            {
                foreach (var indexType in new[] { ts.Int32, ts.Int64 })
                {
                    for (int count = 0; count <= 3; count++)
                    {
                        var member = new MethodReference(name, name == "GetValue" ? ts.Object : ts.Void, parent) { HasThis = true };
                        if (name == "SetValue")
                        {
                            member.Parameters.Add(new ParameterDefinition("value", 0, ts.Object));
                        }

                        if (count == 0)
                        {
                            member.Parameters.Add(new ParameterDefinition("indices", 0, new ArrayType(indexType)));
                        }

                        for (int i = 0; i < count; i++)
                        {
                            member.Parameters.Add(new ParameterDefinition(count == 1 ? "index" : "index" + (i + 1), 0, indexType));
                        }
                        methods.Add(new(member, shape, IsVirtual: false));
                    }
                }
            }

            methods.AddRange(ReadBoundMethods(ts.Object, BoundRows(ts.Object)!)
                            .Where(m => !m.IsConstructor).Select(m => m with { Reflected = shape }));
            return methods.ToArray();
        }
    }
}
