using System.Reflection.Metadata.Ecma335;
using Mono.Cecil;
using Metadata = System.Reflection.Metadata;

namespace ManagedILInterpreter;

internal sealed partial class CoreClr11Bindings
{
    private static int[] AccessorTokens(Metadata.MetadataReader reader, Metadata.EntityHandle owner)
    {
        var result = new List<int>();
        void Add(Metadata.MethodDefinitionHandle handle, MethodSemanticsAttributes semantics)
        {
            if (handle.IsNil) return;
            result.Add(MetadataTokens.GetToken(handle));
            result.Add((int)semantics);
        }
        if (owner.Kind == Metadata.HandleKind.PropertyDefinition)
        {
            var property = reader.GetPropertyDefinition((Metadata.PropertyDefinitionHandle)owner).GetAccessors();
            Add(property.Getter, MethodSemanticsAttributes.Getter);
            Add(property.Setter, MethodSemanticsAttributes.Setter);
            foreach (var other in property.Others) Add(other, MethodSemanticsAttributes.Other);
        }
        else
        {
            var ev = reader.GetEventDefinition((Metadata.EventDefinitionHandle)owner).GetAccessors();
            Add(ev.Adder, MethodSemanticsAttributes.AddOn);
            Add(ev.Remover, MethodSemanticsAttributes.RemoveOn);
            Add(ev.Raiser, MethodSemanticsAttributes.Fire);
            foreach (var other in ev.Others) Add(other, MethodSemanticsAttributes.Other);
        }
        return result.ToArray();
    }

    private sealed record PropertyToken(ModuleDefinition Module, int Token);
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<byte[], PropertyToken> propertySignatures = new();
    private readonly Dictionary<ModuleDefinition, Dictionary<Metadata.ParameterHandle, Metadata.MethodDefinitionHandle>> parameterParents = [];

    private Metadata.MethodDefinitionHandle ParameterParent(ModuleDefinition module, Metadata.MetadataReader reader, Metadata.ParameterHandle parameter)
    {
        if (!parameterParents.TryGetValue(module, out var parents))
        {
            parents = [];
            foreach (var method in reader.MethodDefinitions)
            {
                Vm.Tick();
                foreach (var item in reader.GetMethodDefinition(method).GetParameters()) parents.Add(item, method);
            }
            parameterParents.Add(module, parents);
        }
        return parents.TryGetValue(parameter, out var owner) ? owner :
            throw new BadImageFormatException("Parameter lacks a declaring method.");
    }

    private GuestObject MetadataBlob(byte[] blob)
    {
        var type = Vm.Assemblies.CoreType("System.Reflection.ConstArray");
        var data = new GuestObject(type, true);
        data.Fields[type.Fields.Single(f => f.Name == "m_length")] = blob.Length;
        data.Fields[type.Fields.Single(f => f.Name == "m_constArray")] = new VmPointer(blob, 0, blob.Length,
            (offset, bytes, _) => blob.AsSpan(offset, bytes.Length).CopyTo(bytes)) { ReadOnly = true };
        return data;
    }

