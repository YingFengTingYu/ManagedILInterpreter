using System.Globalization;
using System.Reflection;

namespace ManagedILInterpreter;

internal static class PortableCultureOverload
{
    private static readonly Func<string, bool, CultureInfo>? GetFromHost = Bind();
    private static readonly Lazy<HashSet<string>> Installed = new(FindInstalled);

    public static CultureInfo GetCultureInfo(string name, bool predefinedOnly)
    {
        if (name is null) throw new ArgumentNullException(nameof(name));
        return GetFromHost is { } method ? method(name, predefinedOnly) : GetFromLegacyHost(name, predefinedOnly);
    }

    internal static CultureInfo GetFromLegacyHost(string name, bool predefinedOnly)
    {
        // The one-argument method does the host's normal validation and uses
        // its existing read-only culture cache.
        CultureInfo resolved = CultureInfo.GetCultureInfo(name);
        if (!predefinedOnly || name.Length == 0) return resolved;
        var installed = Installed.Value;
        // Invariant hosts have no locale table against which to test the name.
        if (installed.Count == 1 || installed.Contains(name))
            return resolved;
        // A host can know canonical aliases not returned by its enumeration.
        // Preserve named alternate sorts only when the inventory actually
        // lists them. A well-formed BCP-47 Unicode extension does not make the
        // base language/region cease to be predefined.
        if (!name.Equals("zh-CHS", StringComparison.OrdinalIgnoreCase) &&
            !name.Equals("zh-CHT", StringComparison.OrdinalIgnoreCase) && name.IndexOf('_') < 0)
        {
            int extension = name.IndexOf("-u-", StringComparison.OrdinalIgnoreCase);
            var basis = extension > 0 ? CultureInfo.GetCultureInfo(name.Substring(0, extension)) : resolved;
            if (installed.Contains(basis.Name) || basis.LCID is not (0 or 0x007f or 0x0400 or 0x0800 or 0x1000))
                return resolved;
        }
        throw new CultureNotFoundException(nameof(name), name, $"Culture name '{name}' is not predefined.");
    }

    private static HashSet<string> FindInstalled()
    {
        var installed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "" };
        foreach (var culture in CultureInfo.GetCultures(CultureTypes.NeutralCultures | CultureTypes.SpecificCultures))
            installed.Add(culture.Name);
        return installed;
    }

    private static Func<string, bool, CultureInfo>? Bind()
    {
        var method = typeof(CultureInfo).GetMethod(nameof(GetCultureInfo), BindingFlags.Static | BindingFlags.Public,
            binder: null, types: [typeof(string), typeof(bool)], modifiers: null);
        if (method == null) return null;
        try { return (Func<string, bool, CultureInfo>)method.CreateDelegate(typeof(Func<string, bool, CultureInfo>)); }
        catch (ArgumentException) { return null; }
        catch (MemberAccessException) { return null; }
    }
}
