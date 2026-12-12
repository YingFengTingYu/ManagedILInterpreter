using System.Reflection;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private sealed class DefaultReflectionBinder;
        private static readonly DefaultReflectionBinder DefaultBinderValue = new();
        private static readonly object EmptyFieldBindingValue = new();

        private sealed record DefaultBinderState(int[] Order, int OriginalLength, bool ParamArray, TypeReference ObjectType);

        internal static bool IsDefaultBinder(object? value) => ReferenceEquals(value, DefaultBinderValue);

        private static TypeReference DefaultBinderType(ModuleDefinition module) =>
            Catalog.Value.FindExported("System.Private.CoreLib", "System.DefaultBinder") ??
            new TypeReference("System", "DefaultBinder", module, module.TypeSystem.CoreLibrary);

        private static bool TryDefaultBinder(ManagedVm vm, MethodReference method, object? target, object?[] args, out object? result)
        {
            result = null;
            if (method is MethodSpecification || method.HasGenericParameters || method.ExplicitThis ||
                method.CallingConvention != MethodCallingConvention.Default || method.Parameters.Count != args.Length)
            {
                return false;
            }
            if (method.Name == "get_DefaultBinder" && !method.HasThis && args.Length == 0 &&
                CapabilityType(method.DeclaringType, "System.Type") && CapabilityType(method.ReturnType, ReflectionBinderName, "System.Reflection"))
            {
                result = DefaultBinderValue;
                return true;
            }
            if (!IsDefaultBinder(target) || !method.HasThis ||
                !CapabilityType(method.DeclaringType, ReflectionBinderName, "System.Reflection") &&
                !CapabilityType(method.DeclaringType, "System.DefaultBinder"))
            {
                return false;
            }
            if (!BinderSlots.Value.TryGetValue(method.Name, out var slot) ||
                !vm.MatchesSignature(method, GenericContext.Empty, slot, GenericContext.Empty))
            {
                return false;
            }

            switch (method.Name)
            {
                case "SelectMethod" when args is [int, Array or null, Array or null, _]:
                    var suppliedTypes = BinderTypes((Array?)args[2], "types", allowNull: false)!;
                    result = SelectDefaultMethod(vm, BinderMatches(args[1]), suppliedTypes);
                    return true;
                case "SelectProperty" when args is [int, Array or null, BclType or null, Array or null, _]:
                    var indexes = BinderTypes((Array?)args[3], "indexes", allowNull: true);
                    result = SelectDefaultProperty(vm, BinderMatches(args[1]), (args[2] as BclType)?.Metadata, indexes);
                    return true;
                case "BindToField" when args is [int fieldFlags, Array or null, var value, _]:
                    result = BindDefaultField(vm, (BindingFlags)fieldFlags,
                        (Array?)args[1] ?? throw new ArgumentNullException("match"), value);
                    return true;
                case "BindToMethod" when args is [int methodFlags, Array or null, VmReference values, _, _, string[] or null, VmReference state]:
                    var candidates = BinderMatches(args[1]);
                    var input = (object?[])values.Value!;
                    object? saved = null;
                    try
                    {
                        result = BindDefaultMethod(vm, (BindingFlags)methodFlags, candidates, ref input, (string[]?)args[5], out saved);
                    }
                    finally
                    {
                        values.Value = input;
                        state.Value = saved;
                    }
                    return true;
                case "ReorderArgumentArray" when args is [VmReference values, var state]:
                    var bound = (object?[])values.Value!;
                    ReorderDefaultArguments(vm, ref bound, state);
                    values.Value = bound;
                    return true;
                case "ChangeType" when args.Length == 3:
                    throw new NotSupportedException("ChangeType operation is not supported.");
                default:
                    return false;
            }
        }

        private static Array BinderMatches(object? match) => match is Array { Length: > 0 } candidates
            ? candidates : throw new ArgumentException("Array may not be empty.", "match");

        private static TypeReference[]? BinderTypes(Array? array, string name, bool allowNull)
        {
            if (array == null && allowNull) return null;
            var types = new TypeReference[array!.Length];
            for (int i = 0; i < types.Length; i++)
            {
                types[i] = (array.GetValue(i) as BclType)?.Metadata ??
                    (allowNull ? throw new ArgumentNullException(name) : throw new NullReferenceException());
            }
            return types;
        }

        private sealed class BinderMethod(ManagedVm vm, object member)
        {
            public object Member { get; } = member;
            public MethodReference Signature { get; } = member switch
            {
                BclMethod method => method.Metadata,
                MappedMethod mapped => mapped.Site,
                _ => throw new NullReferenceException()
            };
            public TypeReference DeclaringType => Member is BclMethod method ? method.DeclaringType : Signature.DeclaringType;
            public GenericContext Scope => Member is BclMethod method
                ? GenericContext.For(method.DeclaringType) with { Methods = method.MethodArguments ?? [] }
                : GenericContext.Empty;
            public TypeReference[] Parameters => field ??= Signature.Parameters
                .Select(parameter => vm.ResolveType(parameter.ParameterType, Scope)).ToArray();
        }

        private sealed record BinderProperty(object Member, TypeReference DeclaringType, string Name, TypeReference Result, TypeReference[] Indexes);
        private sealed record BoundBinderMethod(BinderMethod Method, int[] Order, TypeReference? ExpandedElement,
            TypeReference[] SuppliedParameters);

        private static object? SelectDefaultMethod(ManagedVm vm, Array candidates, TypeReference[] supplied)
        {
            var matches = new List<BinderMethod>();
            foreach (var entry in candidates)
            {
                vm.Tick();
                var method = new BinderMethod(vm, entry!);
                if (BinderParametersAccept(vm, supplied, method.Parameters)) matches.Add(method);
            }
            return BestBinderMatch(vm, matches, (first, second) =>
            {
                int preference = CompareBinderParameters(vm, first.Parameters, second.Parameters, supplied);
                return preference != 0 ? preference : CompareBinderMethods(vm, first, second);
            })?.Member;
        }

        private static object? SelectDefaultProperty(ManagedVm vm, Array candidates, TypeReference? propertyType, TypeReference[]? supplied)
        {
            var matches = new List<BinderProperty>();
            foreach (var entry in candidates)
            {
                vm.Tick();
                BinderProperty property;
                if (entry is BclProperty guest)
                {
                    var scope = GenericContext.For(guest.DeclaringType);
                    property = new BinderProperty(guest, guest.DeclaringType, guest.Metadata.Name,
                        vm.ResolveType(guest.Metadata.PropertyType, scope),
                        guest.Metadata.Parameters.Select(p => vm.ResolveType(p.ParameterType, scope)).ToArray());
                }
                else if (entry is BoundProperty mapped)
                {
                    var getter = mapped.Getter.Site;
                    property = new BinderProperty(mapped, getter.DeclaringType, getter.Name[4..], getter.ReturnType,
                        getter.Parameters.Select(p => p.ParameterType).ToArray());
                }
                else throw new NullReferenceException();

                if ((supplied == null || BinderParametersAccept(vm, supplied, property.Indexes)) &&
                    (propertyType == null || BinderTypeAccepts(vm, propertyType, property.Result)))
                {
                    matches.Add(property);
                }
            }
            return BestBinderMatch(vm, matches, (first, second) =>
            {
                int preference = CompareBinderTypes(vm, first.Result, second.Result, propertyType);
                if (preference == 0 && supplied != null)
                    preference = CompareBinderParameters(vm, first.Indexes, second.Indexes, supplied);
                if (preference == 0 && first.Name == second.Name)
                    preference = CompareBinderOwners(vm, first.DeclaringType, second.DeclaringType);
                return preference;
            })?.Member;
        }

        private static BclField BindDefaultField(ManagedVm vm, BindingFlags flags, Array candidates, object? value)
        {
            if ((flags & BindingFlags.SetField) == 0)
                return (BclField)candidates.GetValue(0)!;
            if (value == null) throw new NullReferenceException();

            var matches = new List<BclField>();
            foreach (var entry in candidates)
            {
                vm.Tick();
                var field = (BclField)entry!;
                var expected = vm.ResolveType(field.Metadata.FieldType, GenericContext.For(field.DeclaringType));
                bool match = ReferenceEquals(value, EmptyFieldBindingValue)
                    ? expected is ArrayType || !expected.IsValueType &&
                        TypeDeclaration(vm, expected) is { IsInterface: false, IsValueType: false }
                    : BinderValueAccepts(vm, value, BinderValueType(vm, expected.Module, value), expected);
                if (match) matches.Add(field);
            }
            return BestBinderMatch(vm, matches, (first, second) => first.Metadata.Name == second.Metadata.Name
                ? CompareBinderOwners(vm, first.DeclaringType, second.DeclaringType) : 0) ?? throw new MissingFieldException();
        }

        private static object BindDefaultMethod(ManagedVm vm, BindingFlags flags, Array candidates, ref object?[] args,
            string[]? names, out object? state)
        {
            state = null;
            var input = args;
            var supplied = new TypeReference?[input.Length];
            var matches = new List<BoundBinderMethod>();
            ModuleDefinition? module = null;
            foreach (var entry in candidates)
            {
                vm.Tick();
                var method = new BinderMethod(vm, entry!);
                if (module == null)
                {
                    module = method.Signature.Module;
                    for (int i = 0; i < input.Length; i++)
                    {
                        vm.Tick();
                        supplied[i] = BinderValueType(vm, module, input[i]);
                    }
                }
                if (MatchBinderMethod(vm, flags, method, input, supplied, names) is { } match) matches.Add(match);
            }

            var selected = BestBinderMatch(vm, matches, (first, second) =>
            {
                if (first.ExpandedElement == null && second.ExpandedElement != null) return -1;
                if (first.ExpandedElement != null && second.ExpandedElement == null) return 1;
                int preference = CompareBinderParameters(vm, first.SuppliedParameters, second.SuppliedParameters, supplied, input);
                if (preference != 0) return preference;
                if (first.Method.Parameters.Length != second.Method.Parameters.Length &&
                    SameSuppliedParameters(first.SuppliedParameters, second.SuppliedParameters, input))
                {
                    return second.Method.Parameters.Length.CompareTo(first.Method.Parameters.Length);
                }
                return CompareBinderMethods(vm, first.Method, second.Method);
            }) ?? throw new MissingMethodException();

            if (names != null)
            {
                state = new DefaultBinderState((int[])selected.Order.Clone(), input.Length, selected.ExpandedElement != null,
                    selected.Method.Signature.Module.TypeSystem.Object);
                ReorderBinderValues(vm, selected.Order, input);
            }
            args = PrepareBinderArguments(vm, selected, input);
            return selected.Method.Member;
        }

        private static BoundBinderMethod? MatchBinderMethod(ManagedVm vm, BindingFlags flags, BinderMethod method,
            object?[] args, TypeReference?[] supplied, string[]? names)
        {
            var parameters = method.Parameters;
            int count = parameters.Length;
            var order = BinderParameterOrder(vm, method.Signature, args.Length, names);
            if (order == null) return null;
            if (count == 0 && args.Length > 0)
            {
                return method.Signature.CallingConvention == MethodCallingConvention.VarArg
                    ? new BoundBinderMethod(method, order, null, args.Select(_ => method.Signature.Module.TypeSystem.Object).ToArray()) : null;
            }

            TypeReference? expanded = null;
            if (count != 0 && parameters[^1] is ArrayType { IsVector: true } array &&
                method.Signature.Parameters[^1].CustomAttributes.Any(a => CapabilityType(a.AttributeType, "System.ParamArrayAttribute")) &&
                (args.Length < count || order[count - 1] == count - 1 &&
                    (args.Length > count || supplied[count - 1] == null || !vm.IsGuestAssignable(supplied[count - 1]!, array))))
            {
                expanded = array.ElementType;
            }
            if (args.Length > count && expanded == null) return null;
            for (int i = args.Length; i < count - (expanded == null ? 0 : 1); i++)
            {
                vm.Tick();
                if (ReferenceEquals(ParameterDefault(vm, method.Signature.Parameters[i], method.Scope), DBNull.Value)) return null;
            }

            var expected = new TypeReference[args.Length];
            int fixedParameters = count - (expanded == null ? 0 : 1);
            for (int i = 0; i < fixedParameters; i++)
            {
                vm.Tick();
                int position = order[i];
                if (position >= args.Length) continue;
                expected[position] = parameters[i];
                var formal = (parameters[i] as ByReferenceType)?.ElementType ?? parameters[i];
                if ((flags & BindingFlags.OptionalParamBinding) != 0 && ReferenceEquals(args[position], Missing.Value)) continue;
                if (!BinderValueAccepts(vm, args[position], supplied[position], formal)) return null;
            }
            if (expanded != null)
            {
                for (int i = fixedParameters; i < args.Length; i++)
                {
                    vm.Tick();
                    expected[i] = expanded;
                    if (args[i] == null && expanded.IsPrimitive || !BinderValueAccepts(vm, args[i], supplied[i], expanded))
                        return null;
                }
            }
            return expected.Any(type => type == null) ? null : new BoundBinderMethod(method, order, expanded, expected);
        }

        private static int[]? BinderParameterOrder(ManagedVm vm, MethodReference method, int argumentCount, string[]? names)
        {
            int count = method.Parameters.Count;
            var order = new int[Math.Max(count, argumentCount)];
            for (int i = 0; i < order.Length; i++) order[i] = i;
            if (names == null || names.Length == 0) return order;
            if (names.Length > count) return null;
            var used = new bool[order.Length];
            order.AsSpan(0, count).Fill(-1);
            for (int i = 0; i < names.Length; i++)
            {
                vm.Tick();
                if (names[i] == null) throw new NullReferenceException();
                int position = 0;
                while (position < count && method.Parameters[position].Name != names[i])
                {
                    vm.Tick();
                    position++;
                }
                if (position == count) return null;
                order[position] = i;
                used[i] = true;
            }
            int next = 0;
            for (int i = 0; i < count; i++)
            {
                if (order[i] >= 0) continue;
                while (next < used.Length && used[next]) next++;
                if (next == used.Length) return null;
                order[i] = next++;
            }
            return order;
        }

        private static object?[] PrepareBinderArguments(ManagedVm vm, BoundBinderMethod selected, object?[] args)
        {
            var method = selected.Method;
            int count = method.Parameters.Length;
            if (count == args.Length && selected.ExpandedElement == null ||
                method.Signature.CallingConvention == MethodCallingConvention.VarArg && count < args.Length)
            {
                return args;
            }
            var result = (object?[])vm.NewArray(method.Signature.Module.TypeSystem.Object, GenericContext.Empty, count);
            int ordinary = count - (selected.ExpandedElement == null ? 0 : 1);
            for (int i = 0; i < ordinary; i++)
            {
                vm.Tick();
                int argument = selected.Order[i];
                result[i] = argument < args.Length ? args[argument] : ParameterDefault(vm, method.Signature.Parameters[i], method.Scope);
            }
            if (selected.ExpandedElement is { } element)
            {
                int length = Math.Max(0, args.Length - ordinary);
                var packed = vm.NewArray(element, GenericContext.Empty, length, initializeValueElements: false);
                for (int i = 0; i < length; i++)
                {
                    vm.Tick();
                    var value = args[ordinary + i];
                    // Packing one argument uses SetValue. Copying a run from object[] requires exact unboxing.
                    if (args.Length == count && element.IsPrimitive)
                        value = ConvertReflectedValue(vm, value, element, default, out _, ordinary + i);
                    else if (element.IsValueType && (value == null || !vm.IsInstance(value, element, GenericContext.Empty)))
                        throw new InvalidCastException();
                    packed.SetValue(value, i);
                }
                result[^1] = packed;
            }
            return result;
        }

        private static void ReorderDefaultArguments(ManagedVm vm, ref object?[] args, object? state)
        {
            var saved = (DefaultBinderState?)state ?? throw new NullReferenceException();
            ReorderBinderValues(vm, saved.Order, args);
            if (saved.ParamArray)
            {
                int last = args.Length - 1;
                if (args.Length == saved.OriginalLength)
                {
                    args[last] = ObjectParamArray(vm, args[last])[0];
                }
                else
                {
                    var result = (object?[])vm.NewArray(saved.ObjectType, GenericContext.Empty, args.Length);
                    Array.Copy(args, result, last);
                    result[last] = ObjectParamArray(vm, args[last])[0];
                    args = result;
                }
            }
            else if (args.Length > saved.OriginalLength)
            {
                var result = (object?[])vm.NewArray(saved.ObjectType, GenericContext.Empty, saved.OriginalLength);
                Array.Copy(args, result, result.Length);
                args = result;
            }
        }

        private static object?[] ObjectParamArray(ManagedVm vm, object? value)
        {
            var array = (object?[])value!;
            if (vm.ArrayElementType(array)?.IsValueType == true) throw new InvalidCastException();
            return array;
        }

        private static void ReorderBinderValues(ManagedVm vm, int[] order, object?[] args)
        {
            var original = (object?[])args.Clone();
            for (int i = 0, next = 0; i < args.Length; next++)
            {
                vm.Tick();
                if (order[next] >= args.Length) continue;
                args[i] = original[order[next]];
                order[next] = i;
                i++;
            }
        }

        private static bool BinderParametersAccept(ManagedVm vm, TypeReference[] supplied, TypeReference[] expected)
        {
            if (supplied.Length != expected.Length) return false;
            for (int i = 0; i < supplied.Length; i++)
            {
                vm.Tick();
                if (!BinderTypeAccepts(vm, supplied[i], expected[i])) return false;
            }
            return true;
        }

        private static bool BinderTypeAccepts(ManagedVm vm, TypeReference supplied, TypeReference expected) =>
            Matches(supplied, expected) || expected.MetadataType == MetadataType.Object ||
            (expected.IsPrimitive ? BinderWidens(vm, supplied, expected) : vm.IsGuestAssignable(supplied, expected));

        private static bool BinderWidens(ManagedVm vm, TypeReference supplied, TypeReference expected)
        {
            var storage = vm.ReflectedArgumentStorage(supplied);
            return storage.IsPrimitive && (Matches(storage, expected) ||
                CanWidenArgument(vm.Default(storage, GenericContext.Empty)!, expected.MetadataType));
        }

        private static TypeReference? BinderValueType(ManagedVm vm, ModuleDefinition module, object? value) => value switch
        {
            null => null,
            BoundEnumConstant enumeration => enumeration.Type,
            _ => RuntimeTypeOf(vm, module, value)
        };

        private static bool BinderValueAccepts(ManagedVm vm, object? value, TypeReference? supplied, TypeReference expected) =>
            value == null || (supplied != null ? BinderTypeAccepts(vm, supplied, expected) :
                vm.IsInstance(value, expected, GenericContext.Empty));

        private static T? BestBinderMatch<T>(ManagedVm vm, List<T> matches, Func<T, T, int> compare) where T : class
        {
            if (matches.Count == 0) return null;
            var best = matches[0];
            bool ambiguous = false;
            for (int i = 1; i < matches.Count; i++)
            {
                vm.Tick();
                int preference = compare(best, matches[i]);
                if (preference > 0)
                {
                    best = matches[i];
                    ambiguous = false;
                }
                else if (preference == 0) ambiguous = true;
            }
            return ambiguous ? throw new AmbiguousMatchException() : best;
        }

        private static int CompareBinderParameters(ManagedVm vm, TypeReference[] first, TypeReference[] second,
            TypeReference?[] supplied, object?[]? values = null)
        {
            int preference = 0;
            for (int i = 0; i < supplied.Length; i++)
            {
                vm.Tick();
                if (values != null && ReferenceEquals(values[i], Missing.Value) || Matches(first[i], second[i])) continue;
                int current = CompareBinderTypes(vm, first[i], second[i], supplied[i]);
                if (current == 0 || preference != 0 && preference != current) return 0;
                preference = current;
            }
            return preference;
        }

        private static bool SameSuppliedParameters(TypeReference[] first, TypeReference[] second, object?[] values)
        {
            for (int i = 0; i < values.Length; i++)
            {
                if (!ReferenceEquals(values[i], Missing.Value) && !Matches(first[i], second[i])) return false;
            }
            return true;
        }

        private static int CompareBinderTypes(ManagedVm vm, TypeReference first, TypeReference second, TypeReference? supplied)
        {
            if (Matches(first, second)) return 0;
            if (supplied != null)
            {
                if (Matches(first, supplied)) return -1;
                if (Matches(second, supplied)) return 1;
            }
            if (first is ByReferenceType left)
            {
                if (second is not ByReferenceType && Matches(left.ElementType, second)) return 1;
                first = left.ElementType;
            }
            if (second is ByReferenceType right)
            {
                if (Matches(right.ElementType, first)) return -1;
                second = right.ElementType;
            }

            bool primitive = first.IsPrimitive && second.IsPrimitive;
            bool firstFitsSecond = primitive ? BinderWidens(vm, first, second) : vm.IsGuestAssignable(first, second);
            bool secondFitsFirst = primitive ? BinderWidens(vm, second, first) : vm.IsGuestAssignable(second, first);
            return firstFitsSecond == secondFitsFirst ? 0 : firstFitsSecond ? -1 : 1;
        }

        private static int CompareBinderMethods(ManagedVm vm, BinderMethod first, BinderMethod second)
        {
            if (first.Parameters.Length != second.Parameters.Length ||
                !first.Parameters.Zip(second.Parameters).All(pair => Matches(pair.First, pair.Second))) return 0;
            // CLR global MethodInfo descriptors have a null DeclaringType.
            if (!vm.Profile.MonoCompatibility && (Global(first) || Global(second))) throw new NullReferenceException();
            return CompareBinderOwners(vm, first.DeclaringType, second.DeclaringType);

            static bool Global(BinderMethod method) =>
                method.Member is BclMethod guest && IsModuleGlobalType(guest.Metadata.DeclaringType);
        }

        private static int CompareBinderOwners(ManagedVm vm, TypeReference first, TypeReference second)
        {
            int Depth(TypeReference type)
            {
                for (int depth = 1; depth < 256; depth++)
                {
                    vm.Tick();
                    if (type is ArrayType)
                        type = new TypeReference("System", "Array", type.Module, type.Module.TypeSystem.CoreLibrary);
                    else if (TypeDeclaration(vm, type)?.BaseType is { } parent)
                        type = vm.ResolveType(parent, GenericContext.For(type));
                    else return depth;
                }
                throw new VmFaultException("Invalid default binder type hierarchy.");
            }
            return Depth(second).CompareTo(Depth(first));
        }
    }
}
