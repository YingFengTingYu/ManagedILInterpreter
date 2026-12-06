using System.Globalization;
using System.Runtime.CompilerServices;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private static readonly ConditionalWeakTable<CultureInfo, CultureInfo> MonoCultures = new();

        // A player can omit ICU and reject all named CultureInfo constructors. Use the numeric
        // profile's own four locale identities over an invariant base in that configuration.
        private sealed class BundledCulture(string name, int id, bool useOverrides) : CultureInfo("", useOverrides)
        {
            public override string Name => name;
            public override int LCID => id;
            public override bool IsNeutralCulture => name is "en" or "zh";
        }

        private static readonly Dictionary<string, CultureInfo> BundledCultures = new(StringComparer.OrdinalIgnoreCase)
        {
            ["en"] = CultureInfo.ReadOnly(new BundledCulture("en", 0x0009, false)),
            ["en-US"] = CultureInfo.ReadOnly(new BundledCulture("en-US", 0x0409, false)),
            ["zh"] = CultureInfo.ReadOnly(new BundledCulture("zh", 0x7804, false)),
            ["zh-CN"] = CultureInfo.ReadOnly(new BundledCulture("zh-CN", 0x0804, false))
        };

        private static bool TryGetMonoCulture(ManagedVm vm, MethodReference method, object? target, object?[] args, bool construct, out object? result)
        {
            try { return TryGeneratedScalar(vm, method, target, args, construct, out result); }
            catch (CultureNotFoundException)
            {
                switch (method.FullName)
                {
                    case "System.Void System.Globalization.CultureInfo::.ctor(System.String)" or
                        "System.Void System.Globalization.CultureInfo::.ctor(System.Int32)" or
                        "System.Void System.Globalization.CultureInfo::.ctor(System.String,System.Boolean)" or
                        "System.Void System.Globalization.CultureInfo::.ctor(System.Int32,System.Boolean)" when construct:
                    case "System.Globalization.CultureInfo System.Globalization.CultureInfo::GetCultureInfo(System.String)" or
                        "System.Globalization.CultureInfo System.Globalization.CultureInfo::GetCultureInfo(System.Int32)" or
                        "System.Globalization.CultureInfo System.Globalization.CultureInfo::GetCultureInfo(System.String,System.Boolean)" or
                        "System.Globalization.CultureInfo System.Globalization.CultureInfo::CreateSpecificCulture(System.String)" when !method.HasThis:
                        string? name = args[0] is string text ? text : args[0] is int id
                            ? BundledCultures.Values.FirstOrDefault(c => c.LCID == id)?.Name : null;
                        if (name == null || !BundledCultures.TryGetValue(name, out var bundled))
                        {
                            throw;
                        }

                        if (method.Name == "CreateSpecificCulture" && bundled.IsNeutralCulture)
                        {
                            bundled = BundledCultures[bundled.Name == "en" ? "en-US" : "zh-CN"];
                        }

                        result = construct || method.Name == "CreateSpecificCulture"
                                                    ? new BundledCulture(bundled.Name, bundled.LCID, args.Length == 1 || args[1] is true) : bundled;
                        return true;
                    default: throw;
                }
            }
        }

        private static CultureInfo MonoCulture(CultureInfo original)
        {
            // These are the four entries in LeanCLR 71e023b system_globalization_culturedata.cpp.
            // CultureInfo.Name is canonical, including when looked up by LCID or returned as Parent.
            if (original.Name is not ("en" or "en-US" or "zh" or "zh-CN"))
            {
                return original;
            }

            return MonoCultures.GetValue(original, static source =>
                        {
                            var culture = (CultureInfo)source.Clone();
                            var number = culture.NumberFormat;
                            bool chinese = source.Name is "zh" or "zh-CN";
                            number.NumberDecimalDigits = number.CurrencyDecimalDigits = 2;
                            number.NumberDecimalSeparator = number.CurrencyDecimalSeparator = ".";
                            number.NumberGroupSeparator = number.CurrencyGroupSeparator = ",";
                            number.NumberGroupSizes = [3];
                            number.CurrencyGroupSizes = [3];
                            number.NumberNegativePattern = 1;
                            number.CurrencyNegativePattern = chinese ? 2 : 0;
                            number.CurrencyPositivePattern = 0;
                            number.NegativeSign = "-";
                            number.PositiveSign = "+";
                            number.CurrencySymbol = source.Name switch { "zh" => "\u00a5", "zh-CN" => "\uffe5", _ => "$" };
                            number.NaNSymbol = "NaN";
                            number.PositiveInfinitySymbol = "Infinity";
                            number.NegativeInfinitySymbol = "-Infinity";
                            number.PercentPositivePattern = number.PercentNegativePattern = chinese ? 1 : 0;
                            number.PercentSymbol = "%";
                            number.PerMilleSymbol = chinese ? "\u0609" : "\u2030";
                            return source.IsReadOnly ? CultureInfo.ReadOnly(culture) : culture;
                        });
        }
    }
}
