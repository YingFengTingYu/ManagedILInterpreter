extern alias compat;
using System.Globalization;
using PortableCollation = compat::ManagedILInterpreter.PortableCollation;

string[] atoms = ["a", "A", "é", "e\u0301", "\u0301", "\u0300", "ö", "\uFE0F", "\u034F", "\u00AD", "\0", "ß", "ss", "ø", "Æ", "AE", "sch", "🙂", "..", "。", "王", "！", "!", "I", "i", "İ", "ı", "l", "L", "\u200D", " ", "क", "कि", "半", "Ａ", "あ", "ア", "ｱ"];
string[] tokens = atoms.Concat(atoms.Take(12).SelectMany(a => atoms.Take(12).Select(b => a + b))).ToArray();
int checks = 0, fallbackDifferences = 0;
foreach (string language in new[] { "", "en-US", "fr-FR", "de-DE", "da-DK", "tr-TR", "ja-JP", "hi-IN" })
foreach (var opt in new[] { CompareOptions.None, CompareOptions.IgnoreCase, CompareOptions.Ordinal, CompareOptions.OrdinalIgnoreCase })
{
    var info = CultureInfo.GetCultureInfo(language).CompareInfo;
    foreach (string source in tokens)
    foreach (string needle in atoms)
        Compare(source, needle, 0, info, opt);

    var random = new Random(6572);
    for (int i = 0; i < 150; i++)
    {
        string source = string.Concat(Enumerable.Range(0, random.Next(5)).Select(_ => atoms[random.Next(atoms.Length)]));
        string needle = string.Concat(Enumerable.Range(0, random.Next(1, 3)).Select(_ => atoms[random.Next(atoms.Length)]));
        Compare(source, needle, random.Next(source.Length + 1), info, opt);
    }
}

void Compare(string source, string needle, int start, CompareInfo info, CompareOptions opt)
{
    int expectedPosition = info.IndexOf(source.AsSpan(start), needle.AsSpan(), opt, out int expectedLength);
    if (expectedPosition >= 0) expectedPosition += start;
    var position = PortableCollation.IndexOf(source, needle, start, info, opt, out int length);
    if (position != expectedPosition || length != expectedLength)
        throw new Exception($"Exact collation mismatch {position}/{length} vs {expectedPosition}/{expectedLength}.");
    if (start == 0)
    {
        string? replacement = (checks & 1) == 0 ? "«X»" : null;
        var culture = CultureInfo.GetCultureInfo(info.Name);
        string expected = opt switch
        {
            CompareOptions.Ordinal => source.Replace(needle, replacement, StringComparison.Ordinal),
            CompareOptions.OrdinalIgnoreCase => source.Replace(needle, replacement, StringComparison.OrdinalIgnoreCase),
            _ => source.Replace(needle, replacement, opt == CompareOptions.IgnoreCase, culture)
        };
        string actual = PortableCollation.Replace(source, needle, replacement, info, opt, int.MaxValue, static () => { }, static () => new OverflowException());
        if (actual != expected) throw new Exception("Replacement mismatch.");
    }
    checks++;
    var p = PortableCollation.IndexOfFallback(source, needle, start, info, opt, out int n);
    if (p == expectedPosition && n == expectedLength) return;
    fallbackDifferences++;
    if (fallbackDifferences <= 45)
        Console.WriteLine($"fallback {info.Name}/{opt} source={Hex(source)}, needle={Hex(needle)}, start={start}: {p}/{n} vs {expectedPosition}/{expectedLength}");
}
Console.WriteLine($"Collation cases: {checks}; exact host path 0 differences; legacy comparison fallback {fallbackDifferences} differences.");
static string Hex(string text) => string.Join(" ", text.Select(c => ((int)c).ToString("X4")));
