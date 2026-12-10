using System.Runtime.CompilerServices;
using Mono.Cecil;
using AssemblyName = System.Reflection.AssemblyName;

namespace ManagedILInterpreter
{
    internal sealed partial class PackageAssemblies
    {
        private sealed class EmitModule
        {
            internal readonly Dictionary<int, IMetadataTokenProvider> Tokens = [];
            internal readonly Dictionary<TokenType, uint> Rows = [];
        }

        private static readonly ConditionalWeakTable<ModuleDefinition, EmitModule> emitModules = new();
        private int emittedRows;
        private AssemblyDefinition? anonymousMethods;
        private int anonymousMethodCount;

        internal static bool IsEmitModule(ModuleDefinition module) => emitModules.TryGetValue(module, out _);
        internal static IMetadataTokenProvider? LookupEmitToken(ModuleDefinition module, int token) =>
            emitModules.TryGetValue(module, out var state) ? state.Tokens.GetValueOrDefault(token) : null;

        internal AssemblyDefinition NewEmitAssembly(AssemblyName identity)
        {
            var name = identity.Name;
            ArgumentException.ThrowIfNullOrEmpty(name);
            if (IsReservedName(name) || name == "FSharp.Core" || FindBinding(name) != null)
                throw new ArgumentException($"Reserved or already loaded assembly name '{name}'.");
            if (identity.GetPublicKey() is { Length: > 0 } || identity.GetPublicKeyToken() is { Length: > 0 })
                throw new NotSupportedException("Strong-named dynamic assemblies are unavailable.");

            var definition = new AssemblyNameDefinition(name, identity.Version ?? UnspecifiedVersion) { Culture = identity.CultureName };
            var assembly = AssemblyDefinition.CreateAssembly(definition, "RefEmit_InMemoryManifestModule",
                new ModuleParameters { Kind = ModuleKind.Dll, AssemblyResolver = this });
            var module = assembly.MainModule;
            if (framework?.Find("System.Private.CoreLib") is { } coreImage)
                module.AssemblyReferences.Add(AssemblyNameReference.Parse(coreImage.Identity));
            emitModules.Add(module, new());
            AllocateEmitToken(module.Types[0]);
            types.Add((name, module.Types[0].FullName), module.Types[0]);
            assemblies.Add(name, assembly);
            return assembly;
        }

        internal TypeDefinition NewEmitType(ModuleDefinition module, string fullName, TypeAttributes attributes, TypeReference? parent)
        {
            ArgumentException.ThrowIfNullOrEmpty(fullName);
            if (fullName.IndexOf('\0') >= 0 || fullName.Length > 1023) throw new ArgumentException("Invalid emitted type name.");
            var key = (module.Assembly.Name.Name, fullName);
            if (types.ContainsKey(key) || fullName == "<Module>") throw new ArgumentException($"Duplicate type '{fullName}'.");
            int dot = fullName.LastIndexOf('.');
            var type = new TypeDefinition(dot < 0 ? "" : fullName[..dot], fullName[(dot + 1)..], attributes, parent);
            module.Types.Add(type);
            AllocateEmitToken(type);
            types.Add(key, type);
            return type;
        }

        internal TypeDefinition NewDynamicMethodOwner()
        {
            anonymousMethods ??= NewEmitAssembly(new AssemblyName($"WindDynamicMethods_{Guid.NewGuid():N}"));
            var module = anonymousMethods.MainModule;
            return NewEmitType(module, $"DynamicMethod_{++anonymousMethodCount}", TypeAttributes.NotPublic, module.TypeSystem.Object);
        }

        internal void AllocateEmitToken(IMetadataTokenProvider member)
        {
            ModuleDefinition? module = member switch
            {
                MemberReference m => m.Module,
                ParameterDefinition p => (p.Method as MethodReference)?.Module,
                MethodReturnType r => (r.Method as MethodReference)?.Module,
                _ => null
            };
            if (module == null || !emitModules.TryGetValue(module, out var state))
                throw new InvalidOperationException("Metadata must belong to an emitted module.");
            EnsureEmitTokenCapacity(1);
            TokenType table = member.MetadataToken.TokenType;
            uint rid = state.Rows.GetValueOrDefault(table) + 1;
            var token = new MetadataToken(table, rid);
            state.Rows[table] = rid;
            member.MetadataToken = token;
            state.Tokens.Add(token.ToInt32(), member);
            emittedRows++;
        }

        internal void EnsureEmitTokenCapacity(int count)
        {
            if (count > 65_536 - emittedRows) throw new VmLimitException("The mod exceeded its dynamic metadata budget.");
        }
    }
}
