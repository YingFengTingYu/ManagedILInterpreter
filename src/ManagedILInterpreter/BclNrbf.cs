using System.Runtime.Serialization;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        internal const string FormatterType = "System.Runtime.Serialization.Formatters.Binary.BinaryFormatter";
        private const string Core4 = "mscorlib, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089";
        private const string String4 = "[System.String, " + Core4 + "]";
        private const string Dict4 = DictionaryName + "[" + String4 + "," + String4 + "]";
        private const string Pair4 = PairName + "[" + String4 + "," + String4 + "]";
        private const string Comparer4 = "System.Collections.Generic.GenericEqualityComparer`1[" + String4 + "]";
        private const int MaxNrbfBytes = 262_144;
        private const int MaxNrbfRecords = 4096;
        private sealed record GuestFormatter(TypeReference Type) : IFrameworkValue;

        internal static bool IsNrbfMethod(MethodReference site) =>
            site.HasThis && !site.HasGenericParameters && site.CallingConvention == MethodCallingConvention.Default &&
            PackageAssemblies.IsFramework(PackageAssemblies.Scope(site.DeclaringType)) && site.FullName is
                "System.Void System.Runtime.Serialization.Formatters.Binary.BinaryFormatter::.ctor()" or
                "System.Void System.Runtime.Serialization.Formatters.Binary.BinaryFormatter::Serialize(System.IO.Stream,System.Object)" or
                "System.Object System.Runtime.Serialization.Formatters.Binary.BinaryFormatter::Deserialize(System.IO.Stream)";

        private static bool TryNrbf(ManagedVm vm, MethodReference site, object? target, object?[] args, bool construct, out object? result)
        {
            result = null;
            if (construct && site.Name == ".ctor")
            {
                result = new GuestFormatter(site.DeclaringType);
                return true;
            }
            if (target is not GuestFormatter || args.Length == 0)
            {
                return false;
            }

            if (args[0] is not MemoryBuffer buffer)
            {
                throw new NotSupportedException("NRBF requires a mod MemoryStream.");
            }

            if (site.Name == "Deserialize")
            {
                result = new NrbfReader(vm, site.Module).Read(buffer.Stream);
                return true;
            }
            if (site.Name != "Serialize")
            {
                return false;
            }

            using var staged = new MemoryStream();
            new NrbfWriter(vm, staged).Write(args[1] ?? throw new ArgumentNullException("graph"));
            CheckWrite(buffer.Stream, (int)staged.Length);
            staged.WriteTo(buffer.Stream);
            return true;
        }

        private static bool StringMap(TypeReference type) => type is GenericInstanceType { GenericArguments.Count: 2 } map &&
            OpenName(type) == DictionaryName && ScalarPlatformType(type) &&
            map.GenericArguments.All(t => t.MetadataType == MetadataType.String);

        private static FieldDefinition[] NrbfFields(ManagedVm vm, TypeDefinition definition)
        {
            if (!definition.IsSerializable || definition.IsAbstract || definition.HasGenericParameters ||
                definition.IsValueType || definition.BaseType?.MetadataType != MetadataType.Object ||
                definition.Methods.Any(m =>
                    m.IsVirtual && m.Name == "Finalize" && !m.HasParameters ||
                    m.Overrides.Any(o => o.Name == "Finalize" && o.DeclaringType.MetadataType == MetadataType.Object) ||
                    m.CustomAttributes.Any(a =>
                    a.AttributeType.Namespace == "System.Runtime.Serialization" && a.AttributeType.Name is
                        "OnSerializingAttribute" or "OnSerializedAttribute" or "OnDeserializingAttribute" or "OnDeserializedAttribute")))
            {
                throw new SerializationException($"Unsupported NRBF guest class '{definition.FullName}'.");
            }

            if (definition.HasInterfaces)
            {
                foreach (var contract in new[] { "ISerializable", "IObjectReference", "IDeserializationCallback" })
                {
                    var type = new TypeReference("System.Runtime.Serialization", contract, definition.Module, definition.Module.TypeSystem.CoreLibrary);
                    if (vm.IsGuestAssignable(definition, type))
                    {
                        throw new SerializationException($"Unsupported NRBF callback '{contract}'.");
                    }
                }
            }
            if (definition.Fields.Count > 256)
            {
                throw new VmLimitException("NRBF class exceeds the field limit.");
            }

            return definition.Fields.Where(f => !f.IsStatic && !f.IsNotSerialized).ToArray();
        }
    }
}