    private bool TryMetadata(MethodDefinition method, object?[] args, out object? result)
    {
        result = null;
        switch (BindingSignature(method))
        {
            case "System.Int32 System.Reflection.CustomAttribute::ParseAttributeUsageAttribute(System.IntPtr,System.Int32,System.Int32*,System.Int32*,System.Int32*)":
                result = ParseAttributeUsage(args);
                return true;
            case "System.Int32 System.MdUtf8String::<EqualsCaseInsensitive>g____PInvoke|0_0(System.Void*,System.Void*,System.Int32)":
                int count = (int)args[2]!;
                Vm.ChargeBlock(count);
                string ReadName(object? location)
                {
                    if (count == 0) return "";
                    var bytes = new byte[count];
                    Vm.AsPointer(location).Access(bytes, false);
                    return System.Text.Encoding.UTF8.GetString(bytes);
                }
                result = string.Equals(ReadName(args[0]), ReadName(args[1]), StringComparison.OrdinalIgnoreCase) ? 1 : 0;
                return true;
            case "System.Void System.Reflection.CustomAttribute::<CreateCustomAttributeInstance>g____PInvoke|30_0(System.Runtime.CompilerServices.QCallModule,System.Runtime.CompilerServices.ObjectHandleOnStack,System.Runtime.CompilerServices.ObjectHandleOnStack,System.IntPtr*,System.IntPtr,System.Int32*,System.Runtime.CompilerServices.ObjectHandleOnStack)":
                CreateAttribute(method, args);
                return true;
            case "System.Void System.Reflection.CustomAttribute::<CreatePropertyOrFieldData>g____PInvoke|32_0(System.Runtime.CompilerServices.QCallModule,System.IntPtr*,System.IntPtr,System.Runtime.CompilerServices.StringHandleOnStack,System.Int32*,System.Runtime.CompilerServices.ObjectHandleOnStack,System.Runtime.CompilerServices.ObjectHandleOnStack)":
                ReadNamedAttribute(method, args);
                return true;
            case "System.Void System.Reflection.MetadataImport::<Enum>g____PInvoke|8_0(System.IntPtr,System.Int32,System.Int32,System.Int32*,System.Int32*,System.Runtime.CompilerServices.ObjectHandleOnStack)":
                var module = (ModuleDefinition)((VmPointer)args[0]!).Owner;
                var kind = (TokenType)(int)args[1]!;
                int parent = (int)args[2]!;
                var container = MetadataTokens.EntityHandle(parent);
                // The native import is reached through the generated wrapper, Enum, and the member-specific wrapper.
                var filter = IlMachine.CallerSite(Vm, 3) is { Offset: 0x23 } memberLoop &&
                    (kind, memberLoop.Method.Name, memberLoop.Method.Parameters.Count) is
                        (TokenType.Field, "PopulateLiteralFields", 3) or (TokenType.Property, "PopulateProperties", 6) or
                        (TokenType.Event, "PopulateEvents", 4)
                    ? OrdinalMemberFilter(memberLoop) : null;
                var records = Vm.Assemblies.ReadMetadata(module, reader => kind switch
                {
                    TokenType.CustomAttribute => reader.GetCustomAttributes(container).Select(h => MetadataTokens.GetToken(h)).ToArray(),
                    TokenType.Param => reader.GetMethodDefinition((Metadata.MethodDefinitionHandle)container).GetParameters().Select(h => MetadataTokens.GetToken(h)).ToArray(),
                    TokenType.Field => reader.GetTypeDefinition((Metadata.TypeDefinitionHandle)container).GetFields()
                        .Where(h => filter == null || reader.GetString(reader.GetFieldDefinition(h).Name) == filter)
                        .Select(h => MetadataTokens.GetToken(h)).ToArray(),
                    TokenType.Property => reader.GetTypeDefinition((Metadata.TypeDefinitionHandle)container).GetProperties()
                        .Where(h => filter == null || reader.GetString(reader.GetPropertyDefinition(h).Name) == filter)
                        .Select(h => MetadataTokens.GetToken(h)).ToArray(),
                    TokenType.Event => reader.GetTypeDefinition((Metadata.TypeDefinitionHandle)container).GetEvents()
                        .Where(h => filter == null || reader.GetString(reader.GetEventDefinition(h).Name) == filter)
                        .Select(h => MetadataTokens.GetToken(h)).ToArray(),
                    TokenType.ExportedType => reader.ExportedTypes.Select(h => MetadataTokens.GetToken(h)).ToArray(),
                    TokenType.TypeDef when container.Kind == Metadata.HandleKind.TypeDefinition =>
                        reader.GetTypeDefinition((Metadata.TypeDefinitionHandle)container).GetNestedTypes()
                            .Select(h => MetadataTokens.GetToken(h)).ToArray(),
                    TokenType.Method when container.Kind is Metadata.HandleKind.PropertyDefinition or Metadata.HandleKind.EventDefinition => AccessorTokens(reader, container),
                    TokenType.Method => reader.GetTypeDefinition((Metadata.TypeDefinitionHandle)container).GetMethods().Select(h => MetadataTokens.GetToken(h)).ToArray(),
                    _ => throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, $"metadata enumeration {kind}")
                });
                var array = (int[])Vm.NewArray(method.Module.TypeSystem.Int32, GenericContext.Empty, records.Length);
                records.CopyTo(array, 0);
                ((VmReference)args[3]!).Value = records.Length;
                // The original indexed accessor reads this array whenever it is non-null.
                ((VmReference)Field(args[5], "_ptr")!).Value = array;
                return true;
            case "System.Int32 System.Reflection.MetadataImport::GetSigOfMethodDef(System.IntPtr,System.Int32,System.Reflection.ConstArray&)":
            case "System.Int32 System.Reflection.MetadataImport::GetSigOfFieldDef(System.IntPtr,System.Int32,System.Reflection.ConstArray&)":
            case "System.Int32 System.Reflection.MetadataImport::GetMemberRefProps(System.IntPtr,System.Int32,System.Reflection.ConstArray&)":
            case "System.Int32 System.Reflection.MetadataImport::GetSignatureFromToken(System.IntPtr,System.Int32,System.Reflection.ConstArray&)":
                var signatureModule = (ModuleDefinition)((VmPointer)args[0]!).Owner;
                var member = MetadataTokens.EntityHandle((int)args[1]!);
                var signature = Vm.Assemblies.ReadMetadata(signatureModule, reader => reader.GetBlobBytes(member.Kind switch
                {
                    Metadata.HandleKind.MethodDefinition => reader.GetMethodDefinition((Metadata.MethodDefinitionHandle)member).Signature,
                    Metadata.HandleKind.FieldDefinition => reader.GetFieldDefinition((Metadata.FieldDefinitionHandle)member).Signature,
                    Metadata.HandleKind.MemberReference => reader.GetMemberReference((Metadata.MemberReferenceHandle)member).Signature,
                    Metadata.HandleKind.StandaloneSignature => reader.GetStandaloneSignature((Metadata.StandaloneSignatureHandle)member).Signature,
                    Metadata.HandleKind.TypeSpecification => reader.GetTypeSpecification((Metadata.TypeSpecificationHandle)member).Signature,
                    _ => throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, $"metadata signature for {member.Kind}")
                }));
                ((VmReference)args[2]!).Value = MetadataBlob(signature);
                result = 0;
                return true;
            case "System.Int32 System.Reflection.MetadataImport::GetPropertyProps(System.IntPtr,System.Int32,System.Void*&,System.Int32&,System.Reflection.ConstArray&)":
                var propertyModule = (ModuleDefinition)((VmPointer)args[0]!).Owner;
                var props = Vm.Assemblies.ReadMetadata(propertyModule, reader =>
                {
                    var p = reader.GetPropertyDefinition((Metadata.PropertyDefinitionHandle)MetadataTokens.EntityHandle((int)args[1]!));
                    return (reader.GetString(p.Name), p.Attributes, reader.GetBlobBytes(p.Signature));
                });
                ((VmReference)args[2]!).Value = ManagedVm.MetadataPointer(System.Text.Encoding.UTF8.GetBytes(props.Item1 + "\0")) with { ReadOnly = true };
                ((VmReference)args[3]!).Value = (int)props.Attributes;
                propertySignatures.Add(props.Item3, new(propertyModule, (int)args[1]!));
                ((VmReference)args[4]!).Value = MetadataBlob(props.Item3);
                result = 0;
                return true;
            case "System.Int32 System.Reflection.MetadataImport::GetEventProps(System.IntPtr,System.Int32,System.Void*&,System.Int32&)":
                var eventModule = (ModuleDefinition)((VmPointer)args[0]!).Owner;
                var eventProps = Vm.Assemblies.ReadMetadata(eventModule, reader =>
                {
                    var definition = reader.GetEventDefinition((Metadata.EventDefinitionHandle)MetadataTokens.EntityHandle((int)args[1]!));
                    return (Name: reader.GetString(definition.Name), definition.Attributes);
                });
                ((VmReference)args[2]!).Value = ManagedVm.MetadataPointer(System.Text.Encoding.UTF8.GetBytes(eventProps.Name + "\0")) with { ReadOnly = true };
                ((VmReference)args[3]!).Value = (int)eventProps.Attributes;
                result = 0;
                return true;
            case "System.Int32 System.Reflection.MetadataImport::GetFieldMarshal(System.IntPtr,System.Int32,System.Reflection.ConstArray&)":
                var marshalModule = (ModuleDefinition)((VmPointer)args[0]!).Owner;
                var marshalParent = MetadataTokens.EntityHandle((int)args[1]!);
                var marshalData = Vm.Assemblies.ReadMetadata(marshalModule, reader =>
                {
                    var descriptor = marshalParent.Kind switch
                    {
                        Metadata.HandleKind.FieldDefinition => reader.GetFieldDefinition((Metadata.FieldDefinitionHandle)marshalParent).GetMarshallingDescriptor(),
                        Metadata.HandleKind.Parameter => reader.GetParameter((Metadata.ParameterHandle)marshalParent).GetMarshallingDescriptor(),
                        _ => throw new BadImageFormatException($"Invalid marshalling descriptor parent {marshalParent.Kind}.")
                    };
                    return descriptor.IsNil ? [] : reader.GetBlobBytes(descriptor);
                });
                ((VmReference)args[2]!).Value = MetadataBlob(marshalData);
                result = 0;
                return true;
            case "System.Int32 System.Reflection.MetadataImport::GetFieldDefProps(System.IntPtr,System.Int32,System.Int32&)":
                var fieldModule = (ModuleDefinition)((VmPointer)args[0]!).Owner;
                var fieldDefinition = MetadataTokens.FieldDefinitionHandle((int)args[1]! & 0x00ffffff);
                var fieldAttributes = Vm.Assemblies.ReadMetadata(fieldModule, reader => reader.GetFieldDefinition(fieldDefinition).Attributes);
                ((VmReference)args[2]!).Value = (int)fieldAttributes;
                result = 0;
                return true;
            case "System.Int32 System.Reflection.MetadataImport::GetParamDefProps(System.IntPtr,System.Int32,System.Int32&,System.Int32&)":
                var paramOwner = (ModuleDefinition)((VmPointer)args[0]!).Owner;
                var info = Vm.Assemblies.ReadMetadata(paramOwner, reader =>
                {
                    var row = reader.GetParameter((Metadata.ParameterHandle)MetadataTokens.EntityHandle((int)args[1]!));
                    return (row.SequenceNumber, row.Attributes);
                });
                ((VmReference)args[2]!).Value = info.SequenceNumber;
                ((VmReference)args[3]!).Value = (int)info.Attributes;
                result = 0;
                return true;
            case "System.Int32 System.Reflection.MetadataImport::GetName(System.IntPtr,System.Int32,System.Byte*&)":
                var nameModule = (ModuleDefinition)((VmPointer)args[0]!).Owner;
                var named = MetadataTokens.EntityHandle((int)args[1]!);
                var name = Vm.Assemblies.ReadMetadata(nameModule, reader => reader.GetString(named.Kind switch
                {
                    Metadata.HandleKind.Parameter => reader.GetParameter((Metadata.ParameterHandle)named).Name,
                    Metadata.HandleKind.FieldDefinition => reader.GetFieldDefinition((Metadata.FieldDefinitionHandle)named).Name,
                    Metadata.HandleKind.PropertyDefinition => reader.GetPropertyDefinition((Metadata.PropertyDefinitionHandle)named).Name,
                    Metadata.HandleKind.EventDefinition => reader.GetEventDefinition((Metadata.EventDefinitionHandle)named).Name,
                    Metadata.HandleKind.MethodDefinition => reader.GetMethodDefinition((Metadata.MethodDefinitionHandle)named).Name,
                    Metadata.HandleKind.TypeDefinition => reader.GetTypeDefinition((Metadata.TypeDefinitionHandle)named).Name,
                    _ => throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, $"metadata name for {named.Kind}")
                }));
                ((VmReference)args[2]!).Value = ManagedVm.MetadataPointer(System.Text.Encoding.UTF8.GetBytes(name + "\0")) with { ReadOnly = true };
                result = 0;
                return true;
            case "System.Int32 System.Reflection.MetadataImport::GetParentToken(System.IntPtr,System.Int32,System.Int32&)":
                var parentModule = (ModuleDefinition)((VmPointer)args[0]!).Owner;
                var token = MetadataTokens.EntityHandle((int)args[1]!);
                var declaring = Vm.Assemblies.ReadMetadata(parentModule, reader => token.Kind switch
                {
                    Metadata.HandleKind.MemberReference => reader.GetMemberReference((Metadata.MemberReferenceHandle)token).Parent,
                    Metadata.HandleKind.MethodDefinition => reader.GetMethodDefinition((Metadata.MethodDefinitionHandle)token).GetDeclaringType(),
                    Metadata.HandleKind.FieldDefinition => reader.GetFieldDefinition((Metadata.FieldDefinitionHandle)token).GetDeclaringType(),
                    Metadata.HandleKind.TypeDefinition => reader.GetTypeDefinition((Metadata.TypeDefinitionHandle)token).GetDeclaringType(),
                    Metadata.HandleKind.CustomAttribute => reader.GetCustomAttribute((Metadata.CustomAttributeHandle)token).Parent,
                    Metadata.HandleKind.PropertyDefinition or Metadata.HandleKind.EventDefinition => DeclaringType(reader, token),
                    Metadata.HandleKind.Parameter => ParameterParent(parentModule, reader, (Metadata.ParameterHandle)token),
                    _ => throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, $"metadata parent for {token.Kind}")
                });
                ((VmReference)args[2]!).Value = MetadataTokens.GetToken(declaring);
                result = 0;
                return true;
            case "System.Int32 System.Reflection.MetadataImport::GetCustomAttributeProps(System.IntPtr,System.Int32,System.Int32&,System.Reflection.ConstArray&)":
                var source = (ModuleDefinition)((VmPointer)args[0]!).Owner;
                var (ctor, blob) = Vm.Assemblies.ReadMetadata(source, reader =>
                {
                    var handle = (Metadata.CustomAttributeHandle)MetadataTokens.EntityHandle((int)args[1]!);
                    var attribute = reader.GetCustomAttribute(handle);
                    return (MetadataTokens.GetToken(attribute.Constructor), reader.GetBlobBytes(attribute.Value));
                });
                attributeSources.Add(blob, new AttributeSource(source, ctor));
                ((VmReference)args[2]!).Value = ctor;
                ((VmReference)args[3]!).Value = MetadataBlob(blob);
                result = 0;
                return true;
            default: return false;
        }
    }

    private Metadata.TypeDefinitionHandle DeclaringType(Metadata.MetadataReader reader, Metadata.EntityHandle member)
    {
        foreach (var type in reader.TypeDefinitions)
        {
            Vm.Tick();
            var definition = reader.GetTypeDefinition(type);
            if (member.Kind == Metadata.HandleKind.PropertyDefinition
                ? definition.GetProperties().Contains((Metadata.PropertyDefinitionHandle)member)
                : definition.GetEvents().Contains((Metadata.EventDefinitionHandle)member))
                return type;
        }
        throw new BadImageFormatException("Member lacks a declaring type.");
    }
}
