using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Mono.Cecil;
using Metadata = System.Reflection.Metadata;

// Emit a Cecil-readable metadata image. Definitions retain their original assembly identity and
// signature order. An adjacent token map records the original table indices after compaction.
sealed class FrameworkAssembly : IDisposable
{
    private readonly AssemblyDefinition source;
    private readonly AssemblyDefinition image;
    private readonly Dictionary<TypeDefinition, TypeDefinition> types = [];
    private readonly List<(IMetadataTokenProvider Replacement, int Original)> tokens = [];
    private readonly List<(MethodDefinition Method, int Position, IMetadataTokenProvider Replacement, int Original)> parameterTokens = [];
    private readonly FrameworkForwarding forwarding = new();
    private ModuleDefinition Module => image.MainModule;

    public FrameworkAssembly(AssemblyDefinition source)
    {
        this.source = source;
        var name = source.Name;
        image = AssemblyDefinition.CreateAssembly(new AssemblyNameDefinition(name.Name, name.Version)
        {
            Culture = name.Culture,
            PublicKey = name.PublicKey,
            Attributes = name.Attributes
        }, source.MainModule.Name, new ModuleParameters
        {
            Kind = ModuleKind.Dll,
            AssemblyResolver = source.MainModule.AssemblyResolver
        });
        Module.Mvid = source.MainModule.Mvid;
    }

    public void Declare(TypeDefinition original)
    {
        var type = new TypeDefinition(original.Namespace, original.Name, original.Attributes);
        types.Add(original, type);
        if (original.DeclaringType is { } enclosingType)
        {
            types[enclosingType].NestedTypes.Add(type);
        }
        else
        {
            Module.Types.Add(type);
        }
        Track(original, type);
        DeclareParameters(original, type);
    }

    public void Write(BinaryWriter writer)
    {
        CopyForwarders();
        CopyAttributes(source, image);
        foreach (var (original, type) in types)
        {
            type.BaseType = original.BaseType == null ? null : Module.ImportReference(original.BaseType, type);
            CopyConstraints(original, type);
            CopyAttributes(original, type);
            foreach (var contract in original.Interfaces)
            {
                type.Interfaces.Add(new InterfaceImplementation(Module.ImportReference(contract.InterfaceType, type)));
            }
            foreach (var field in original.Fields)
            {
                CopyField(field, type);
            }
            var methods = new Dictionary<MethodDefinition, MethodDefinition>(original.Methods.Count);
            foreach (var method in original.Methods)
            {
                methods.Add(method, CopyMethod(method, type));
            }
            foreach (var property in original.Properties)
            {
                CopyProperty(property, type, methods);
            }
            foreach (var entry in original.Events)
            {
                CopyEvent(entry, type, methods);
            }
        }

        using var stream = new MemoryStream();
        image.Write(stream, new WriterParameters { Timestamp = 0 });
        writer.Write((int)stream.Length);
        writer.Write(stream.GetBuffer(), 0, (int)stream.Length);

        using var originalFile = File.OpenRead(source.MainModule.FileName);
        using var originalImage = new PEReader(originalFile);
        var originalMetadata = Metadata.PEReaderExtensions.GetMetadataReader(originalImage);
        int userStringSize = originalMetadata.GetHeapSize(HeapIndex.UserString);
        writer.Write(userStringSize);
        for (int table = 0; table <= (int)TableIndex.GenericParamConstraint; table++)
        {
            writer.Write(originalMetadata.GetTableRowCount((TableIndex)table));
        }

        var missingParameters = parameterTokens.Where(entry => entry.Replacement.MetadataToken.RID == 0).ToArray();
        writer.Write(tokens.Count + parameterTokens.Count - missingParameters.Length);
        // Cecil can reuse a GenericParameter as a TypeSpec while writing a constraint. Read the
        // written GenericParam token from the owner so the token map always refers to the right row.
        using var written = ModuleDefinition.ReadModule(new MemoryStream(stream.GetBuffer(), 0, (int)stream.Length, writable: false));
        foreach (var (replacement, original) in tokens)
        {
            var writtenToken = replacement is GenericParameter parameter
                ? ((IGenericParameterProvider)written.LookupToken(parameter.Owner.MetadataToken)).GenericParameters[parameter.Position].MetadataToken
                : replacement.MetadataToken;
            writer.Write(writtenToken.ToInt32());
            writer.Write(original);
        }
        foreach (var (_, _, replacement, original) in parameterTokens)
        {
            if (replacement.MetadataToken.RID != 0)
            {
                writer.Write(replacement.MetadataToken.ToInt32());
                writer.Write(original);
            }
        }
        // Cecil omits an otherwise empty Param row (for example, a return parameter that
        // only had a nullability annotation). Record its original token by method and position.
        writer.Write(missingParameters.Length);
        foreach (var (method, position, _, original) in missingParameters)
        {
            writer.Write(method.MetadataToken.ToInt32());
            writer.Write(position);
            writer.Write(original);
        }
        forwarding.Write(writer);
        FrameworkReferences.Write(writer, originalMetadata);
        if (userStringSize != 0)
        {
            // A user-string token is an offset and may address an encoded string inside
            // another entry. Keep the original heap bytes and its exact boundary.
            int heapOffset = originalMetadata.GetHeapMetadataOffset(HeapIndex.UserString);
            writer.Write(originalImage.GetMetadata().GetContent(heapOffset, userStringSize).AsSpan());
        }
    }

