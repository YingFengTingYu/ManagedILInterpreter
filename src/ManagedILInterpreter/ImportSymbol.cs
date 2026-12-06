using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal readonly record struct ImportSymbol(string LibraryOrAssembly, string? DeclaringType, string Member, string Signature)
    {
        internal static string StructKey(string assembly, string name) => $"[{assembly.Length}]{assembly}{name}";
        internal static string ReferenceKey(string direction, string element) => $"&{direction}:{element}";

        internal static string SignatureKey(string result, IEnumerable<string> parameters) =>
            string.Concat(parameters.Prepend(result).Select(p => p.Length + ":" + p));

        internal static ImportSymbol? Read(MethodDefinition method, out bool requiresRegistration)
        {
            requiresRegistration = false;
            if (!method.IsStatic || method.HasGenericParameters || method.DeclaringType.HasGenericParameters ||
                method.CallingConvention != MethodCallingConvention.Default || method.MethodReturnType.HasMarshalInfo ||
                method.Parameters.Any(p => p.HasMarshalInfo))
            {
                return null;
            }
            var result = TypeKey(method.ReturnType, true, ref requiresRegistration);
            if (result == null)
            {
                return null;
            }

            var parameters = new string[method.Parameters.Count];
            for (int i = 0; i < parameters.Length; i++)
            {
                var parameter = method.Parameters[i];
                var address = parameter.ParameterType as ByReferenceType;
                if (address != null && (!method.IsInternalCall || method.IsPInvokeImpl))
                {
                    return null;
                }
                var key = TypeKey(address?.ElementType ?? parameter.ParameterType, false, ref requiresRegistration);
                if (key == null)
                {
                    return null;
                }

                if (address != null)
                {
                    requiresRegistration = true;
                    var kind = parameter.IsIn == parameter.IsOut ? "Ref" :
                        parameter.IsIn ? "In" : "Out";
                    key = ReferenceKey(kind, key);
                }
                parameters[i] = key;
            }
            var signature = SignatureKey(result, parameters);
            if (method.IsInternalCall)
            {
                if (method.IsPInvokeImpl || method.IsUnmanaged)
                {
                    return null;
                }
                return new(method.Module.Assembly.Name.FullName, method.DeclaringType.FullName, method.Name, signature);
            }
            if (method.IsPInvokeImpl && method.PInvokeInfo is { SupportsLastError: false } pinvoke)
            {
                return new(pinvoke.Module.Name, null, pinvoke.EntryPoint, signature);
            }
            return null;
        }

        private static string? TypeKey(TypeReference type, bool allowVoid, ref bool usesStructure)
        {
            if (type is TypeSpecification or GenericParameter)
            {
                return null;
            }

            var scope = PackageAssemblies.Scope(type);
            if (PackageAssemblies.IsFramework(scope))
            {
                return type.MetadataType is MetadataType.Boolean or MetadataType.String or MetadataType.Byte or MetadataType.SByte or
                            MetadataType.Int16 or MetadataType.UInt16 or MetadataType.Int32 or MetadataType.UInt32 or MetadataType.Int64 or
                            MetadataType.UInt64 or MetadataType.Single or MetadataType.Double || allowVoid && type.MetadataType == MetadataType.Void ? type.FullName : null;
            }

            if (!type.IsValueType || type.HasGenericParameters)
            {
                return null;
            }

            usesStructure = true;
            return StructKey(scope.FullName, type.FullName);
        }
    }
}
