using System.Globalization;
using ManagedILInterpreter;
var samples = CultureInfo.GetCultures(CultureTypes.AllCultures).Select(c => c.Name)
    .Concat(["", "en", "EN-us", "en-GB", "zh-CHS", "zh-CHT", "zh-Hans", "zh-Hant", "zh-Hans-CN", "zh-CN", "zh-TW",
        "es-ES_tradnl", "de-DE_phoneb", "en-US-posix", "en-US-u-nu-arab", "en-US-u-co-phonebk", "zh-CN-u-co-pinyin",
        "abc-XY", "qq-DoesNotExist", "en-XX", "fake-culture", "not_a_culture!!!", "  en-US", null])
    .Distinct().ToArray();
int count = 0, notEqual = 0, legacyDiff = 0;
foreach (string? name in samples)
foreach (bool predefined in new[] { true, false })
{
    object a = Outcome(() => CultureInfo.GetCultureInfo(name!, predefined));
    object b = Outcome(() => PortableCultureOverload.GetCultureInfo(name!, predefined));
    if (!Equals(a, b) && ++notEqual <= 20) Console.Error.WriteLine($"{name ?? "<null>"}/{predefined}: [{a}] != [{b}]");
    if (name is not null)
    {
        object legacy = Outcome(() => PortableCultureOverload.GetFromLegacyHost(name, predefined));
        if (!Equals(a, legacy) && ++legacyDiff <= 20)
            Console.WriteLine($"Older inventory vs newer API: {name}/{predefined}: [{a}] != [{legacy}]");
    }
    count++;
}
foreach (string valid in new[] { "en-US", "fr-FR", "zh-CN", "ja-JP", "tr-TR" })
{
    if (!PortableCultureOverload.GetFromLegacyHost(valid, true).IsReadOnly)
        throw new InvalidOperationException($"Culture cache returned a mutable value: {valid}");
}
if (Outcome(() => PortableCultureOverload.GetFromLegacyHost("fake-culture", true)) is not ValueTuple<Type, string>)
    throw new InvalidOperationException("Older inventory fallback accepted a made-up name.");
Console.WriteLine($"Culture overload: {count} strict checks, {notEqual} mismatches. Exploratory legacy inventory differences: {legacyDiff}.");
return notEqual == 0 ? 0 : 1;

static object Outcome(Func<CultureInfo> run)
{
    try { var value = run(); return (value.Name, value.LCID, value.IsReadOnly); }
    catch (Exception e) { return (e.GetType(), (e as ArgumentException)?.ParamName); }
}
