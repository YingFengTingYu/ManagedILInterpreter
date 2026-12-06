using System.Runtime.CompilerServices;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private sealed class EmitGenericParameter(BclType builder)
        {
            internal readonly BclType Builder = builder;
            internal GenericParameterConstraint? Base;
        }

        private static readonly ConditionalWeakTable<GenericParameter, EmitGenericParameter> emitParameters = new();

        private static Array DefineEmitGenericParameters(ManagedVm vm, MethodReference site, IGenericParameterProvider owner, object? input)
        {
            if (owner.HasGenericParameters) throw new InvalidOperationException("Generic parameters are already defined.");
            ArgumentNullException.ThrowIfNull(input, "names");
            var names = (Array)input;
            if (names.Length == 0 || names.Length > ushort.MaxValue)
                throw new ArgumentException("Invalid number of generic parameters.", "names");

            var element = ((ArrayType)site.ReturnType).ElementType;
            var parameters = new GenericParameter[names.Length];
            for (int i = 0; i < parameters.Length; ++i)
            {
                vm.Tick();
                parameters[i] = new GenericParameter(EmitMemberName(names.GetValue(i), "names"), owner);
            }

            vm.Assemblies.EnsureEmitTokenCapacity(parameters.Length);
            var result = vm.NewArray(element, GenericContext.Empty, parameters.Length);
            for (int i = 0; i < parameters.Length; ++i)
            {
                var parameter = parameters[i];
                owner.GenericParameters.Add(parameter);
                vm.Assemblies.AllocateEmitToken(parameter);
                var descriptor = new BclType(parameter) { EmitType = element };
                emitParameters.Add(parameter, new EmitGenericParameter(descriptor));
                result.SetValue(descriptor, i);
            }

            // DLR copies a source method's signature before declaring the destination parameters.
            // The signature's method variables belong to the new method at the same positions.
            if (owner is MethodDefinition method)
            {
                method.CallingConvention |= MethodCallingConvention.Generic;
                var bindings = new GenericContext([], parameters);
                method.ReturnType = RebindEmitSignature(vm, method.ReturnType, bindings);
                foreach (var parameter in method.Parameters)
                {
                    parameter.ParameterType = RebindEmitSignature(vm, parameter.ParameterType, bindings);
                }
            }

            return result;
        }

        private static TypeReference RebindEmitSignature(ManagedVm vm, TypeReference type, GenericContext bindings) => type switch
        {
            RequiredModifierType required => new RequiredModifierType(required.ModifierType,
                RebindEmitSignature(vm, required.ElementType, bindings)),
            OptionalModifierType optional => new OptionalModifierType(optional.ModifierType,
                RebindEmitSignature(vm, optional.ElementType, bindings)),
            _ when type.ContainsGenericParameter => vm.ResolveType(type, bindings),
            _ => type
        };

        private static BclType? EmitParameterDescriptor(TypeReference type) =>
            type is GenericParameter parameter && emitParameters.TryGetValue(parameter, out var builder) ? builder.Builder : null;

        private static BclType? EmitParameterBaseType(GenericParameter parameter) =>
            emitParameters.TryGetValue(parameter, out var builder) && builder.Base is { ConstraintType: var constraint }
                ? EmitParameterDescriptor(constraint) ?? new BclType(constraint) : null;

        private static bool TryUpdateEmitGenericParameter(ManagedVm vm, MethodReference site, GenericParameter parameter,
            object?[] args)
        {
            if (!emitParameters.TryGetValue(parameter, out var state)) return false;
            var method = parameter.Owner as MethodDefinition;
            var declaring = method?.DeclaringType ?? (TypeDefinition)parameter.Owner;
            var bindings = new GenericContext(declaring.GenericParameters.Cast<TypeReference>().ToArray(),
                method?.GenericParameters.Cast<TypeReference>().ToArray() ?? []);

            switch (site.Name)
            {
                case "SetGenericParameterAttributes" when args.Length == 1:
                    EnsureEmitTypeOpen(declaring);
                    var attributes = (GenericParameterAttributes)EmitInt(args[0]);
                    if ((attributes & ~(GenericParameterAttributes.VarianceMask | GenericParameterAttributes.SpecialConstraintMask)) != 0)
                        throw new NotSupportedException("The mod interpreter does not support the requested generic parameter attributes.");
                    parameter.Attributes = attributes;
                    return true;
                case "SetBaseTypeConstraint" when args.Length == 1:
                    EnsureEmitTypeOpen(declaring);
                    var constraint = args[0] == null ? null : new GenericParameterConstraint(NewConstraint(args[0], "baseTypeConstraint"));
                    if (state.Base != null) parameter.Constraints.Remove(state.Base);
                    state.Base = constraint;
                    if (constraint != null) parameter.Constraints.Add(constraint);
                    return true;
                case "SetInterfaceConstraints" when args.Length == 1:
                    EnsureEmitTypeOpen(declaring);
                    var interfaces = (Array?)args[0];
                    var constraints = new GenericParameterConstraint[interfaces?.Length ?? 0];
                    for (int i = 0; i < constraints.Length; ++i)
                    {
                        vm.Tick();
                        var contract = NewConstraint(interfaces!.GetValue(i), "interfaceConstraints");
                        if ((vm.FindGuestType(contract) ?? FrameworkTypeDefinition(contract))?.IsInterface != true)
                            throw new ArgumentException("Expected an interface constraint.", "interfaceConstraints");
                        constraints[i] = new GenericParameterConstraint(contract);
                    }
                    parameter.Constraints.Clear();
                    foreach (var item in constraints) parameter.Constraints.Add(item);
                    if (state.Base != null) parameter.Constraints.Add(state.Base);
                    return true;
                case "SetCustomAttribute" when args.Length == 1:
                    EnsureEmitTypeOpen(declaring);
                    AddEmitCustomAttribute(vm, declaring.Module, parameter, args[0]);
                    return true;
                default:
                    return false;
            }

            TypeReference NewConstraint(object? value, string argumentName)
            {
                var type = EmitSignatureType(value, argumentName, allowVoid: false);
                if (InvalidGenericArgument(vm, type)) throw new ArgumentException("Invalid generic parameter constraint.", argumentName);
                return RebindEmitSignature(vm, type, bindings);
            }
        }

        private const string EmitInstantiationName = "TypeBuilderInstantiation";

        private static TypeReference EmitProjectionType(ModuleDefinition module, string name) =>
            new TypeReference(EmitNamespace, name, module, module.TypeSystem.CoreLibrary);

        private static BclType EmitGenericProjection(ModuleDefinition module, GenericInstanceType instance, BclType definition) =>
            new(instance) { EmitType = EmitProjectionType(module, EmitInstantiationName), EmitGenericDefinition = definition };

        private static bool HasEmitTypeArgument(object? input) => input is Array array &&
            array.Cast<object?>().Any(argument => argument is BclType { EmitType: not null });

        private static GenericInstanceType EmitOpenInstance(TypeDefinition definition)
        {
            var instance = new GenericInstanceType(definition);
            foreach (var parameter in definition.GenericParameters) instance.GenericArguments.Add(parameter);
            return instance;
        }

        private static TypeReference EmitOperandOwner(TypeReference owner, TypeDefinition caller) =>
            owner == caller && caller.HasGenericParameters ? EmitOpenInstance(caller) : owner;

        internal static void CheckEmitTypeArguments(ManagedVm vm, TypeReference type)
        {
            if (type is not GenericInstanceType instance ||
                (vm.FindGuestType(type) ?? FrameworkTypeDefinition(type)) is not { } definition)
            {
                return;
            }

            var arguments = instance.GenericArguments.ToArray();
            try
            {
                if (arguments.Length != definition.GenericParameters.Count || arguments.Any(t => InvalidGenericArgument(vm, t)))
                    throw new ArgumentException($"Invalid generic arguments for '{definition.FullName}'.");
                ValidateConstraints(vm, definition.GenericParameters, arguments, new GenericContext(arguments, []));
            }
            catch (ArgumentException error)
            {
                throw new TypeLoadException(error.Message);
            }
        }

        internal static void CheckEmitOperandConstraints(ManagedVm vm, MemberReference operand, GenericContext scope)
        {
            var owner = operand as TypeReference ?? operand.DeclaringType;
            CheckEmitTypeArguments(vm, vm.ResolveType(owner, scope));
            if (operand is not GenericInstanceMethod method) return;
            var resolved = vm.MetadataMethod(method, scope) ?? vm.MetadataMethod(method, scope, frameworkMetadata: true);
            if (resolved is not { } target)
            {
                return;
            }

            var arguments = method.GenericArguments.Select(t => vm.ResolveType(t, scope)).ToArray();
            try
            {
                if (arguments.Length != target.Method.GenericParameters.Count || arguments.Any(t => InvalidGenericArgument(vm, t)))
                    throw new ArgumentException($"Invalid generic arguments for '{target.Method.FullName}'.");
                ValidateConstraints(vm, target.Method.GenericParameters, arguments, GenericContext.For(target.Type) with { Methods = arguments });
            }
            catch (ArgumentException error)
            {
                throw new System.Security.VerificationException(error.Message);
            }
        }

        private static bool TryMapEmitMember(MethodReference site, object?[] args, out object? result)
        {
            result = null;
            string? memberName = site.Name switch
            {
                "GetMethod" => "method",
                "GetConstructor" => "constructor",
                "GetField" => "field",
                _ => null
            };
            if (memberName == null || args.Length != 2) return false;

            ArgumentNullException.ThrowIfNull(args[0], "type");
            ArgumentNullException.ThrowIfNull(args[1], memberName);
            if (args[0] is not BclType type || type.EmitType?.Name is not ("TypeBuilder" or EmitInstantiationName))
                throw new ArgumentException("The type must be or contain a type builder.", "type");
            var owner = type.Metadata switch
            {
                GenericInstanceType instance => instance,
                TypeDefinition { HasGenericParameters: true } definition => EmitOpenInstance(definition),
                _ => throw new ArgumentException("A generic type is required.", "type")
            };
            var projectionType = ReferenceEquals(type.Metadata, owner) ? type : EmitGenericProjection(site.Module, owner, type);
            if (site.Name == "GetField" && args[1] is BclField field && MemberOfDefinition(field.DeclaringType))
            {
                result = new BclField(field.Metadata, owner, owner)
                {
                    EmitType = EmitProjectionType(site.Module, "FieldOnTypeBuilderInstantiation"),
                    EmitDeclaringType = projectionType
                };
                return true;
            }
            if (site.Name != "GetField" && args[1] is BclMethod { MethodArguments: null } method &&
                method.Metadata.IsConstructor == (site.Name == "GetConstructor") && MemberOfDefinition(method.DeclaringType))
            {
                string projection = method.Metadata.IsConstructor ? "ConstructorOnTypeBuilderInstantiation" : "MethodOnTypeBuilderInstantiation";
                result = new BclMethod(method.Metadata, owner, owner)
                {
                    EmitType = EmitProjectionType(site.Module, projection),
                    EmitDeclaringType = projectionType
                };
                return true;
            }
            throw new ArgumentException("The member must be declared on the matching generic type definition.", memberName);

            bool MemberOfDefinition(TypeReference declaration) => declaration is not GenericInstanceType && Matches(declaration, owner.ElementType);
        }
    }
}