    private void CopyForwarders()
    {
        var importer = new DefaultMetadataImporter(Module);
        var exported = new Dictionary<ExportedType, ExportedType>();
        ExportedType Copy(ExportedType original)
        {
            if (!exported.TryGetValue(original, out var forwarder))
            {
                forwarder = new ExportedType(original.Namespace, original.Name, Module,
                    importer.ImportReference((AssemblyNameReference)original.Scope))
                {
                    Attributes = original.Attributes,
                    DeclaringType = original.DeclaringType == null ? null : Copy(original.DeclaringType)
                };
                Module.ExportedTypes.Add(forwarder);
                exported.Add(original, forwarder);
            }
            return forwarder;
        }

        foreach (var original in source.MainModule.ExportedTypes)
        {
            if (original.Scope is AssemblyNameReference)
            {
                Copy(original);
            }
        }
    }

    private void CopyField(FieldDefinition original, TypeDefinition owner)
    {
        var field = new FieldDefinition(original.Name, original.Attributes, Module.ImportReference(original.FieldType, owner));
        owner.Fields.Add(field);
        Track(original, field);
        if (original.HasConstant)
        {
            field.Constant = original.Constant;
        }
        if (original.HasMarshalInfo)
        {
            field.MarshalInfo = original.MarshalInfo;
        }
        CopyAttributes(original, field);
    }

    private void CopyProperty(PropertyDefinition original, TypeDefinition owner, Dictionary<MethodDefinition, MethodDefinition> methods)
    {
        var property = new PropertyDefinition(original.Name, original.Attributes, Module.ImportReference(original.PropertyType, owner))
        {
            HasThis = original.HasThis,
            GetMethod = Accessor(original.GetMethod, methods),
            SetMethod = Accessor(original.SetMethod, methods)
        };
        owner.Properties.Add(property);
        Track(original, property);
        if (original.HasConstant)
        {
            property.Constant = original.Constant;
        }
        foreach (var method in original.OtherMethods)
        {
            property.OtherMethods.Add(methods[method]);
        }
        CopyAttributes(original, property);
    }

    private void CopyEvent(EventDefinition original, TypeDefinition owner, Dictionary<MethodDefinition, MethodDefinition> methods)
    {
        var entry = new EventDefinition(original.Name, original.Attributes, Module.ImportReference(original.EventType, owner))
        {
            AddMethod = Accessor(original.AddMethod, methods),
            RemoveMethod = Accessor(original.RemoveMethod, methods),
            InvokeMethod = Accessor(original.InvokeMethod, methods)
        };
        owner.Events.Add(entry);
        Track(original, entry);
        foreach (var method in original.OtherMethods)
        {
            entry.OtherMethods.Add(methods[method]);
        }
        CopyAttributes(original, entry);
    }

    private static MethodDefinition? Accessor(MethodDefinition? method, Dictionary<MethodDefinition, MethodDefinition> methods) =>
        method == null ? null : methods[method];

