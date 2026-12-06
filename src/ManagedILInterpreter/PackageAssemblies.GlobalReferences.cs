using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Runtime.CompilerServices;
using Mono.Cecil;
using MemberReference = Mono.Cecil.MemberReference;
using MetadataToken = Mono.Cecil.MetadataToken;
using ModuleDefinition = Mono.Cecil.ModuleDefinition;
using TypeReference = Mono.Cecil.TypeReference;

namespace ManagedILInterpreter
{
    internal sealed partial class PackageAssemblies
    {
        private static class CecilGlobalReferenceFields
        {
            internal static readonly FieldInfo Reader = typeof(ModuleDefinition).GetField("reader", BindingFlags.Instance | BindingFlags.NonPublic)!;
            internal static readonly FieldInfo Context = Type.GetType("Mono.Cecil.MetadataReader, Mono.Cecil", throwOnError: true)!
                .GetField("context", BindingFlags.Instance | BindingFlags.NonPublic)!;
            internal static readonly FieldInfo Metadata = typeof(ModuleDefinition).GetField("MetadataSystem", BindingFlags.Instance | BindingFlags.NonPublic)!;
        }

        private static void PrepareGlobalReferences(ModuleDefinition module, MetadataReader metadata)
        {
            if (metadata.GetTableRowCount(TableIndex.ModuleRef) == 0) return;

            foreach (var handle in metadata.MemberReferences)
            {
                var row = metadata.GetMemberReference(handle);
                if (row.Parent.Kind != HandleKind.ModuleReference) continue;

                int index = MetadataTokens.GetRowNumber(row.Parent) - 1;
                if ((uint)index >= (uint)module.ModuleReferences.Count)
                    throw new BadImageFormatException($"Invalid global member scope in module '{module.Name}'.");

                // Cecil 0.11.6 rejects MemberRefParent=ModuleRef. Use its signature decoder
                // and publish a reference to the target <Module> under the original token.
                var owner = new TypeReference(string.Empty, "<Module>", module, module.ModuleReferences[index]);
                var reader = CecilGlobalReferenceFields.Reader.GetValue(module)!;
                var context = CecilGlobalReferenceFields.Context;
                var previous = context.GetValue(reader);
                MemberReference member;
                try
                {
                    context.SetValue(reader, owner);
                    member = DecodeCecilMemberReference(reader, (uint)MetadataTokens.GetHeapOffset(row.Signature), owner);
                }
                finally
                {
                    context.SetValue(reader, previous);
                }

                member.Name = metadata.GetString(row.Name);
                int number = MetadataTokens.GetRowNumber(handle);
                member.MetadataToken = new MetadataToken(TokenType.MemberRef, number);
                ref var references = ref CecilMemberReferences(CecilGlobalReferenceFields.Metadata.GetValue(module)!);
                (references ??= new MemberReference[metadata.MemberReferences.Count])[number - 1] = member;
            }
        }

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ReadMemberReferenceSignature")]
        private static extern MemberReference DecodeCecilMemberReference(
            [UnsafeAccessorType("Mono.Cecil.MetadataReader, Mono.Cecil")] object reader, uint signature, TypeReference owner);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "MemberReferences")]
        private static extern ref MemberReference?[]? CecilMemberReferences(
            [UnsafeAccessorType("Mono.Cecil.MetadataSystem, Mono.Cecil")] object metadata);
    }
}
