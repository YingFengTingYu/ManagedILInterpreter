using System.Runtime.InteropServices;
using System.Reflection.Metadata.Ecma335;
using Mono.Cecil;
using Metadata = System.Reflection.Metadata;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private sealed partial class FrameworkCatalog
        {
            private sealed class FrameworkReferences(FrameworkCatalog catalog, ModuleDefinition module, byte[] image)
            {
                private readonly Metadata.MetadataReaderProvider provider =
                    Metadata.MetadataReaderProvider.FromMetadataImage(ImmutableCollectionsMarshal.AsImmutableArray(image));
                internal Metadata.MetadataReader Reader => provider.GetMetadataReader();

                // Each decode owns its open generic placeholders. Resolving a token with one
                // generic context must not substitute arguments into any subsequent lookup.
                internal IMetadataTokenProvider? Lookup(int token) =>
                    new Decoder(catalog, module, Reader).Lookup(MetadataTokens.EntityHandle(token));

                private sealed class Decoder(FrameworkCatalog catalog, ModuleDefinition module, Metadata.MetadataReader reader)
                    : Metadata.ISignatureTypeProvider<TypeReference, object?>
                {
                    private TypeReference? genericType;
                    private MethodReference? genericMethod;

                    internal IMetadataTokenProvider? Lookup(Metadata.EntityHandle handle) => handle.Kind switch
                    {
                        Metadata.HandleKind.TypeDefinition or Metadata.HandleKind.MethodDefinition =>
                            catalog.LookupOriginalToken(module, MetadataTokens.GetToken(handle)),
                        Metadata.HandleKind.TypeReference => GetTypeFromReference(reader, (Metadata.TypeReferenceHandle)handle, 0),
                        Metadata.HandleKind.TypeSpecification => GetTypeFromSpecification(reader, null, (Metadata.TypeSpecificationHandle)handle, 0),
                        Metadata.HandleKind.MemberReference => ReadMember((Metadata.MemberReferenceHandle)handle),
                        Metadata.HandleKind.MethodSpecification => ReadMethod((Metadata.MethodSpecificationHandle)handle),
                        _ => null
                    };

                    private MemberReference? ReadMember(Metadata.MemberReferenceHandle handle)
                    {
                        var entry = reader.GetMemberReference(handle);
                        var declaring = Lookup(entry.Parent);
                        var owner = declaring as TypeReference ?? (declaring as MethodDefinition)?.DeclaringType;
                        if (owner == null)
                        {
                            return null;
                        }

                        var name = reader.GetString(entry.Name);
                        if (entry.GetKind() == Metadata.MemberReferenceKind.Field)
                        {
                            return new FieldReference(name, entry.DecodeFieldSignature(this, null), owner);
                        }

                        var signature = entry.DecodeMethodSignature(this, null);
                        var method = new MethodReference(name, signature.ReturnType, owner)
                        {
                            CallingConvention = Convention(signature.Header),
                            HasThis = signature.Header.IsInstance,
                            ExplicitThis = signature.Header.HasExplicitThis
                        };
                        for (int i = 0; i < signature.GenericParameterCount; i++)
                        {
                            method.GenericParameters.Add(new GenericParameter("T" + i, method));
                        }
                        AddParameters(method, signature);
                        return method;
                    }

                    private GenericInstanceMethod? ReadMethod(Metadata.MethodSpecificationHandle handle)
                    {
                        var entry = reader.GetMethodSpecification(handle);
                        if (Lookup(entry.Method) is not MethodReference method)
                        {
                            return null;
                        }
                        var constructed = new GenericInstanceMethod(method);
                        foreach (var argument in entry.DecodeSignature(this, null))
                        {
                            constructed.GenericArguments.Add(argument);
                        }
                        return constructed;
                    }

                    public TypeReference GetTypeFromReference(Metadata.MetadataReader metadata, Metadata.TypeReferenceHandle handle, byte kind)
                    {
                        var entry = metadata.GetTypeReference(handle);
                        var name = metadata.GetString(entry.Name);
                        var ns = metadata.GetString(entry.Namespace);
                        var parent = entry.ResolutionScope;
                        var enclosing = parent.Kind == Metadata.HandleKind.TypeReference
                            ? GetTypeFromReference(metadata, (Metadata.TypeReferenceHandle)parent, 0) : null;
                        var scope = enclosing?.Scope ?? (parent.Kind == Metadata.HandleKind.AssemblyReference
                            ? ReadAssembly((Metadata.AssemblyReferenceHandle)parent) : (IMetadataScope)module);
                        string fullName = enclosing != null ? enclosing.FullName + "/" + name :
                            ns.Length == 0 ? name : ns + "." + name;
                        string assembly = scope is ModuleDefinition declaringModule
                            ? declaringModule.Assembly.Name.Name : scope.Name;
                        return catalog.FindExported(assembly, fullName) ??
                            new TypeReference(ns, name, module, scope, kind == (byte)Metadata.SignatureTypeKind.ValueType)
                            {
                                DeclaringType = enclosing
                            };
                    }

                    private AssemblyNameReference ReadAssembly(Metadata.AssemblyReferenceHandle handle)
                    {
                        var entry = reader.GetAssemblyReference(handle);
                        var assembly = new AssemblyNameReference(reader.GetString(entry.Name), entry.Version)
                        {
                            Culture = reader.GetString(entry.Culture),
                            Attributes = (AssemblyAttributes)entry.Flags
                        };
                        if (assembly.HasPublicKey)
                        {
                            assembly.PublicKey = reader.GetBlobBytes(entry.PublicKeyOrToken);
                        }
                        else
                        {
                            assembly.PublicKeyToken = reader.GetBlobBytes(entry.PublicKeyOrToken);
                        }
                        return assembly;
                    }

                    public TypeReference GetTypeFromDefinition(Metadata.MetadataReader metadata, Metadata.TypeDefinitionHandle handle, byte kind) =>
                        Lookup(handle) as TypeReference ?? throw new TypeLoadException($"Missing framework type 0x{MetadataTokens.GetToken(handle):X8}.");

                    public TypeReference GetTypeFromSpecification(Metadata.MetadataReader metadata, object? context,
                        Metadata.TypeSpecificationHandle handle, byte kind) => metadata.GetTypeSpecification(handle).DecodeSignature(this, context);

                    public TypeReference GetGenericInstantiation(TypeReference type, System.Collections.Immutable.ImmutableArray<TypeReference> arguments)
                    {
                        var constructed = new GenericInstanceType(type);
                        foreach (var argument in arguments)
                        {
                            constructed.GenericArguments.Add(argument);
                        }
                        return constructed;
                    }

                    public TypeReference GetGenericTypeParameter(object? context, int index) =>
                        GenericParameter(genericType ??= new TypeReference("", "<type>", module, module), index);

                    public TypeReference GetGenericMethodParameter(object? context, int index) =>
                        GenericParameter(genericMethod ??= new MethodReference("<method>", module.TypeSystem.Void, module.TypeSystem.Object), index);

                    private static GenericParameter GenericParameter(IGenericParameterProvider owner, int index)
                    {
                        while (owner.GenericParameters.Count <= index)
                        {
                            owner.GenericParameters.Add(new GenericParameter("T" + owner.GenericParameters.Count, owner));
                        }
                        return owner.GenericParameters[index];
                    }

                    public TypeReference GetPrimitiveType(Metadata.PrimitiveTypeCode code) => code switch
                    {
                        Metadata.PrimitiveTypeCode.Void => module.TypeSystem.Void,
                        Metadata.PrimitiveTypeCode.Boolean => module.TypeSystem.Boolean,
                        Metadata.PrimitiveTypeCode.Char => module.TypeSystem.Char,
                        Metadata.PrimitiveTypeCode.SByte => module.TypeSystem.SByte,
                        Metadata.PrimitiveTypeCode.Byte => module.TypeSystem.Byte,
                        Metadata.PrimitiveTypeCode.Int16 => module.TypeSystem.Int16,
                        Metadata.PrimitiveTypeCode.UInt16 => module.TypeSystem.UInt16,
                        Metadata.PrimitiveTypeCode.Int32 => module.TypeSystem.Int32,
                        Metadata.PrimitiveTypeCode.UInt32 => module.TypeSystem.UInt32,
                        Metadata.PrimitiveTypeCode.Int64 => module.TypeSystem.Int64,
                        Metadata.PrimitiveTypeCode.UInt64 => module.TypeSystem.UInt64,
                        Metadata.PrimitiveTypeCode.Single => module.TypeSystem.Single,
                        Metadata.PrimitiveTypeCode.Double => module.TypeSystem.Double,
                        Metadata.PrimitiveTypeCode.IntPtr => module.TypeSystem.IntPtr,
                        Metadata.PrimitiveTypeCode.UIntPtr => module.TypeSystem.UIntPtr,
                        Metadata.PrimitiveTypeCode.String => module.TypeSystem.String,
                        Metadata.PrimitiveTypeCode.Object => module.TypeSystem.Object,
                        Metadata.PrimitiveTypeCode.TypedReference => module.TypeSystem.TypedReference,
                        _ => throw new BadImageFormatException($"Unknown framework primitive {code}.")
                    };

                    public TypeReference GetSZArrayType(TypeReference element) => new ArrayType(element);

                    public TypeReference GetArrayType(TypeReference element, Metadata.ArrayShape shape)
                    {
                        var array = new ArrayType(element, shape.Rank);
                        for (int i = 0; i < shape.Rank; i++)
                        {
                            int? lower = i < shape.LowerBounds.Length ? shape.LowerBounds[i] : null;
                            int? upper = i < shape.Sizes.Length ? (lower ?? 0) + shape.Sizes[i] - 1 : null;
                            array.Dimensions[i] = new ArrayDimension(lower, upper);
                        }
                        return array;
                    }

                    public TypeReference GetByReferenceType(TypeReference element) => new ByReferenceType(element);
                    public TypeReference GetPointerType(TypeReference element) => new PointerType(element);
                    public TypeReference GetPinnedType(TypeReference element) => new PinnedType(element);
                    public TypeReference GetModifiedType(TypeReference modifier, TypeReference unmodified, bool required) =>
                        required ? new RequiredModifierType(modifier, unmodified) : new OptionalModifierType(modifier, unmodified);

                    public TypeReference GetFunctionPointerType(Metadata.MethodSignature<TypeReference> signature)
                    {
                        var pointer = new FunctionPointerType
                        {
                            ReturnType = signature.ReturnType,
                            CallingConvention = Convention(signature.Header),
                            HasThis = signature.Header.IsInstance,
                            ExplicitThis = signature.Header.HasExplicitThis
                        };
                        AddParameters(pointer, signature);
                        return pointer;
                    }

                    private static void AddParameters(IMethodSignature method, Metadata.MethodSignature<TypeReference> signature)
                    {
                        for (int i = 0; i < signature.ParameterTypes.Length; i++)
                        {
                            var parameter = signature.ParameterTypes[i];
                            method.Parameters.Add(new ParameterDefinition(i == signature.RequiredParameterCount
                                ? new SentinelType(parameter) : parameter));
                        }
                    }

                    private static MethodCallingConvention Convention(Metadata.SignatureHeader header) =>
                        (MethodCallingConvention)(header.RawValue & 0x1f);
                }
            }
        }
    }
}
