using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal sealed partial record RuntimeProfile
    {
        public bool MonoCompatibility { get; init; }
    }

    internal static partial class ManagedBcl
    {
        // Mono searches backward starting on the supplied character. An empty needle
        // matches there, including for an empty search window.
        private static bool TryMonoEmptyLastIndex(MethodReference method, string source, object?[] args, out object? result)
        {
            result = null;
            if (method.Name != "LastIndexOf" || method.DeclaringType.MetadataType != MetadataType.String ||
                !method.HasThis || method.HasGenericParameters || method.ReturnType.MetadataType != MetadataType.Int32 ||
                args is not ["", ..] || method.Parameters[0].ParameterType.MetadataType != MetadataType.String)
            {
                return false;
            }

            var parameters = method.Parameters;
            bool hasComparison = parameters[^1].ParameterType.FullName == "System.StringComparison" &&
                PackageAssemblies.IsFramework(PackageAssemblies.Scope(parameters[^1].ParameterType));
            int indices = parameters.Count - 1 - (hasComparison ? 1 : 0);
            if (indices > 2 || indices >= 1 && parameters[1].ParameterType.MetadataType != MetadataType.Int32 ||
                indices == 2 && parameters[2].ParameterType.MetadataType != MetadataType.Int32)
            {
                return false;
            }

            int startIndex = indices >= 1 ? (int)args[1]! : source.Length - 1;
            int count = indices == 2 ? (int)args[2]! : unchecked(startIndex + 1);
            if (indices == 2 && !hasComparison && count < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(count));
            }

            if (source.Length == 0 && startIndex is -1 or 0)
            {
                result = 0;
                return true;
            }
            if ((uint)startIndex > (uint)source.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(startIndex));
            }

            if (startIndex == source.Length)
            {
                startIndex--;
                if (count > 0)
                {
                    count--;
                }
            }
            if (count < 0 || count > (long)startIndex + 1)
            {
                throw new ArgumentOutOfRangeException(nameof(count));
            }

            result = startIndex;
            return true;
        }
    }
}
