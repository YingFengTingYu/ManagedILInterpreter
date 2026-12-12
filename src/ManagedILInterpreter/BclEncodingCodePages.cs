using System.Text;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal partial class ManagedVm
    {
        internal bool CodePagesRegistered { get; set; }
    }

    internal static partial class ManagedBcl
    {
        private static readonly Encoding BigEndianUtf32 = new UTF32Encoding(bigEndian: true, byteOrderMark: true);

        private static bool TryEncodingCodePage(ManagedVm vm, MethodReference method, object?[] args, out object? result)
        {
            result = null;
            if (method.HasThis || method.ExplicitThis || method.CallingConvention != MethodCallingConvention.Default ||
                method.HasGenericParameters || method is MethodSpecification)
            {
                return false;
            }

            const string provider = "System.Text.EncodingProvider";
            if (method.Name == "get_Instance" && !method.HasParameters &&
                CapabilityType(method.DeclaringType, "System.Text.CodePagesEncodingProvider", "System.Text.Encoding.CodePages") &&
                CapabilityType(method.ReturnType, provider, "System.Text.Encoding"))
            {
                result = CodePagesEncodingProvider.Instance;
                return true;
            }
            if (!CapabilityType(method.DeclaringType, "System.Text.Encoding", "System.Text.Encoding") || !ValidScalarSignature(method))
            {
                return false;
            }
            if (method.FullName == "System.Void System.Text.Encoding::RegisterProvider(System.Text.EncodingProvider)")
            {
                PortableHostGuards.ThrowIfNull(args[0], nameof(provider));
                if (!ReferenceEquals(args[0], CodePagesEncodingProvider.Instance))
                {
                    throw new NotSupportedException("The mod interpreter supports local registration of the built-in code pages provider.");
                }
                vm.CodePagesRegistered = true;
                return true;
            }

            bool includeFallbacks = method.FullName ==
                "System.Text.Encoding System.Text.Encoding::GetEncoding(System.Int32,System.Text.EncoderFallback,System.Text.DecoderFallback)";
            if (!includeFallbacks && method.FullName != "System.Text.Encoding System.Text.Encoding::GetEncoding(System.Int32)")
            {
                return false;
            }

            int codepage = (int)args[0]!;
            var encoding = GetEncodingCodePage(vm, codepage);
            if (includeFallbacks)
            {
                encoding = (Encoding)encoding.Clone();
                encoding.EncoderFallback = (EncoderFallback?)args[1] ?? throw new ArgumentNullException("encoderFallback");
                encoding.DecoderFallback = (DecoderFallback?)args[2] ?? throw new ArgumentNullException("decoderFallback");
            }
            result = encoding;
            return true;
        }

        private static Encoding GetEncodingCodePage(ManagedVm vm, int codepage)
        {
            // Never consult the CLR's process-wide provider chain or register on it.
            if (vm.CodePagesRegistered && (codepage > 0 && codepage <= 65535 || codepage == 0 && vm.Profile.SystemInformation) &&
                CodePagesEncodingProvider.Instance.GetEncoding(codepage) is { } provided)
            {
                return provided;
            }

            return codepage switch
            {
                0 => Encoding.Default,
                1200 => Encoding.Unicode,
                1201 => Encoding.BigEndianUnicode,
                12000 => Encoding.UTF32,
                12001 => BigEndianUtf32,
                20127 => Encoding.ASCII,
                28591 => PortableHostTextIO.Latin1,
                65001 => Encoding.UTF8,
                < 0 or > 65535 => throw new ArgumentOutOfRangeException(nameof(codepage), "Valid values are between 0 and 65535, inclusive."),
                1 or 2 or 3 or 42 => throw new ArgumentException($"{codepage} is not a supported code page.", nameof(codepage)),
                65000 => throw new NotSupportedException("UTF-7 is disabled for mods."),
                _ => throw new NotSupportedException($"No data is available for encoding {codepage} in the mod.")
            };
        }
    }
}
