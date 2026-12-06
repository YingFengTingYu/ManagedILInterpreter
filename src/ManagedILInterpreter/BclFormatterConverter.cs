using System.Globalization;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const string FormatterConverterName = "System.Runtime.Serialization.FormatterConverter";
        private const string FormatterConverterInterface = "System.Runtime.Serialization.IFormatterConverter";
        private sealed class GuestFormatterConverter(TypeReference type) : IFrameworkValue
        {
            public TypeReference Type { get; } = type;
        }

        private static bool TryFormatterConverter(MethodReference method, object? target, object?[] args, bool construct, out object? result)
        {
            result = null;
            if (!method.HasThis || method.HasGenericParameters ||
                method.DeclaringType.FullName is not (FormatterConverterName or FormatterConverterInterface))
            {
                return false;
            }

            if (construct && method.DeclaringType.FullName == FormatterConverterName && method.Name == ".ctor" && args.Length == 0)
            {
                result = new GuestFormatterConverter(method.DeclaringType);
                return true;
            }
            if (target is not GuestFormatterConverter || method.Parameters.Count == 0 || method.Parameters[0].ParameterType.MetadataType != MetadataType.Object)
            {
                return false;
            }

            var culture = CultureInfo.InvariantCulture;
            if (method.Name == "Convert" && args is [var input, var destination] && method.ReturnType.MetadataType == MetadataType.Object)
            {
                ArgumentNullException.ThrowIfNull(input, "value");
                if (method.Parameters[1].ParameterType.FullName == "System.TypeCode" && destination is int code)
                {
                    result = Convert.ChangeType(input, (TypeCode)code, culture);
                }
                else if (method.Parameters[1].ParameterType.FullName == "System.Type")
                {
                    ArgumentNullException.ThrowIfNull(destination, "type");
                    if (destination is not BclType type || !ScalarPlatformType(type.Metadata) ||
                        !Enum.TryParse<TypeCode>(type.Metadata.Name, out var targetCode) || type.Metadata.Namespace != "System")
                    {
                        throw new InvalidCastException("Formatter conversion requires a supported scalar type.");
                    }

                    result = Convert.ChangeType(input, targetCode, culture);
                }
                else
                {
                    return false;
                }

                return true;
            }
            if (args.Length != 1 || !method.Name.StartsWith("To", StringComparison.Ordinal) ||
                method.ReturnType.FullName != "System." + method.Name[2..] ||
                !Enum.TryParse<TypeCode>(method.Name.AsSpan(2), out var scalar) || scalar is TypeCode.Empty or TypeCode.DBNull or TypeCode.Object)
            {
                return false;
            }

            ArgumentNullException.ThrowIfNull(args[0], "value");
            result = Convert.ChangeType(args[0], scalar, culture);
            return true;
        }
    }
}
