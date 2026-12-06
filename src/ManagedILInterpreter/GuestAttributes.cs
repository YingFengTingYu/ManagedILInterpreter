using System.Reflection;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private static bool TryGuestAttributes(ManagedVm vm, MethodReference site, object? target, object?[] args, out object? result)
        {
            result = null;
            var owner = OpenName(site.DeclaringType);
            var name = site.Name;
            if (TryMarshalAsValue(site, target, out result)) return true;
            if (IsLayoutAttributeGetter(site))
            {
                if (target is System.Runtime.InteropServices.StructLayoutAttribute layout) { result = (int)layout.Value; return true; }
                if (target is System.Runtime.InteropServices.FieldOffsetAttribute offset) { result = offset.Value; return true; }
            }
            if (target is AssemblyTextAttribute text && Matches(text.Type, site.DeclaringType)
                && name == "get_" + text.Property && args.Length == 0)
            {
                result = text.Value;
                return true;
            }
            if (target is AssemblyTextAttribute framework && Matches(framework.Type, site.DeclaringType) && site.HasThis &&
                site.FullName == "System.String System.Runtime.Versioning.TargetFrameworkAttribute::get_FrameworkDisplayName()")
            {
                result = framework.FrameworkDisplayName;
                return true;
            }
            if (owner == "System.Attribute" && name == ".ctor" && target is GuestObject instance && args.Length == 0)
            {
                return vm.IsGuestAssignable(instance.Type, site.DeclaringType);
            }

            if (AttributeDataOperation(vm, site, target, args, out result))
            {
                return true;
            }

            if (name is not ("GetCustomAttributes" or "GetCustomAttribute" or "GetCustomAttributesData" or "get_CustomAttributes"
                            or "IsDefined"))
            {
                return false;
            }

            bool extension = owner is "System.Reflection.CustomAttributeExtensions" or "System.Attribute"
                            or "System.Reflection.CustomAttributeData";
            object? provider = extension && args.Length > 0 ? args[0] : target;
            if (provider is CoreLibraryAssembly && CoreLibraryAttributeFilter(site, args) is { } requested &&
                vm.FindGuestType(requested) != null)
            {
                // The platform assembly cannot reference a package-defined attribute.
                var attribute = new TypeReference("System", "Attribute", site.Module, site.Module.TypeSystem.CoreLibrary);
                if (!vm.IsGuestAssignable(requested, attribute))
                {
                    return false;
                }

                result = vm.EmptyArray(requested, GenericContext.Empty);
                return true;
            }

            if (provider is not (BclType or BclMethod or BclField or BclProperty or BclParameter or MappedMethod or GuestEvent or GuestAssembly or GuestModule))
            {
                return false;
            }

            for (int i = 0; i < args.Length; ++i)
            {
                if (site.Parameters[i].ParameterType.FullName == "System.Type" && args[i] == null)
                {
                    throw new ArgumentNullException("attributeType");
                }
            }

            var filter = site is GenericInstanceMethod generic ? generic.GenericArguments[0]
                                : args.OfType<BclType>().Skip(extension && provider is BclType ? 1 : 0).FirstOrDefault()?.Metadata;
            if (provider is BclType imported && site.HasThis && ValidScalarSignature(site) &&
                site.FullName == "System.Boolean System.Reflection.MemberInfo::IsDefined(System.Type,System.Boolean)" &&
                args is [_, false] && filter != null &&
                (CapabilityType(filter, "System.Runtime.InteropServices.CoClassAttribute", "System.Runtime.InteropServices") ||
                 CapabilityType(filter, "System.Runtime.CompilerServices.ExtensionAttribute")) &&
                FrameworkTypeDefinition(imported.Metadata) is { } frameworkType)
            {
                result = frameworkType.CustomAttributes.Any(attribute => Matches(attribute.AttributeType, filter));
                return true;
            }
            if (provider is MappedMethod mapped && mapped.Site.DeclaringType is not ArrayType)
            {
                // Generated array accessors carry no custom attributes. For inherited framework
                // methods only report absence when the requested attribute cannot occur there.
                bool guestAttribute = filter != null && vm.FindGuestType(filter) != null;
                bool callback = filter != null && PackageAssemblies.IsFramework(PackageAssemblies.Scope(filter)) &&
                    mapped.Site.DeclaringType.FullName is "System.Array" or "System.Object" or "System.ValueType" &&
                    filter.FullName is "System.Runtime.Serialization.OnDeserializingAttribute" or
                        "System.Runtime.Serialization.OnDeserializedAttribute" or "System.Runtime.Serialization.OnSerializingAttribute" or
                        "System.Runtime.Serialization.OnSerializedAttribute";
                if (!guestAttribute && !callback)
                {
                    throw new VmFaultException($"Attribute metadata is unavailable for framework member '{mapped.Site.FullName}'.");
                }
            }
            // A framework declaration cannot reference an attribute defined by a mod loaded afterward.
            // For such a filter the empty result is known without exposing host metadata.
            bool converterMetadata = filter != null && CapabilityType(filter, "System.ComponentModel.TypeConverterAttribute", "System.ObjectModel");
            if (!converterMetadata && provider is BclType type && type.Metadata is not (ArrayType or GenericParameter) && vm.FindGuestType(type.Metadata) == null &&
                (filter == null || PackageAssemblies.IsFramework(PackageAssemblies.Scope(filter)) || vm.FindGuestType(filter) == null))
            {
                throw new VmFaultException($"Attribute lookup requires package-local metadata for '{type.Metadata.FullName}' (filter '{filter?.FullName ?? "*"}').");
            }

            bool inherit = args.LastOrDefault() is bool flag ? flag : extension;
            var dataOnly = name is "GetCustomAttributesData" or "get_CustomAttributes" || owner == "System.Reflection.CustomAttributeData";
            if (dataOnly)
            {
                inherit = false;
            }

            var found = new List<CustomAttribute>();
            if (dataOnly && provider is BclType { Metadata: ArrayType array } && filter == null)
            {
                // RuntimeType reports Serializable in array metadata, but neither creates
                // an attribute instance nor returns true from IsDefined for an array type.
                var serializable = new TypeReference("System", "SerializableAttribute", array.Module, array.Module.TypeSystem.CoreLibrary);
                var constructor = new MethodReference(".ctor", array.Module.TypeSystem.Void, serializable) { HasThis = true };
                found.Add(new CustomAttribute(constructor));
            }
            var applied = new HashSet<string>(StringComparer.Ordinal);
            bool inherited = false;
            foreach (var declaration in AttributeSources(vm, provider, inherit, extension, converterMetadata))
            {
                foreach (var attribute in DeclaredAttributes(declaration, !dataOnly || !vm.Profile.LayoutPseudoAttributes, includeMarshalAs: !dataOnly))
                {
                    vm.Tick();
                    if (filter != null && !vm.IsGuestAssignable(attribute.AttributeType, filter))
                    {
                        continue;
                    }

                    var key = ReflectionKey(attribute.AttributeType);
                    if (inherited)
                    {
                        var usage = AttributeUsage(vm, attribute.AttributeType);
                        if (!usage.Inherited || (!usage.Multiple && applied.Contains(key)))
                        {
                            continue;
                        }
                    }
                    if (name == "IsDefined") { result = true; return true; }
                    found.Add(attribute);
                    applied.Add(key);
                }
                inherited = true;
            }
            if (name == "IsDefined") { result = false; return true; }
            if (dataOnly)
            {
                result = new MetadataList(site.ReturnType, found.Select(x => (object?)new BclAttributeData(x)).ToArray());
                return true;
            }
            var layoutAttribute = LayoutAttributeForQuery(vm, provider, filter);
            if (name == "GetCustomAttribute")
            {
                if (found.Count > 1 || found.Count == 1 && layoutAttribute != null)
                {
                    throw new AmbiguousMatchException();
                }

                result = found.Count == 0 ? layoutAttribute : MaterializeAttribute(vm, found[0]); return true;
            }
            var element = filter ?? (site.ReturnType is ArrayType a ? a.ElementType :
                new TypeReference("System", "Attribute", site.Module, site.Module.TypeSystem.CoreLibrary));
            var instances = vm.NewArray(element, GenericContext.Empty, found.Count + (layoutAttribute == null ? 0 : 1));
            for (int i = 0; i < found.Count; ++i)
            {
                instances.SetValue(MaterializeAttribute(vm, found[i]), i);
            }
            if (layoutAttribute != null)
            {
                instances.SetValue(layoutAttribute, found.Count);
            }

            result = instances;
            return true;
        }

        private static TypeReference? CoreLibraryAttributeFilter(MethodReference site, object?[] args)
        {
            if (site.HasThis && ValidScalarSignature(site) &&
                site.FullName == "System.Object[] System.Reflection.Assembly::GetCustomAttributes(System.Type,System.Boolean)")
            {
                return args[0] == null ? throw new ArgumentNullException("attributeType") : (args[0] as BclType)?.Metadata;
            }

            return site.DeclaringType.FullName == "System.Reflection.CustomAttributeExtensions" &&
                site.Name == "GetCustomAttributes" && !site.HasThis && !site.ExplicitThis &&
                site is GenericInstanceMethod { GenericArguments: [var requested] } &&
                site.Parameters is [{ ParameterType: var assembly }] && ReflectionType(assembly, "System.Reflection.Assembly") &&
                IsFrameworkGeneric(site.ReturnType, EnumerableName, requested) ? requested : null;
        }

        private static IEnumerable<Mono.Cecil.ICustomAttributeProvider> AttributeSources(ManagedVm vm, object member,
            bool inherit, bool extension, bool includeFrameworkTypes)
        {
            object? current = member;
            for (int depth = 0; current != null; ++depth)
            {
                if (depth > 256)
                {
                    throw new VmFaultException("Invalid attribute inheritance chain.");
                }

                switch (current)
                {
                    case GuestAssembly assembly: yield return assembly.Definition; yield break;
                    case GuestModule module: yield return module.Definition; yield break;
                    case BclType { Metadata: GenericParameter parameter }: yield return parameter; yield break;
                    case BclType type when (includeFrameworkTypes ? TypeDeclaration(vm, type.Metadata) : vm.FindGuestType(type.Metadata)) is { } d:
                        yield return d;
                        current = d.BaseType == null ? null : new BclType(vm.ResolveType(d.BaseType, GenericContext.For(type.Metadata)));
                        break;
                    case BclMethod m:
                        yield return m.Metadata; current = ParentMethod(vm, m); break;
                    case BclField f:
                        yield return f.Metadata; yield break;
                    case GuestEvent e:
                        yield return e.Definition; yield break;
                    case BclProperty p:
                        yield return p.Metadata;
                        var accessor = p.Getter ?? p.Setter;
                        var parent = extension && accessor != null ? ParentMethod(vm, new BclMethod(accessor, p.DeclaringType, p.ReflectedType)) : null;
                        var property = parent?.Metadata.DeclaringType.Properties.FirstOrDefault(x =>
                            x.GetMethod == parent.Metadata || x.SetMethod == parent.Metadata);
                        current = property != null ? new BclProperty(property, parent!.DeclaringType, parent.ReflectedType) : null;
                        break;
                    case BclParameter p:
                        yield return p.Provider;
                        current = extension && ParentMethod(vm, p.Method) is { } ancestor ? new BclParameter(ancestor, p.Position) : null;
                        break;
                    default: yield break;
                }
                if (!inherit)
                {
                    yield break;
                }
            }
        }

        private static BclMethod? ParentMethod(ManagedVm vm, BclMethod m)
        {
            if (!m.Metadata.IsVirtual || m.Metadata.IsNewSlot)
            {
                return null;
            }

            var type = m.DeclaringType;
            var signature = m.Metadata.Parameters.Select(p => ManagedVm.TypeKey(vm.ResolveType(p.ParameterType, GenericContext.For(type)))).ToArray();
            for (int depth = 0; (vm.FindGuestType(type) ?? FrameworkTypeDefinition(type))?.BaseType is { } parent; ++depth)
            {
                if (depth > 256)
                {
                    throw new VmFaultException("Invalid method ancestry.");
                }

                type = vm.ResolveType(parent, GenericContext.For(type));
                if ((vm.FindGuestType(type) ?? FrameworkTypeDefinition(type)) is not { } definition)
                {
                    break;
                }

                var found = definition.Methods.FirstOrDefault(t => t.IsVirtual && t.Name == m.Metadata.Name
                                    && t.GenericParameters.Count == m.Metadata.GenericParameters.Count && t.Parameters.Select(p =>
                                        ManagedVm.TypeKey(vm.ResolveType(p.ParameterType, GenericContext.For(type)))).SequenceEqual(signature));
                if (found != null)
                {
                    return new BclMethod(found, type, type);
                }
            }
            return null;
        }

        private static (bool Inherited, bool Multiple) AttributeUsage(ManagedVm vm, TypeReference attribute)
        {
            for (int depth = 0; vm.FindGuestType(attribute) is { } d; ++depth)
            {
                if (depth > 256)
                {
                    throw new VmFaultException("Invalid attribute ancestry.");
                }

                var usage = d.CustomAttributes.FirstOrDefault(a => a.AttributeType.FullName == "System.AttributeUsageAttribute"
                                    && PackageAssemblies.IsFramework(PackageAssemblies.Scope(a.AttributeType)));
                if (usage != null)
                {
                    if (PackageAssemblies.IsEmitModule(d.Module)) return EmitAttributeUsage(usage);
                    // AttributeTargets is a platform enum. Read this fixed framework signature
                    // without asking Cecil's loader to resolve a platform assembly on disk.
                    using var data = new BinaryReader(new MemoryStream(usage.GetBlob(), false));
                    if (data.ReadUInt16() != 1)
                    {
                        throw new CustomAttributeFormatException();
                    }

                    data.ReadUInt32();
                    var count = data.ReadUInt16();
                    var inherited = true;
                    var multiple = false;
                    for (int i = 0; i < count; i++)
                    {
                        if (data.ReadByte() != 0x54 || data.ReadByte() != 2)
                        {
                            throw new CustomAttributeFormatException();
                        }
                        // Both known property names are shorter than 128 UTF-8 bytes.
                        var nameLength = data.ReadByte();
                        if (nameLength > 127)
                        {
                            throw new CustomAttributeFormatException();
                        }

                        var property = System.Text.Encoding.UTF8.GetString(data.ReadBytes(nameLength));
                        bool value = data.ReadBoolean();
                        if (property == "Inherited")
                        {
                            inherited = value;
                        }
                        else if (property == "AllowMultiple")
                        {
                            multiple = value;
                        }
                        else
                        {
                            throw new CustomAttributeFormatException();
                        }
                    }
                    return (inherited, multiple);
                }
                if (d.BaseType == null)
                {
                    break;
                }

                attribute = d.BaseType;
            }
            return (true, false);
        }

        private static (bool Inherited, bool Multiple) EmitAttributeUsage(CustomAttribute usage)
        {
            bool inherited = true;
            bool multiple = false;
            if (usage.HasFields || usage.ConstructorArguments is not [{ Type.FullName: "System.AttributeTargets" }])
            {
                throw new CustomAttributeFormatException();
            }
            foreach (var property in usage.Properties)
            {
                switch (property)
                {
                    case { Name: "Inherited", Argument.Type.MetadataType: MetadataType.Boolean, Argument.Value: bool value }:
                        inherited = value;
                        break;
                    case { Name: "AllowMultiple", Argument.Type.MetadataType: MetadataType.Boolean, Argument.Value: bool value }:
                        multiple = value;
                        break;
                    default:
                        throw new CustomAttributeFormatException();
                }
            }
            return (inherited, multiple);
        }

        private static object? MaterializeAttribute(ManagedVm vm, CustomAttribute attribute)
        {
            var type = attribute.AttributeType;
            if (PackageAssemblies.IsFramework(PackageAssemblies.Scope(type)))
            {
                if (CapabilityType(type, "System.ComponentModel.TypeConverterAttribute", "System.ObjectModel") &&
                    !attribute.HasFields && !attribute.HasProperties)
                {
                    var name = attribute.ConstructorArguments switch
                    {
                        [] => string.Empty,
                        [{ Type.MetadataType: MetadataType.String, Value: string converterName }] => converterName,
                        [{ Type.FullName: "System.Type", Value: TypeReference converter }] => QualifiedTypeName(vm, converter, includeAssembly: true),
                        _ => throw new CustomAttributeFormatException(type.FullName)
                    };
                    return new AssemblyTextAttribute(type, "ConverterTypeName", name);
                }
                if (type.FullName == "System.Runtime.InteropServices.FieldOffsetAttribute" && attribute.ConstructorArguments is [{ Value: int offset }])
                {
                    return new System.Runtime.InteropServices.FieldOffsetAttribute(offset);
                }
                if (type.FullName == MarshalAsAttributeName && attribute.ConstructorArguments is [{ Type.FullName: UnmanagedTypeName, Value: int unmanagedType }])
                {
                    return new GuestMarshalAsAttribute(type, unmanagedType);
                }
                if (CapabilityType(type, "System.ParamArrayAttribute") && !attribute.HasConstructorArguments &&
                    !attribute.HasFields && !attribute.HasProperties)
                {
                    return new MarkerAttribute(type);
                }
                if (CapabilityType(type, "System.Runtime.CompilerServices.NullableAttribute") &&
                    attribute.ConstructorArguments is [var flags] && !attribute.HasFields && !attribute.HasProperties)
                {
                    if (flags is { Type.MetadataType: MetadataType.Byte, Value: byte flag })
                    {
                        var flagArray = vm.NewArray(type.Module.TypeSystem.Byte, GenericContext.Empty, 1);
                        flagArray.SetValue(flag, 0);
                        return new NullableMetadataAttribute(type, flagArray);
                    }
                    if (flags.Type is ArrayType { IsVector: true, ElementType.MetadataType: MetadataType.Byte })
                    {
                        return new NullableMetadataAttribute(type, (Array?)AttributeValue(vm, flags));
                    }
                    throw new CustomAttributeFormatException(type.FullName);
                }
                if (type.FullName == "System.Runtime.Versioning.TargetFrameworkAttribute" &&
                    attribute.ConstructorArguments is [{ Type.MetadataType: MetadataType.String, Value: string framework }] &&
                    !attribute.HasFields && attribute.Properties is [] or [{ Name: "FrameworkDisplayName", Argument.Type.MetadataType: MetadataType.String }])
                {
                    string? displayName = attribute.HasProperties ? (string?)attribute.Properties[0].Argument.Value : null;
                    return new AssemblyTextAttribute(type, "FrameworkName", framework, displayName);
                }

                var property = type.FullName switch
                {
                    "System.Reflection.AssemblyCopyrightAttribute" => "Copyright",
                    "System.Reflection.AssemblyCompanyAttribute" => "Company",
                    "System.Reflection.AssemblyDescriptionAttribute" => "Description",
                    "System.Reflection.AssemblyTitleAttribute" => "Title",
                    "System.Reflection.AssemblyProductAttribute" => "Product",
                    "System.Reflection.AssemblyTrademarkAttribute" => "Trademark",
                    "System.Reflection.AssemblyConfigurationAttribute" => "Configuration",
                    "System.Reflection.AssemblyFileVersionAttribute" => "Version",
                    "System.Reflection.AssemblyInformationalVersionAttribute" => "InformationalVersion",
                    "System.Reflection.AssemblyCultureAttribute" => "Culture",
                    _ => null
                };
                if (property != null && attribute.ConstructorArguments is [{ Type.MetadataType: MetadataType.String } text]
                    && !attribute.HasFields && !attribute.HasProperties)
                {
                    return new AssemblyTextAttribute(type, property, (string?)text.Value);
                }

                throw new VmFaultException($"Attribute '{type.FullName}' has no framework binding.");
            }
            if (vm.FindGuestType(type) == null)
            {
                throw new VmFaultException($"Attribute construction needs package-local metadata for '{type.FullName}'.");
            }

            var attributeBase = new TypeReference("System", "Attribute", type.Module, type.Module.TypeSystem.CoreLibrary);
            if (!vm.IsGuestAssignable(type, attributeBase))
            {
                throw new CustomAttributeFormatException(type.FullName);
            }

            var instance = vm.NewObject(attribute.Constructor, GenericContext.Empty,
                            attribute.ConstructorArguments.Select(a => AttributeValue(vm, a)).ToArray());
            foreach (var field in attribute.Fields)
            {
                var member = (BclField)AttributeNamedMember(vm, attribute, field, true)!;
                if (member.Metadata.IsStatic || member.Metadata.IsInitOnly || member.Metadata.IsLiteral
                    || !Matches(member.Metadata.FieldType, field.Argument.Type))
                {
                    throw new CustomAttributeFormatException(field.Name);
                }

                var reference = new FieldReference(field.Name, member.Metadata.FieldType, member.DeclaringType);
                vm.WriteField(reference, GenericContext.Empty, instance, AttributeValue(vm, field.Argument));
            }
            foreach (var property in attribute.Properties)
            {
                var member = AttributeNamedMember(vm, attribute, property, false) as BclProperty;
                var setter = member?.Setter;
                if (setter?.IsPublic != true || setter.IsStatic || setter.Parameters.Count != 1
                    || !Matches(member!.Metadata.PropertyType, property.Argument.Type))
                {
                    throw new CustomAttributeFormatException(property.Name);
                }

                vm.Call(MemberSite(setter, member!.DeclaringType), GenericContext.Empty, instance,
                                    [AttributeValue(vm, property.Argument)], setter.IsVirtual);
            }
            return instance;
        }

        private sealed record MarkerAttribute(TypeReference Type) : IFrameworkValue;

        private sealed record NullableMetadataAttribute(TypeReference Type, Array? Flags) : IFrameworkValue;

        internal static bool TryNullableAttributeField(FieldReference field, object? target, out object? value)
        {
            if (target is NullableMetadataAttribute attribute && Matches(attribute.Type, field.DeclaringType) &&
                field.Name == "NullableFlags" && field.FieldType is ArrayType { IsVector: true, ElementType.MetadataType: MetadataType.Byte })
            {
                value = attribute.Flags;
                return true;
            }
            value = null;
            return false;
        }

        private sealed record AssemblyTextAttribute(TypeReference Type, string Property, string? Value, string? FrameworkDisplayName = null) : IFrameworkValue;

        private static object? AttributeValue(ManagedVm vm, CustomAttributeArgument argument)
        {
            if (argument.Value is CustomAttributeArgument boxed)
            {
                return AttributeValue(vm, boxed);
            }

            if (argument.Value is TypeReference type)
            {
                return new BclType(type);
            }

            if (argument.Value is CustomAttributeArgument[] items && argument.Type is ArrayType array)
            {
                var result = vm.NewArray(array.ElementType, GenericContext.Empty, items.Length);
                for (int i = 0; i < items.Length; i++)
                {
                    result.SetValue(AttributeValue(vm, items[i]), i);
                }

                return result;
            }
            return vm.ConvertValue(argument.Value, argument.Type, GenericContext.Empty);
        }

        private static object? AttributeNamedMember(ManagedVm vm, CustomAttribute attr, Mono.Cecil.CustomAttributeNamedArgument arg, bool field)
        {
            TypeReference type = attr.AttributeType;
            for (int depth = 0; vm.FindGuestType(type) is { } definition; ++depth)
            {
                if (depth > 256)
                {
                    throw new VmFaultException("Invalid attribute ancestry.");
                }

                if (field && definition.Fields.FirstOrDefault(f => f.Name == arg.Name && f.IsPublic) is { } f)
                {
                    return new BclField(f, type, attr.AttributeType);
                }

                if (!field && definition.Properties.FirstOrDefault(p => p.Name == arg.Name && p.SetMethod?.IsPublic == true) is { } p)
                {
                    return new BclProperty(p, type, attr.AttributeType);
                }

                if (definition.BaseType == null)
                {
                    break;
                }

                type = vm.ResolveType(definition.BaseType, GenericContext.For(type));
            }
            throw new CustomAttributeFormatException(arg.Name);
        }
    }
}
