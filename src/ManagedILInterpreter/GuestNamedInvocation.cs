using System.Globalization;
using System.Reflection;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const BindingFlags MemberBindingMask = (BindingFlags)0xff;
        private const BindingFlags InvocationMask = (BindingFlags)0xff00;
        private const BindingFlags FieldInvocation = BindingFlags.GetField | BindingFlags.SetField;
        private const BindingFlags PropertyInvocation = BindingFlags.GetProperty | BindingFlags.SetProperty;
        private const BindingFlags MethodInvocation = BindingFlags.InvokeMethod | PropertyInvocation;

        private static bool IsVectorParameter(TypeReference type, string elementName, string? facade = null) =>
            type is ArrayType { IsVector: true } array && CapabilityType(array.ElementType, elementName, facade);

        private static bool TryInvokeNamedMember(ManagedVm vm, MethodReference site, TypeReference type,
            TypeDefinition? definition, object?[] args, out object? result)
        {
            result = null;
            if (site.Name != "InvokeMember" || !site.HasThis || !ValidScalarSignature(site) ||
                !CapabilityType(site.DeclaringType, "System.Type") || !CapabilityType(site.ReturnType, "System.Object") ||
                site.Parameters.Count is not (5 or 6 or 8) ||
                !CapabilityType(site.Parameters[0].ParameterType, "System.String") ||
                !CapabilityType(site.Parameters[1].ParameterType, "System.Reflection.BindingFlags", "System.Reflection") ||
                !CapabilityType(site.Parameters[2].ParameterType, ReflectionBinderName, "System.Reflection") ||
                !CapabilityType(site.Parameters[3].ParameterType, "System.Object") ||
                !IsVectorParameter(site.Parameters[4].ParameterType, "System.Object") ||
                site.Parameters.Count == 6 && !CapabilityType(site.Parameters[5].ParameterType, "System.Globalization.CultureInfo", "System.Globalization") ||
                site.Parameters.Count == 8 && (!IsVectorParameter(site.Parameters[5].ParameterType, ParameterModifierName, "System.Reflection") ||
                    !CapabilityType(site.Parameters[6].ParameterType, "System.Globalization.CultureInfo", "System.Globalization") ||
                    !IsVectorParameter(site.Parameters[7].ParameterType, "System.String")))
            {
                return false;
            }

            var flags = (BindingFlags)(int)args[1]!;
            var providedArgs = (object?[]?)args[4];
            var modifiers = args.Length == 8 ? (Array?)args[5] : null;
            var namedParams = args.Length == 8 ? (string[]?)args[7] : null;
            var culture = args.Length switch { 6 => (CultureInfo?)args[5], 8 => (CultureInfo?)args[6], _ => null };
            var binder = IsDefaultBinder(args[2]) ? null : args[2];
            if (type is GenericParameter)
            {
                throw new InvalidOperationException("Cannot invoke a member of a generic parameter.");
            }
            if ((flags & InvocationMask) == 0)
            {
                throw new ArgumentException("Specify an invocation operation.", "bindingFlags");
            }
            if ((flags & MemberBindingMask) == 0)
            {
                flags |= BindingFlags.Public | BindingFlags.Instance;
                if (!flags.HasFlag(BindingFlags.CreateInstance))
                {
                    flags |= BindingFlags.Static;
                }
            }
            if (namedParams != null && (namedParams.Length > (providedArgs?.Length ?? 0) || Array.IndexOf(namedParams, null) >= 0))
            {
                throw new ArgumentException("Invalid named arguments.", nameof(namedParams));
            }

            var invocation = new ReflectedInvocation(flags, binder, culture);
            if (flags.HasFlag(BindingFlags.CreateInstance))
            {
                if ((flags & (MethodInvocation | FieldInvocation)) != 0)
                {
                    throw new ArgumentException("CreateInstance cannot be combined with another invocation operation.", "bindingFlags");
                }

                result = ActivateGuestWithBinder(vm, site, type, invocation, providedArgs);
                return true;
            }

            string name = (string?)args[0] ?? throw new ArgumentNullException("name");
            if (definition == null)
            {
                return false;
            }
            if (name is "" or "[DISPID=0]")
            {
                name = DefaultMemberName(vm, type, definition) ?? "ToString";
            }
            if ((flags & (BindingFlags.PutDispProperty | BindingFlags.PutRefDispProperty)) != 0)
            {
                flags |= BindingFlags.SetProperty;
                invocation = invocation with { Flags = flags };
            }

            object? receiver = args[3];
            bool prefix = name.EndsWith('*');
            var query = new MemberLookup { Name = prefix ? name[..^1] : name, Flags = flags, Prefix = prefix };
            if ((flags & FieldInvocation) != 0 && TryInvokeNamedField(vm, site, type, definition, query, invocation, receiver,
                providedArgs, out result))
            {
                return true;
            }

            bool get = flags.HasFlag(BindingFlags.GetProperty);
            bool set = flags.HasFlag(BindingFlags.SetProperty);
            bool invoke = flags.HasFlag(BindingFlags.InvokeMethod);
            if (set && (get || invoke))
            {
                throw new ArgumentException("SetProperty cannot be combined with GetProperty or InvokeMethod.", "bindingFlags");
            }

            int count = providedArgs?.Length ?? 0;
            var finalists = invoke ? InvocationCandidates(vm, site, type, definition, query, "GetMethods", "MethodInfo")
                .Cast<BclMethod>().Where(method => IsInvocationArity(method.Metadata, flags, count)).ToList() : [];
            if (finalists.Count == 0 && (get || set))
            {
                foreach (BclProperty property in InvocationCandidates(vm, site, type, definition, query, "GetProperties", "PropertyInfo"))
                {
                    vm.Tick();
                    var accessor = set ? property.Setter : property.Getter;
                    if (accessor != null && query.Accept(property.Metadata.Name, accessor.IsPublic, accessor.IsPrivate,
                        accessor.IsStatic, !Matches(type, property.DeclaringType)) && IsInvocationArity(accessor, flags, count))
                    {
                        finalists.Add(new BclMethod(accessor, property.DeclaringType, property.ReflectedType));
                    }
                }
            }

            if (finalists.Count == 0)
            {
                throw new MissingMethodException(type.FullName, name);
            }
            if (finalists.Count == 1 && count == 0 && !finalists[0].Metadata.HasParameters &&
                !flags.HasFlag(BindingFlags.OptionalParamBinding))
            {
                var method = finalists[0];
                result = InvokeMember(vm, method.Metadata, method.DeclaringType, receiver, [], method.MethodArguments, invocation);
                return true;
            }

            providedArgs ??= (object?[])vm.EmptyArray(site.Module.TypeSystem.Object, GenericContext.Empty);
            var candidates = InvocationArray(vm, site, "MethodInfo", finalists);
            object? selected;
            object? state;
            try
            {
                selected = BindInvocation(vm, invocation, candidates, ref providedArgs, modifiers, namedParams, out state);
            }
            catch (Exception error) when (IsMissingBindingMethod(vm, site, error))
            {
                throw new MissingMethodException(type.FullName, name);
            }
            if (selected == null)
            {
                throw new MissingMethodException(type.FullName, name);
            }

            var values = providedArgs ?? [];
            result = selected switch
            {
                BclMethod { Metadata.IsConstructor: false } member =>
                    InvokeMember(vm, member.Metadata, member.DeclaringType, receiver, values, member.MethodArguments, invocation),
                MappedMethod { IsConstructor: false } mapped => InvokeNamedMappedMethod(vm, mapped, receiver, values, invocation),
                _ => throw new InvalidCastException("The binder must return a method descriptor.")
            };
            ReorderInvocation(vm, invocation, ref providedArgs, state);
            return true;
        }

        private static object? InvokeNamedMappedMethod(ManagedVm vm, MappedMethod mapped, object? receiver,
            object?[] values, ReflectedInvocation invocation)
        {
            var method = mapped.Site;
            CheckTarget(vm, !method.HasThis, receiver, method.DeclaringType);
            return InvokeReflected(vm, null, method, method.DeclaringType, null, receiver, values,
                mappedVirtual: mapped.IsVirtual, invocation: invocation);
        }

        private static bool TryInvokeNamedField(ManagedVm vm, MethodReference site, TypeReference type, TypeDefinition definition,
            MemberLookup query, ReflectedInvocation invocation, object? receiver, object?[]? args, out object? result)
        {
            result = null;
            var flags = invocation.Flags;
            bool get = flags.HasFlag(BindingFlags.GetField);
            if (!get && args == null)
            {
                throw new ArgumentNullException("providedArgs");
            }
            if (get && (flags & (BindingFlags.SetField | BindingFlags.SetProperty)) != 0 ||
                !get && (flags & (BindingFlags.GetProperty | BindingFlags.InvokeMethod)) != 0)
            {
                throw new ArgumentException("Invalid combination of field invocation flags.", "bindingFlags");
            }

            var fields = InvocationCandidates(vm, site, type, definition, query, "GetFields", "FieldInfo");
            BclField? field = null;
            if (fields.Length == 1)
            {
                field = (BclField)fields.GetValue(0)!;
            }
            else if (fields.Length > 1)
            {
                var value = get ? EmptyFieldBindingValue : args![0];
                var selected = invocation.Binder == null ? BindDefaultField(vm, flags, fields, value) :
                    CallBinder(vm, invocation.Binder, "BindToField", [(int)flags, fields, value, invocation.Culture]);
                field = (BclField?)selected;
            }
            if (field == null)
            {
                const BindingFlags nonFieldOperations = (BindingFlags)0x00fff300;
                if ((flags & nonFieldOperations) != 0)
                {
                    return false;
                }
                throw new MissingFieldException(type.FullName, query.Name);
            }

            var scope = GenericContext.For(field.DeclaringType);
            int count = args?.Length ?? 0;
            var fieldType = vm.ResolveType(field.Metadata.FieldType, scope);
            int indices = get ? count : count - 1;
            if (indices > 0 && (fieldType is ArrayType || CapabilityType(fieldType, "System.Array")))
            {
                CheckLength(indices);
                var coordinates = new int[indices];
                for (int i = 0; i < indices; i++)
                {
                    vm.Tick();
                    try
                    {
                        coordinates[i] = ((IConvertible)args![i]!).ToInt32(null);
                    }
                    catch (InvalidCastException error)
                    {
                        throw new ArgumentException("A field array index must be convertible to Int32.", error);
                    }
                }
                var array = ReadReflectedField(vm, field, scope, receiver);
                var operation = new MethodReference(get ? "GetValue" : "SetValue", site.Module.TypeSystem.Object,
                    new TypeReference("System", "Array", site.Module, site.Module.TypeSystem.CoreLibrary)) { HasThis = true };
                if (array == null)
                {
                    throw new NullReferenceException();
                }
                if (!TryArrayShape(vm, operation, array, get ? [coordinates] : [args![^1], coordinates], out result))
                {
                    throw new InvalidCastException("The field value is not an array.");
                }
                return true;
            }
            if (count != (get ? 0 : 1))
            {
                throw new ArgumentException("Incorrect argument count for the field operation.", "bindingFlags");
            }
            if (get)
            {
                result = ReadReflectedField(vm, field, scope, receiver);
            }
            else
            {
                WriteReflectedField(vm, field, scope, receiver, args![0], invocation);
            }
            return true;
        }

        private static Array InvocationCandidates(ManagedVm vm, MethodReference site, TypeReference type,
            TypeDefinition definition, MemberLookup query, string operation, string element)
        {
            var elementType = new TypeReference("System.Reflection", element, site.Module, site.Module.TypeSystem.CoreLibrary);
            var lookup = new MethodReference(operation, new ArrayType(elementType), site.DeclaringType) { HasThis = true };
            FindMember(vm, lookup, type, definition, [], out var result, namedQuery: query);
            return (Array)result!;
        }

        private static Array InvocationArray(ManagedVm vm, MethodReference site, string kind, IReadOnlyList<BclMethod> candidates)
        {
            var element = new TypeReference("System.Reflection", kind, site.Module, site.Module.TypeSystem.CoreLibrary);
            var array = vm.NewArray(element, GenericContext.Empty, candidates.Count);
            for (int i = 0; i < candidates.Count; ++i)
            {
                vm.Tick();
                array.SetValue(candidates[i], i);
            }
            return array;
        }

        private static bool IsInvocationArity(MethodDefinition method, BindingFlags flags, int count)
        {
            var parameters = method.Parameters;
            if (count == parameters.Count)
            {
                return true;
            }
            if ((flags & (MethodInvocation | BindingFlags.CreateInstance)) == 0)
            {
                return false;
            }
            if (count > parameters.Count && ((int)method.CallingConvention & 0xf) == (int)MethodCallingConvention.VarArg)
            {
                return true;
            }
            if (count < parameters.Count && flags.HasFlag(BindingFlags.OptionalParamBinding) && parameters[count].IsOptional)
            {
                return true;
            }
            return parameters.Count != 0 && count >= parameters.Count - 1 &&
                parameters[^1].ParameterType is ArrayType &&
                parameters[^1].CustomAttributes.Any(a => CapabilityType(a.AttributeType, "System.ParamArrayAttribute"));
        }

        private static object? BindInvocation(ManagedVm vm, ReflectedInvocation invocation, Array candidates,
            ref object?[]? values, Array? modifiers, string[]? names, out object? state)
        {
            var supplied = values!;
            if (invocation.Binder == null)
            {
                var result = BindDefaultMethod(vm, invocation.Flags, candidates, ref supplied, names, out state);
                values = supplied;
                return result;
            }

            object? bindingState = null;
            object?[]? suppliedValues = values;
            // InvokeMember and Activator handle exceptions from this callback before guest filters see them.
            using var boundary = new IlMachine.ExceptionBoundary();
            var selected = CallBinder(vm, invocation.Binder, "BindToMethod",
                [(int)invocation.Flags, candidates, new VmReference(() => suppliedValues, value => suppliedValues = (object?[]?)value),
                    modifiers, invocation.Culture, names, new VmReference(() => bindingState, value => bindingState = value)]);
            values = suppliedValues;
            state = bindingState;
            return selected;
        }

        private static bool IsMissingBindingMethod(ManagedVm vm, MethodReference site, Exception error) =>
            error is MissingMethodException || error is GuestException { Value: GuestObject guest } &&
            vm.IsGuestAssignable(guest.Type, new TypeReference("System", "MissingMethodException", site.Module, site.Module.TypeSystem.CoreLibrary));

        private static void ReorderInvocation(ManagedVm vm, ReflectedInvocation invocation, ref object?[]? values, object? state)
        {
            if (state == null)
            {
                return;
            }
            if (invocation.Binder == null)
            {
                var supplied = values!;
                ReorderDefaultArguments(vm, ref supplied, state);
                values = supplied;
                return;
            }

            var reordered = values;
            CallBinder(vm, invocation.Binder, "ReorderArgumentArray",
                [new VmReference(() => reordered, value => reordered = (object?[]?)value), state]);
            values = reordered;
        }
    }
}
