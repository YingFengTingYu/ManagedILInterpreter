using System.Runtime.CompilerServices;
using Mono.Cecil;
using Mono.Cecil.Cil;
using CallingConventions = System.Reflection.CallingConventions;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private sealed record EmitParameter(TypeReference Type, BclParameter Parameter) : IFrameworkValue;

        private static TypeReference? EmitMemberType(object target) => target switch
        {
            BclMethod method => method.EmitType,
            BclField field => field.EmitType,
            BclProperty property => property.EmitType,
            _ => null
        };

        private static bool TryEmitMembers(ManagedVm vm, MethodReference site, object? target, object?[] args, out object? result)
        {
            result = null;
            if (site.DeclaringType.Namespace != EmitNamespace || site.Parameters.Count != args.Length)
            {
                return false;
            }

            string owner = site.DeclaringType.Name;
            if (!site.HasThis) return owner == "TypeBuilder" && TryMapEmitMember(site, args, out result);

            if (owner == "TypeBuilder" && target is BclType { EmitType: not null })
            {
                return TryDefineEmitMember(vm, site, target, args, out result);
            }

            if (owner is "MethodBuilder" or "ConstructorBuilder" && target is BclMethod { EmitType: { } methodType } method &&
                methodType.Name == owner)
            {
                return TryUpdateEmitMethod(vm, site, method, args, out result);
            }

            if (owner == "ParameterBuilder" && target is EmitParameter parameter)
            {
                return TryUpdateEmitParameter(vm, site, parameter.Parameter, args, out result);
            }

            if (owner == "GenericTypeParameterBuilder" && target is BclType { EmitType: not null, Metadata: GenericParameter generic })
            {
                return TryUpdateEmitGenericParameter(vm, site, generic, args);
            }

            if (owner == "FieldBuilder" && target is BclField { EmitType: not null } field)
            {
                var definition = field.Metadata;
                switch (site.Name)
                {
                    case "SetConstant" when args.Length == 1:
                        EnsureEmitTypeOpen(definition.DeclaringType);
                        SetEmitConstant(vm, definition, definition.FieldType, args[0]);
                        return true;
                    case "SetOffset" when args is [int offset]:
                        EnsureEmitTypeOpen(definition.DeclaringType);
                        ArgumentOutOfRangeException.ThrowIfNegative(offset);
                        definition.Offset = offset;
                        return true;
                    case "SetCustomAttribute" when args.Length == 1:
                        EnsureEmitTypeOpen(definition.DeclaringType);
                        AddEmitCustomAttribute(vm, definition.Module, definition, args[0]);
                        return true;
                }
            }

            return owner == "PropertyBuilder" && target is BclProperty { EmitType: not null } property &&
                TryUpdateEmitProperty(vm, site, property, args);
        }

        private static bool IsEmitMemberGetter(MethodReference site) => site.HasThis && !site.ExplicitThis &&
            site.CallingConvention == MethodCallingConvention.Default && site is not MethodSpecification && !site.HasGenericParameters &&
            CapabilityType(site.DeclaringType, EmitNamespace + "." + site.DeclaringType.Name,
                site.DeclaringType.Name == "ParameterBuilder" ? "System.Reflection.Emit.ILGeneration" : "System.Reflection.Emit") &&
            CapabilityType(site.ReturnType, site.ReturnType.FullName) &&
            site.Parameters.Count == 0 && (site.DeclaringType.Name, site.Name, site.ReturnType.FullName) is
            ("MethodBuilder" or "ConstructorBuilder", "get_InitLocals", "System.Boolean") or
            ("ParameterBuilder", "get_Name", "System.String") or
            ("ParameterBuilder", "get_Attributes" or "get_Position", "System.Int32") or
            ("ParameterBuilder", "get_IsIn" or "get_IsOut" or "get_IsOptional", "System.Boolean");

        internal static bool IsSupportedEmitMemberGetter(MethodReference site) =>
            site.DeclaringType.Namespace == EmitNamespace && IsEmitMemberGetter(site);

        private static bool TryDefineEmitMember(ManagedVm vm, MethodReference site, object? target, object?[] args, out object? result)
        {
            result = null;
            switch (site.Name)
            {
                case "DefineGenericParameters" when args.Length == 1:
                    result = DefineEmitGenericParameters(vm, site, EditableEmitType(target), args[0]);
                    return true;
                case "MakeGenericType" when target is BclType { Metadata: TypeDefinition definition } builder:
                    return ReflectGenericType(vm, site, builder, definition, args, out result);
                case "DefineMethod" when args.Length is 2 or 3 or 4 or 5 or 9:
                    result = DefineEmitMethod(vm, site, EditableEmitType(target), args);
                    return true;
                case "DefineConstructor" when args.Length is 3 or 5:
                    result = DefineEmitConstructor(vm, site, EditableEmitType(target), args);
                    return true;
                case "DefineDefaultConstructor" when args.Length == 1:
                {
                    var type = EditableEmitType(target);
                    var method = DefineEmitDefaultConstructor(vm, type, (MethodAttributes)EmitInt(args[0]));
                    result = new BclMethod(method, type, type) { EmitType = site.ReturnType };
                    return true;
                }
                case "DefineTypeInitializer" when args.Length == 0:
                {
                    var type = EditableEmitType(target);
                    var method = AddEmitMethod(vm, type, ".cctor",
                        MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
                        CallingConventions.Standard, type.Module.TypeSystem.Void, []);
                    result = new BclMethod(method, type, type) { EmitType = site.ReturnType };
                    return true;
                }
                case "DefineField" when args.Length is 3 or 5:
                {
                    var type = EditableEmitType(target);
                    var fieldType = EmitSignatureType(args[1], "type", allowVoid: false);
                    if (args.Length == 5) fieldType = EmitCustomModifiers(vm, fieldType, args[2], args[3]);
                    CheckLength(type.Fields.Count + 1);
                    var field = new FieldDefinition(EmitMemberName(args[0], "fieldName"),
                        (FieldAttributes)EmitInt(args[^1]), fieldType) { DeclaringType = type };
                    vm.Assemblies.AllocateEmitToken(field);
                    type.Fields.Add(field);
                    result = new BclField(field, type, type) { EmitType = site.ReturnType };
                    return true;
                }
                case "DefineProperty" when args.Length is 4 or 5 or 8 or 9:
                    result = DefineEmitProperty(vm, site, EditableEmitType(target), args);
                    return true;
                case "SetParent" when args.Length == 1:
                {
                    var type = EditableEmitType(target);
                    var parent = args[0] == null ? null : EmitSignatureType(args[0], "parent", allowVoid: false);
                    if (type.IsInterface && parent != null || parent != null &&
                        (vm.FindGuestType(parent) ?? FrameworkTypeDefinition(parent))?.IsInterface == true)
                        throw new ArgumentException("Invalid base type.", "parent");
                    type.BaseType = parent ?? (type.IsInterface ? null : type.Module.TypeSystem.Object);
                    return true;
                }
                case "AddInterfaceImplementation" when args.Length == 1:
                {
                    var type = EditableEmitType(target);
                    var contract = EmitSignatureType(args[0], "interfaceType", allowVoid: false);
                    if ((vm.FindGuestType(contract) ?? FrameworkTypeDefinition(contract))?.IsInterface != true)
                        throw new ArgumentException("The specified type is not an interface.", "interfaceType");
                    if (!type.Interfaces.Any(i => Matches(i.InterfaceType, contract)))
                    {
                        CheckLength(type.Interfaces.Count + 1);
                        type.Interfaces.Add(new InterfaceImplementation(contract));
                    }
                    return true;
                }
                case "DefineMethodOverride" when args.Length == 2:
                {
                    var type = EditableEmitType(target);
                    var body = EmitAccessor(args[0], type, "methodInfoBody");
                    ArgumentNullException.ThrowIfNull(args[1], "methodInfoDeclaration");
                    if (args[1] is not BclMethod { Metadata.IsVirtual: true } declaration)
                        throw new ArgumentException("The declaration must be a virtual method.", "methodInfoDeclaration");
                    CheckLength(body.Overrides.Count + 1);
                    body.Overrides.Add(MemberSite(declaration.Metadata, declaration.DeclaringType));
                    return true;
                }
                case "SetCustomAttribute" when args.Length == 1:
                {
                    var type = EditableEmitType(target);
                    AddEmitCustomAttribute(vm, type.Module, type, args[0]);
                    return true;
                }
                default:
                    return false;
            }
        }

        private static BclMethod DefineEmitMethod(ManagedVm vm, MethodReference site, TypeDefinition type, object?[] args)
        {
            string name = EmitMemberName(args[0], "name");
            var attributes = (MethodAttributes)EmitInt(args[1]);
            bool hasCallingConvention = args.Length is 3 or 5 or 9;
            var convention = hasCallingConvention ? (CallingConventions)EmitInt(args[2]) : CallingConventions.Standard;
            int signature = hasCallingConvention ? 3 : 2;
            var returnType = args.Length > signature && args[signature] != null
                ? EmitSignatureType(args[signature], "returnType", allowVoid: true) : type.Module.TypeSystem.Void;
            int parameterPosition = signature + 1;
            if (args.Length == 9)
            {
                returnType = EmitCustomModifiers(vm, returnType, args[4], args[5]);
                parameterPosition = 6;
            }
            var parameters = args.Length > parameterPosition
                ? EmitParameterTypes(vm, args[parameterPosition], args.Length == 9 ? args[7] : null, args.Length == 9 ? args[8] : null)
                : [];
            var method = AddEmitMethod(vm, type, name, attributes, convention, returnType, parameters);
            return new BclMethod(method, type, type) { EmitType = site.ReturnType };
        }

        private static BclMethod DefineEmitConstructor(ManagedVm vm, MethodReference site, TypeDefinition type, object?[] args)
        {
            var attributes = (MethodAttributes)EmitInt(args[0]) | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName;
            var convention = (CallingConventions)EmitInt(args[1]);
            var parameters = EmitParameterTypes(vm, args[2], args.Length == 5 ? args[3] : null, args.Length == 5 ? args[4] : null);
            if (type.IsInterface && !attributes.HasFlag(MethodAttributes.Static))
                throw new InvalidOperationException("An interface cannot define an instance constructor.");
            var method = AddEmitMethod(vm, type, attributes.HasFlag(MethodAttributes.Static) ? ".cctor" : ".ctor",
                attributes, convention, type.Module.TypeSystem.Void, parameters);
            return new BclMethod(method, type, type) { EmitType = site.ReturnType };
        }

        private static MethodDefinition AddEmitMethod(ManagedVm vm, TypeDefinition type, string name, MethodAttributes attributes,
            CallingConventions convention, TypeReference returnType, TypeReference[] parameters)
        {
            const CallingConventions supported = CallingConventions.Any | CallingConventions.HasThis | CallingConventions.ExplicitThis;
            if ((convention & ~supported) != 0 || (convention & CallingConventions.Any) == CallingConventions.Any ||
                convention.HasFlag(CallingConventions.ExplicitThis))
                throw new ArgumentException("Unsupported calling convention.", "callingConvention");
            if ((attributes & (MethodAttributes.PInvokeImpl | MethodAttributes.UnmanagedExport)) != 0)
                throw new NotSupportedException("Emitted methods cannot bind platform imports or exports.");
            CheckLength(type.Methods.Count + 1);
            var method = new MethodDefinition(name, attributes, returnType)
            {
                CallingConvention = convention.HasFlag(CallingConventions.VarArgs) ? MethodCallingConvention.VarArg : MethodCallingConvention.Default,
                HasThis = !attributes.HasFlag(MethodAttributes.Static),
                DeclaringType = type
            };
            if (method.HasBody) method.Body.InitLocals = true;
            AddEmitParameters(method, parameters);
            vm.Assemblies.AllocateEmitToken(method);
            type.Methods.Add(method);
            return method;
        }

        private static void AddEmitParameters(MethodDefinition method, TypeReference[] parameters)
        {
            foreach (var parameter in parameters) method.Parameters.Add(new ParameterDefinition(parameter));
        }

        private static MethodDefinition DefineEmitDefaultConstructor(ManagedVm vm, TypeDefinition type, MethodAttributes attributes)
        {
            if (type.IsInterface || type.IsValueType || (attributes & MethodAttributes.Static) != 0)
                throw new InvalidOperationException("This type cannot define a default constructor.");
            var parent = type.BaseType ?? throw new InvalidOperationException("The type has no base class.");
            var definition = vm.FindGuestType(parent) ?? FrameworkTypeDefinition(parent) ??
                throw new NotSupportedException($"Base type metadata is unavailable for '{parent.FullName}'.");
            var parentConstructor = definition.Methods.FirstOrDefault(candidate => candidate.IsConstructor &&
                !candidate.IsStatic && candidate.Parameters.Count == 0 && (candidate.IsPublic || candidate.IsFamily ||
                    candidate.IsFamilyOrAssembly || (candidate.IsAssembly || candidate.IsFamilyAndAssembly) && definition.Module == type.Module)) ??
                throw new NotSupportedException("The base class has no accessible parameterless constructor.");
            var method = AddEmitMethod(vm, type, ".ctor", attributes | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName | MethodAttributes.HideBySig,
                CallingConventions.Standard, type.Module.TypeSystem.Void, []);
            var instructions = method.Body.Instructions;
            instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
            instructions.Add(Instruction.Create(OpCodes.Call, MemberSite(parentConstructor, parent)));
            instructions.Add(Instruction.Create(OpCodes.Ret));
            instructions[1].Offset = 1;
            instructions[2].Offset = 6;
            return method;
        }

        private static BclProperty DefineEmitProperty(ManagedVm vm, MethodReference site, TypeDefinition type, object?[] args)
        {
            int signature = args.Length is 5 or 9 ? 3 : 2;
            var propertyType = EmitSignatureType(args[signature], "returnType", allowVoid: false);
            bool modifiers = args.Length is 8 or 9;
            if (modifiers) propertyType = EmitCustomModifiers(vm, propertyType, args[signature + 1], args[signature + 2]);
            var indexTypes = modifiers
                ? EmitParameterTypes(vm, args[signature + 3], args[signature + 4], args[signature + 5])
                : EmitParameterTypes(vm, args[signature + 1]);
            CheckLength(type.Properties.Count + 1);
            var property = new PropertyDefinition(EmitMemberName(args[0], "name"), (PropertyAttributes)EmitInt(args[1]), propertyType)
            {
                DeclaringType = type
            };
            vm.Assemblies.AllocateEmitToken(property);
            type.Properties.Add(property);
            return new BclProperty(property, type, type) { EmitType = site.ReturnType, EmitIndexTypes = indexTypes };
        }

        private static bool TryUpdateEmitProperty(ManagedVm vm, MethodReference site, BclProperty property, object?[] args)
        {
            var definition = property.Metadata;
            switch (site.Name)
            {
                case "SetGetMethod" or "SetSetMethod" when args.Length == 1:
                {
                    EnsureEmitTypeOpen(definition.DeclaringType);
                    bool isGetter = site.Name == "SetGetMethod";
                    var accessor = EmitAccessor(args[0], definition.DeclaringType, "mdBuilder");
                    var indexTypes = property.EmitIndexTypes!;
                    if (accessor.Parameters.Count != indexTypes.Length + (isGetter ? 0 : 1) ||
                        !indexTypes.Zip(accessor.Parameters).All(pair => Matches(pair.First, pair.Second.ParameterType)) ||
                        (isGetter ? !Matches(accessor.ReturnType, definition.PropertyType) :
                            accessor.ReturnType.MetadataType != MetadataType.Void ||
                            !Matches(accessor.Parameters[^1].ParameterType, definition.PropertyType)))
                        throw new ArgumentException("The accessor does not match the property signature.", "mdBuilder");
                    var other = isGetter ? definition.SetMethod : definition.GetMethod;
                    if (other != null && other.IsStatic != accessor.IsStatic)
                        throw new ArgumentException("Property accessors must agree on static binding.", "mdBuilder");
                    definition.HasThis = accessor.HasThis;
                    if (isGetter) definition.GetMethod = accessor;
                    else definition.SetMethod = accessor;
                    return true;
                }
                case "AddOtherMethod" when args.Length == 1:
                    EnsureEmitTypeOpen(definition.DeclaringType);
                    CheckLength(definition.OtherMethods.Count + 1);
                    definition.OtherMethods.Add(EmitAccessor(args[0], definition.DeclaringType, "mdBuilder"));
                    return true;
                case "SetConstant" when args.Length == 1:
                    EnsureEmitTypeOpen(definition.DeclaringType);
                    SetEmitConstant(vm, definition, definition.PropertyType, args[0]);
                    return true;
                case "SetCustomAttribute" when args.Length == 1:
                    EnsureEmitTypeOpen(definition.DeclaringType);
                    AddEmitCustomAttribute(vm, definition.Module, definition, args[0]);
                    return true;
                default:
                    return false;
            }
        }

        private static MethodDefinition EmitAccessor(object? value, TypeDefinition type, string argumentName)
        {
            ArgumentNullException.ThrowIfNull(value, argumentName);
            if (value is not BclMethod { EmitType.Name: "MethodBuilder" } method || method.Metadata.DeclaringType != type)
                throw new ArgumentException("The method must be defined by this type builder.", argumentName);
            return method.Metadata;
        }

        private static bool TryUpdateEmitMethod(ManagedVm vm, MethodReference site, BclMethod method, object?[] args, out object? result)
        {
            var definition = method.Metadata;
            result = null;
            switch (site.Name)
            {
                case "DefineGenericParameters" when args.Length == 1 && !definition.IsConstructor:
                    EnsureEmitTypeOpen(definition.DeclaringType);
                    if (EmitGenerators.TryGetValue(definition, out _))
                        throw new InvalidOperationException("The method signature is already in use.");
                    result = DefineEmitGenericParameters(vm, site, definition, args[0]);
                    return true;
                case "GetILGenerator" when args.Length is 0 or 1:
                    EnsureEmitTypeOpen(definition.DeclaringType);
                    if (!definition.HasBody || !definition.IsIL || definition.Body.Instructions.Count != 0 && !EmitGenerators.TryGetValue(definition, out _))
                        throw new InvalidOperationException("This method cannot accept an IL generator.");
                    result = EmitGenerators.GetValue(definition, m => new EmitIL(site.ReturnType, m));
                    return true;
                case "get_InitLocals" when args.Length == 0:
                    result = definition.Body?.InitLocals ?? true;
                    return true;
                case "set_InitLocals" when args is [bool initialize]:
                    EnsureEmitTypeOpen(definition.DeclaringType);
                    if (definition.Body is not { } body) throw new InvalidOperationException("The method has no IL body.");
                    body.InitLocals = initialize;
                    return true;
                case "DefineParameter" when args.Length == 3:
                {
                    EnsureEmitTypeOpen(definition.DeclaringType);
                    int position = EmitInt(args[0]);
                    if ((uint)position > definition.Parameters.Count) throw new ArgumentOutOfRangeException("position");
                    var parameter = new BclParameter(method, position - 1);
                    var attributes = (ParameterAttributes)EmitInt(args[1]);
                    var name = (string?)args[2];
                    if (parameter.Parameter is { } input)
                    {
                        input.Attributes = attributes;
                        input.Name = name;
                    }
                    else
                    {
                        definition.MethodReturnType.Attributes = attributes;
                        definition.MethodReturnType.Name = name;
                    }
                    var provider = (IMetadataTokenProvider)parameter.Provider;
                    if (provider.MetadataToken.RID == 0) vm.Assemblies.AllocateEmitToken(provider);
                    result = new EmitParameter(site.ReturnType, parameter);
                    return true;
                }
                case "SetImplementationFlags" when args.Length == 1:
                {
                    EnsureEmitTypeOpen(definition.DeclaringType);
                    var flags = (MethodImplAttributes)EmitInt(args[0]);
                    var codeType = flags & MethodImplAttributes.CodeTypeMask;
                    bool delegateRuntime = codeType == MethodImplAttributes.Runtime &&
                        definition.DeclaringType.BaseType is { } parent && CapabilityType(parent, "System.MulticastDelegate") &&
                        definition.Name is ".ctor" or "Invoke" && !definition.IsStatic && !EmitGenerators.TryGetValue(definition, out _);
                    if ((flags & (MethodImplAttributes.Unmanaged | MethodImplAttributes.ForwardRef | MethodImplAttributes.InternalCall)) != 0 ||
                        codeType != MethodImplAttributes.IL && !delegateRuntime)
                        throw new NotSupportedException("Only managed IL and delegate runtime methods can be emitted.");
                    definition.ImplAttributes = flags;
                    return true;
                }
                case "SetCustomAttribute" when args.Length == 1:
                    EnsureEmitTypeOpen(definition.DeclaringType);
                    AddEmitCustomAttribute(vm, definition.Module, definition, args[0]);
                    return true;
                case "SetReturnType" or "SetParameters" or "SetSignature" when !definition.IsConstructor:
                    SetEmitMethodSignature(vm, site.Name, definition, args);
                    return true;
                default:
                    return false;
            }
        }

        private static void SetEmitMethodSignature(ManagedVm vm, string operation, MethodDefinition method, object?[] args)
        {
            EnsureEmitTypeOpen(method.DeclaringType);
            if (EmitGenerators.TryGetValue(method, out _) || method.HasBody && method.Body.Instructions.Count != 0 ||
                method.Parameters.Any(p => p.MetadataToken.RID != 0) || method.MethodReturnType.MetadataToken.RID != 0)
                throw new InvalidOperationException("The method signature is already in use.");

            var returnType = method.ReturnType;
            var bindings = new GenericContext([], method.GenericParameters.Cast<TypeReference>().ToArray());
            if (operation != "SetParameters")
            {
                returnType = args[0] == null ? method.Module.TypeSystem.Void : EmitSignatureType(args[0], "returnType", allowVoid: true);
                if (operation == "SetSignature") returnType = EmitCustomModifiers(vm, returnType, args[1], args[2]);
                if (method.HasGenericParameters) returnType = RebindEmitSignature(vm, returnType, bindings);
            }
            if (operation != "SetReturnType")
            {
                var parameters = operation == "SetSignature" ? EmitParameterTypes(vm, args[3], args[4], args[5]) : EmitParameterTypes(vm, args[0]);
                if (method.HasGenericParameters)
                {
                    for (int i = 0; i < parameters.Length; ++i) parameters[i] = RebindEmitSignature(vm, parameters[i], bindings);
                }
                method.Parameters.Clear();
                AddEmitParameters(method, parameters);
            }
            method.ReturnType = returnType;
        }

        private static bool TryUpdateEmitParameter(ManagedVm vm, MethodReference site, BclParameter parameter,
            object?[] args, out object? result)
        {
            var method = parameter.Method.Metadata;
            var attributes = parameter.Parameter?.Attributes ?? method.MethodReturnType.Attributes;
            result = null;
            switch (site.Name)
            {
                case "get_Name": result = parameter.Parameter is { } input ? input.Name : method.MethodReturnType.Name; return true;
                case "get_Position": result = parameter.Position + 1; return true;
                case "get_Attributes": result = (int)attributes; return true;
                case "get_IsIn": result = attributes.HasFlag(ParameterAttributes.In); return true;
                case "get_IsOut": result = attributes.HasFlag(ParameterAttributes.Out); return true;
                case "get_IsOptional": result = attributes.HasFlag(ParameterAttributes.Optional); return true;
                case "SetConstant" when args.Length == 1:
                    EnsureEmitTypeOpen(method.DeclaringType);
                    SetEmitConstant(vm, (IConstantProvider)parameter.Provider, parameter.Parameter?.ParameterType ?? method.ReturnType, args[0]);
                    return true;
                case "SetCustomAttribute" when args.Length == 1:
                    EnsureEmitTypeOpen(method.DeclaringType);
                    AddEmitCustomAttribute(vm, method.Module, parameter.Provider, args[0]);
                    return true;
                default:
                    return false;
            }
        }

        private static readonly ConditionalWeakTable<MethodDefinition, EmitIL> EmitGenerators = new();

        private static void FinishEmitMembers(ManagedVm vm, TypeDefinition type)
        {
            if (!type.IsInterface && !type.IsValueType && !(type.IsSealed && type.IsAbstract) &&
                !type.Methods.Any(method => method.IsConstructor && !method.IsStatic))
            {
                DefineEmitDefaultConstructor(vm, type, MethodAttributes.Public);
            }

            foreach (var method in type.Methods)
            {
                vm.Tick();
                if (EmitGenerators.TryGetValue(method, out var generator)) generator.Finish();
                if (method.IsAbstract && !type.IsAbstract)
                    throw new TypeLoadException($"Non-abstract type '{type.FullName}' declares abstract method '{method.Name}'.");
                if (method.HasBody && method.Body.Instructions.Count == 0)
                    throw new InvalidOperationException($"Method '{method.FullName}' has no body.");
            }
        }

        private static int EmitInt(object? value) => value is GuestEnum enumeration ? (int)enumeration.Value : (int)value!;

        private static string EmitMemberName(object? value, string argumentName)
        {
            ArgumentNullException.ThrowIfNull(value, argumentName);
            var name = (string)value;
            if (name.Length == 0 || name.Contains('\0')) throw new ArgumentException("Invalid member name.", argumentName);
            CheckLength(name.Length);
            return name;
        }

        private static TypeReference EmitSignatureType(object? value, string argumentName, bool allowVoid)
        {
            ArgumentNullException.ThrowIfNull(value, argumentName);
            if (value is not BclType { Signature: null } type || !allowVoid && type.Metadata.MetadataType == MetadataType.Void)
                throw new ArgumentException("Invalid signature type.", argumentName);
            return type.Metadata;
        }

        private static TypeReference[] EmitParameterTypes(ManagedVm vm, object? value, object? required = null, object? optional = null)
        {
            var types = (Array?)value;
            var requiredModifiers = (Array?)required;
            var optionalModifiers = (Array?)optional;
            int count = types?.Length ?? 0;
            if (requiredModifiers != null && requiredModifiers.Length != count || optionalModifiers != null && optionalModifiers.Length != count)
                throw new ArgumentException("Custom modifier array length does not match the parameter count.");
            CheckLength(count);
            var result = new TypeReference[count];
            for (int i = 0; i < count; i++)
            {
                vm.Tick();
                var type = EmitSignatureType(types!.GetValue(i), "parameterTypes", allowVoid: false);
                result[i] = EmitCustomModifiers(vm, type, requiredModifiers?.GetValue(i), optionalModifiers?.GetValue(i));
            }
            return result;
        }

        private static TypeReference EmitCustomModifiers(ManagedVm vm, TypeReference type, object? required, object? optional)
        {
            if (required is Array requiredModifiers)
            {
                for (int i = requiredModifiers.Length - 1; i >= 0; i--)
                {
                    vm.Tick();
                    type = new RequiredModifierType(EmitSignatureType(requiredModifiers.GetValue(i), "requiredCustomModifiers", false), type);
                }
            }
            if (optional is Array optionalModifiers)
            {
                for (int i = optionalModifiers.Length - 1; i >= 0; i--)
                {
                    vm.Tick();
                    type = new OptionalModifierType(EmitSignatureType(optionalModifiers.GetValue(i), "optionalCustomModifiers", false), type);
                }
            }
            return type;
        }

        private static void SetEmitConstant(ManagedVm vm, IConstantProvider provider, TypeReference type, object? value)
        {
            if (value is GuestEnum item)
            {
                if (!Matches(item.Type, type)) throw new ArgumentException("Constant does not match the declared type.", "defaultValue");
                value = item.Value;
            }
            else if (value != null && !vm.IsInstance(value, type, GenericContext.Empty) &&
                !((vm.FindGuestType(type) ?? FrameworkTypeDefinition(type)) is { IsEnum: true } enumeration &&
                    vm.IsInstance(value, enumeration.Fields.Single(field => field.Name == "value__").FieldType, GenericContext.Empty)))
            {
                throw new ArgumentException("Constant does not match the declared type.", "defaultValue");
            }

            if (value is not (null or bool or char or byte or sbyte or short or ushort or int or uint or long or ulong or float or double or string))
                throw new ArgumentException("Unsupported metadata constant.", "defaultValue");
            provider.Constant = value;
            switch (provider)
            {
                case ParameterDefinition parameter: parameter.HasDefault = true; break;
                case MethodReturnType returnType: returnType.HasDefault = true; break;
                case FieldDefinition field: field.HasDefault = true; break;
                case PropertyDefinition property: property.HasDefault = true; break;
            }
        }

        private static void AddEmitCustomAttribute(ManagedVm vm, ModuleDefinition module, ICustomAttributeProvider provider, object? builder)
        {
            ArgumentNullException.ThrowIfNull(builder, "customBuilder");
            if (builder is not AttributeBuilderData attribute) throw new ArgumentException("Invalid attribute builder.", "customBuilder");
            var constructor = attribute.Constructor;
            var metadata = new CustomAttribute(MemberSite(constructor.Metadata, constructor.DeclaringType));
            var scope = GenericContext.For(constructor.DeclaringType);
            for (int i = 0; i < attribute.Arguments.Length; i++)
            {
                vm.Tick();
                var type = vm.ResolveType(constructor.Metadata.Parameters[i].ParameterType, scope);
                metadata.ConstructorArguments.Add(EmitAttributeArgument(vm, module, type, attribute.Arguments[i]));
            }
            CheckLength(provider.CustomAttributes.Count + 1);
            provider.CustomAttributes.Add(metadata);
        }

        private static CustomAttributeArgument EmitAttributeArgument(ManagedVm vm, ModuleDefinition module, TypeReference type, object? value)
        {
            if (value is GuestEnum enumeration)
            {
                if (type.MetadataType == MetadataType.Object)
                    value = new CustomAttributeArgument(enumeration.Type, enumeration.Value);
                else value = enumeration.Value;
            }
            else if (value is BclType descriptor)
            {
                value = type.MetadataType == MetadataType.Object
                    ? new CustomAttributeArgument(new TypeReference("System", "Type", module, module.TypeSystem.CoreLibrary), descriptor.Metadata)
                    : descriptor.Metadata;
            }
            else if (value is Array array && type is ArrayType { IsVector: true } arrayType)
            {
                CheckLength(array.Length);
                var items = new CustomAttributeArgument[array.Length];
                for (int i = 0; i < items.Length; i++)
                {
                    vm.Tick();
                    items[i] = EmitAttributeArgument(vm, module, arrayType.ElementType, array.GetValue(i));
                }
                value = items;
            }
            else if (type.MetadataType == MetadataType.Object && value != null)
            {
                var actual = RuntimeTypeOf(vm, module, value);
                if (actual == null || actual.MetadataType == MetadataType.Object || !IsAttributeArgumentType(vm, actual))
                    throw new ArgumentException("Unsupported boxed custom attribute value.", "constructorArgs");
                value = EmitAttributeArgument(vm, module, actual, value);
            }
            return new CustomAttributeArgument(type, value);
        }
    }
}