    private MethodDefinition CopyMethod(MethodDefinition original, TypeDefinition owner)
    {
        var method = new MethodDefinition(original.Name, original.Attributes, original.ReturnType)
        {
            CallingConvention = original.CallingConvention,
            HasThis = original.HasThis,
            ExplicitThis = original.ExplicitThis,
            ImplAttributes = original.ImplAttributes
        };
        owner.Methods.Add(method);
        Track(original, method);
        DeclareParameters(original, method);
        CopyConstraints(original, method);
        CopyAttributes(original, method);
        method.ReturnType = Module.ImportReference(original.ReturnType, method);
        var originalReturn = original.MethodReturnType;
        var result = method.MethodReturnType;
        result.Name = originalReturn.Name;
        result.Attributes = originalReturn.Attributes;
        if (originalReturn.HasConstant)
        {
            result.Constant = originalReturn.Constant;
        }
        if (originalReturn.HasMarshalInfo)
        {
            result.MarshalInfo = originalReturn.MarshalInfo;
        }
        CopyAttributes(originalReturn, result);
        TrackParameter(method, -1, originalReturn, result);

        foreach (var originalParameter in original.Parameters)
        {
            var parameter = new ParameterDefinition(originalParameter.Name, originalParameter.Attributes,
                Module.ImportReference(originalParameter.ParameterType, method));
            method.Parameters.Add(parameter);
            TrackParameter(method, originalParameter.Index, originalParameter, parameter);
            if (originalParameter.HasConstant)
            {
                parameter.Constant = originalParameter.Constant;
            }
            if (originalParameter.HasMarshalInfo)
            {
                parameter.MarshalInfo = originalParameter.MarshalInfo;
            }
            CopyAttributes(originalParameter, parameter);
        }
        foreach (var declaration in original.Overrides)
        {
            method.Overrides.Add(Module.ImportReference(declaration, method));
        }
        forwarding.Record(original, method);
        return method;
    }

    private void DeclareParameters(IGenericParameterProvider original, IGenericParameterProvider replacement)
    {
        foreach (var parameter in original.GenericParameters)
        {
            var clone = new GenericParameter(parameter.Name, replacement) { Attributes = parameter.Attributes };
            replacement.GenericParameters.Add(clone);
            Track(parameter, clone);
        }
    }

    private void CopyConstraints(IGenericParameterProvider original, IGenericParameterProvider replacement)
    {
        foreach (var parameter in original.GenericParameters)
        {
            var target = replacement.GenericParameters[parameter.Position];
            CopyAttributes(parameter, target);
            foreach (var constraint in parameter.Constraints)
            {
                var clone = new GenericParameterConstraint(Module.ImportReference(constraint.ConstraintType, replacement));
                CopyAttributes(constraint, clone);
                target.Constraints.Add(clone);
            }
        }
    }

    private void CopyAttributes(ICustomAttributeProvider original, ICustomAttributeProvider replacement)
    {
        foreach (var attribute in original.CustomAttributes)
        {
            if (attribute.AttributeType.FullName is
                "System.Runtime.CompilerServices.IsReadOnlyAttribute" or
                "System.Runtime.CompilerServices.ExtensionAttribute" or
                "System.Runtime.CompilerServices.IsByRefLikeAttribute" or
                "System.Runtime.CompilerServices.IsUnmanagedAttribute" or
                "System.Runtime.CompilerServices.ScopedRefAttribute" or
                "System.Runtime.CompilerServices.RequiresLocationAttribute" or
                "System.Runtime.CompilerServices.DecimalConstantAttribute" or
                "System.Runtime.CompilerServices.DateTimeConstantAttribute" or
                "System.Diagnostics.CodeAnalysis.UnscopedRefAttribute" or
                "System.Reflection.DefaultMemberAttribute" or
                "System.ComponentModel.TypeConverterAttribute" or
                "System.Runtime.InteropServices.GuidAttribute" or
                "System.Runtime.InteropServices.CoClassAttribute" or
                "System.Runtime.InteropServices.ComVisibleAttribute" or
                "System.Runtime.InteropServices.ComCompatibleVersionAttribute" or
                "System.ParamArrayAttribute")
            {
                replacement.CustomAttributes.Add(new CustomAttribute(Module.ImportReference(attribute.Constructor), attribute.GetBlob()));
            }
        }
    }

    private void Track(IMetadataTokenProvider original, IMetadataTokenProvider replacement)
    {
        if (original.MetadataToken.RID != 0)
        {
            tokens.Add((replacement, original.MetadataToken.ToInt32()));
        }
    }

    private void TrackParameter(MethodDefinition method, int position, IMetadataTokenProvider original, IMetadataTokenProvider replacement)
    {
        if (original.MetadataToken.RID != 0)
        {
            parameterTokens.Add((method, position, replacement, original.MetadataToken.ToInt32()));
        }
    }

    public void Dispose() => image.Dispose();
}
