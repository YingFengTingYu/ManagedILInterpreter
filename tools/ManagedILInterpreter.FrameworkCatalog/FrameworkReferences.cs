using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

static class FrameworkReferences
{
    public static void Write(BinaryWriter writer, MetadataReader source)
    {
        var metadata = new MetadataBuilder();
        // Preserve the original coded indices in references and signature blobs. Definition
        // lookups use the compact image's token map. The definition rows here carry only
        // their original signatures and have no method bodies or initialization data.
        metadata.AddModule(0, metadata.GetOrAddString("<Module>"), default, default, default);
        foreach (var handle in source.AssemblyReferences)
        {
            var assembly = source.GetAssemblyReference(handle);
            metadata.AddAssemblyReference(String(assembly.Name), assembly.Version, String(assembly.Culture),
                Blob(assembly.PublicKeyOrToken), assembly.Flags, default);
        }
        for (int row = 1; row <= source.GetTableRowCount(TableIndex.ModuleRef); row++)
        {
            var module = source.GetModuleReference(MetadataTokens.ModuleReferenceHandle(row));
            metadata.AddModuleReference(String(module.Name));
        }
        foreach (var handle in source.TypeReferences)
        {
            var reference = source.GetTypeReference(handle);
            metadata.AddTypeReference(reference.ResolutionScope, String(reference.Namespace), String(reference.Name));
        }
        foreach (var handle in source.FieldDefinitions)
        {
            metadata.AddFieldDefinition(default, default, Blob(source.GetFieldDefinition(handle).Signature));
        }
        foreach (var handle in source.MethodDefinitions)
        {
            metadata.AddMethodDefinition(default, default, default, Blob(source.GetMethodDefinition(handle).Signature),
                -1, MetadataTokens.ParameterHandle(1));
        }
        for (int row = 1; row <= source.GetTableRowCount(TableIndex.TypeSpec); row++)
        {
            var specification = source.GetTypeSpecification(MetadataTokens.TypeSpecificationHandle(row));
            metadata.AddTypeSpecification(Blob(specification.Signature));
        }
        for (int row = 1; row <= source.GetTableRowCount(TableIndex.StandAloneSig); row++)
        {
            var signature = source.GetStandaloneSignature(MetadataTokens.StandaloneSignatureHandle(row));
            metadata.AddStandaloneSignature(Blob(signature.Signature));
        }
        foreach (var handle in source.MemberReferences)
        {
            var member = source.GetMemberReference(handle);
            metadata.AddMemberReference(member.Parent, String(member.Name), Blob(member.Signature));
        }
        for (int row = 1; row <= source.GetTableRowCount(TableIndex.MethodSpec); row++)
        {
            var specification = source.GetMethodSpecification(MetadataTokens.MethodSpecificationHandle(row));
            metadata.AddMethodSpecification(specification.Method, Blob(specification.Signature));
        }

        var image = new BlobBuilder();
        new MetadataRootBuilder(metadata).Serialize(image, 0, 0);
        writer.Write(image.Count);
        foreach (var segment in image.GetBlobs())
        {
            writer.Write(segment.GetBytes().AsSpan());
        }
        return;

        StringHandle String(StringHandle handle) => metadata.GetOrAddString(source.GetString(handle));
        BlobHandle Blob(BlobHandle handle) => metadata.GetOrAddBlob(source.GetBlobContent(handle));
    }
}
