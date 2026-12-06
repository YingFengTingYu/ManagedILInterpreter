using Mono.Cecil;
using Mono.Cecil.Cil;

// The resolver is scoped to the pinned runtime pack. Its assemblies are treated as metadata inputs.
sealed class FrameworkCatalog : IAssemblyResolver
{
    private readonly Dictionary<string, AssemblyDefinition> assemblies = new(StringComparer.OrdinalIgnoreCase);

    public FrameworkCatalog(string runtime)
    {
        foreach (var path in Directory.EnumerateFiles(runtime, "*.dll").Order(StringComparer.Ordinal))
        {
            var assembly = AssemblyDefinition.ReadAssembly(path, new ReaderParameters { AssemblyResolver = this });
            assemblies.Add(assembly.Name.Name, assembly);
        }

    }

    public void Write(BinaryWriter writer)
    {
        var collisions = assemblies.Values.SelectMany(a => a.MainModule.GetTypes()).Where(t => t.MetadataToken.RID != 1)
            .GroupBy(t => t.FullName, StringComparer.Ordinal).Where(g => g.Skip(1).Any())
            .Select(g => g.Key).Order(StringComparer.Ordinal).ToArray();
        writer.Write(collisions.Length);
        foreach (var name in collisions) writer.Write(name);
        writer.Write(assemblies.Count);
        foreach (var source in assemblies.Values)
        {
            using var image = new FrameworkAssembly(source);
            // Cecil creates the CLI module pseudo-type itself. Reflection can enumerate
            // every other definition, including private nested and compiler-generated types.
            foreach (var type in source.MainModule.GetTypes().Where(t => t.MetadataToken.RID != 1))
            {
                image.Declare(type);
            }
            image.Write(writer);
        }
        var module = assemblies["System.Private.CoreLib"].MainModule.GetType("System.Reflection.Module");
        var initializer = module.Methods.Single(method => method.IsConstructor && method.IsStatic).Body.Instructions;
        foreach (var field in new[] { "FilterTypeName", "FilterTypeNameIgnoreCase" })
        {
            var store = initializer.Single(i => i.OpCode.Code == Code.Stsfld && i.Operand is FieldReference f && f.Name == field);
            if (store.Previous is not { OpCode.Code: Code.Newobj, Operand: MethodReference { DeclaringType.FullName: "System.Reflection.TypeFilter" },
                Previous: { OpCode.Code: Code.Ldftn, Operand: MethodDefinition target, Previous.OpCode.Code: Code.Ldsfld } })
                throw new InvalidDataException($"Unrecognized Module.{field} initializer.");
            writer.Write(target.MetadataToken.ToInt32());
        }
    }

    public AssemblyDefinition Resolve(AssemblyNameReference name) =>
        assemblies.TryGetValue(name.Name, out var assembly) ? assembly : throw new AssemblyResolutionException(name);

    public AssemblyDefinition Resolve(AssemblyNameReference name, ReaderParameters parameters) => Resolve(name);

    public void Dispose()
    {
        foreach (var assembly in assemblies.Values)
        {
            assembly.Dispose();
        }
    }
}
