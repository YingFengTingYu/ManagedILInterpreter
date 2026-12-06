using System.Globalization;
using System.Text;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal sealed partial record RuntimeProfile
    {
        public bool InvariantGlobalization { get; init; }
        internal CultureInfo CurrentCulture => InvariantGlobalization ? CultureInfo.InvariantCulture : CultureInfo.CurrentCulture;
    }

    internal static partial class ManagedBcl
    {
        private static bool TryInvariantCulture(ManagedVm vm, MethodReference method, object?[] args, bool construct, out object? result)
        {
            result = null;
            switch (method.FullName)
            {
                case "System.Globalization.CultureInfo System.Globalization.CultureInfo::get_CurrentCulture()" or
                    "System.Globalization.CultureInfo System.Globalization.CultureInfo::get_CurrentUICulture()" when !method.HasThis:
                    result = CultureInfo.InvariantCulture;
                    return true;
                case "System.Globalization.CultureInfo[] System.Globalization.CultureInfo::GetCultures(System.Globalization.CultureTypes)" when !method.HasThis:
                    var types = (int)args[0]!;
                    if (types <= 0 || (types & ~127) != 0)
                    {
                        throw new ArgumentOutOfRangeException("types");
                    }

                    result = vm.TrackScalarArray((ArrayType)method.ReturnType, new[] { CultureInfo.InvariantCulture });
                    return true;
                case "System.Void System.Globalization.CultureInfo::.ctor(System.String)" or
                    "System.Void System.Globalization.CultureInfo::.ctor(System.String,System.Boolean)" or
                    "System.Void System.Globalization.CultureInfo::.ctor(System.Int32)" or
                    "System.Void System.Globalization.CultureInfo::.ctor(System.Int32,System.Boolean)" when construct:
                case "System.Globalization.CultureInfo System.Globalization.CultureInfo::GetCultureInfo(System.String)" or
                    "System.Globalization.CultureInfo System.Globalization.CultureInfo::GetCultureInfo(System.String,System.Boolean)" or
                    "System.Globalization.CultureInfo System.Globalization.CultureInfo::GetCultureInfo(System.String,System.String)" or
                    "System.Globalization.CultureInfo System.Globalization.CultureInfo::GetCultureInfo(System.Int32)" or
                    "System.Globalization.CultureInfo System.Globalization.CultureInfo::CreateSpecificCulture(System.String)" when !method.HasThis:
                    // Let the real overload handle nulls, cached instances, useUserOverride and invalid LCIDs.
                    for (int i = 0; i < args.Length; i++)
                    {
                        if (args[i] is string { Length: > 0 } name)
                        {
                            throw new CultureNotFoundException("name", name, "Only the invariant culture is supported.");
                        }

                        if (args[i] is int id && id > 0 && id != CultureInfo.InvariantCulture.LCID)
                        {
                            throw new CultureNotFoundException("culture", id, "Only the invariant culture is supported.");
                        }
                    }
                    break;
            }
            return false;
        }

        private static StringComparison InvariantComparison(StringComparison comparison) => comparison switch
        {
            StringComparison.CurrentCulture or StringComparison.InvariantCulture => StringComparison.Ordinal,
            StringComparison.CurrentCultureIgnoreCase or StringComparison.InvariantCultureIgnoreCase => StringComparison.OrdinalIgnoreCase,
            _ => comparison
        };

        private static string InvariantNormalize(string text, NormalizationForm form = NormalizationForm.FormC)
        {
            if (form is not (NormalizationForm.FormC or NormalizationForm.FormD or NormalizationForm.FormKC or NormalizationForm.FormKD))
            {
                throw new ArgumentException("Invalid normalization form.", nameof(form));
            }

            return text;
        }
    }
}
