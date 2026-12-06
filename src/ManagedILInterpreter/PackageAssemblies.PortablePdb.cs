using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using MethodDefinition = Mono.Cecil.MethodDefinition;
using ModuleDefinition = Mono.Cecil.ModuleDefinition;

namespace ManagedILInterpreter
{
    internal sealed partial class PackageAssemblies
    {
        private readonly Dictionary<ModuleDefinition, MetadataReaderProvider> symbols = [];

        private bool AttachSymbols(ModuleDefinition module, ReadOnlyMemory<byte> pdb)
        {
            MetadataReaderProvider? provider = null;
            try
            {
                provider = MetadataReaderProvider.FromPortablePdbStream(OpenImageStream(pdb));
                var reader = provider.GetMetadataReader();
                if (reader.DebugMetadataHeader is not { Id.Length: 20 } header)
                {
                    return false;
                }

                var id = new BlobContentId(header.Id);
                var matches = ReadImage(module, pe => pe.GetMetadataReader().GetTableRowCount(TableIndex.MethodDef) ==
                    reader.MethodDebugInformation.Count && pe.ReadDebugDirectory().Any(entry =>
                        entry.IsPortableCodeView && entry.Stamp == id.Stamp && pe.ReadCodeViewDebugDirectoryData(entry) is { Age: 1 } cv && cv.Guid == id.Guid));
                if (!matches)
                {
                    return false;
                }

                symbols.Add(module, provider);
                provider = null;
                return true;
            }
            catch (BadImageFormatException) { return false; }
            finally { provider?.Dispose(); }
        }

        internal GuestStackFrame SourceFrame(GuestStackFrame frame, Func<bool> readPoint)
        {
            if (frame.Offset < 0 || frame.Method is not MethodDefinition method ||
                !ScopeFor(method.Module).symbols.TryGetValue(method.Module, out var provider))
            {
                return frame;
            }

            try
            {
                var reader = provider.GetMetadataReader();
                var info = reader.GetMethodDebugInformation(MetadataTokens.MethodDebugInformationHandle((int)method.MetadataToken.RID));
                SequencePoint? found = null;
                foreach (var point in info.GetSequencePoints())
                {
                    if (!readPoint())
                    {
                        return frame;
                    }

                    if (point.Offset > frame.Offset)
                    {
                        break;
                    }

                    if (!point.IsHidden)
                    {
                        found = point;
                    }
                }
                if (found is not { } visible || visible.Document.IsNil)
                {
                    return frame;
                }

                string path = reader.GetString(reader.GetDocument(visible.Document).Name);
                return frame with { File = path, Line = visible.StartLine, Column = visible.StartColumn };
            }
            catch (BadImageFormatException) { return frame; }
        }
    }
}
