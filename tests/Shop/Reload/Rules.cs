using System.Reflection;
using IronPython.Hosting;
using IronPython.Runtime;
using Microsoft.Scripting.Actions;
using Microsoft.Scripting.Hosting.Providers;
using Microsoft.Scripting.Runtime;

namespace Shop;

public static class Operators
{
#if SECOND
    [PropertyMethod] public static string GetNeighborPrice() => "second price";
    public static string Neighbor() => "neighbor";
    public static string Bind() => "second";
#elif THIRD
    [PropertyMethod] public static string GetAddedPrice() => "third price";
    public static string Added() => "added";
    public static string Bind() => "third";
#else
    [PropertyMethod] public static string GetRemovedPrice() => "first price";
    public static string Removed() => "removed";
    public static string Bind() => "first";
#endif
}

public static class Rules
{
    private static readonly ActionBinder Binder = CreateBinder();

    private static ActionBinder CreateBinder()
    {
        var engine = Python.CreateEngine(new Dictionary<string, object> { ["NoSite"] = true, ["NoImportLib"] = true });
        var context = (PythonContext)HostingHelpers.GetLanguageContext(engine);
        // The stock language exposes the binder internally. Exercise its actual
        // public DLR lookup here, including negative and positive results.
        return (ActionBinder)typeof(PythonContext).GetProperty("Binder", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(context)!;
    }

    public static string Run(string unused)
    {
        var type = typeof(Operators);
        const BindingFlags flags = BindingFlags.Public | BindingFlags.Static;
        string result = (string)type.GetMethod("Bind", flags)!.Invoke(null, null)!;
        foreach (var name in new[] { "Removed", "Neighbor", "Added" })
        {
            int count = type.GetMember(name, MemberTypes.Method, flags).Length;
            if (Binder.GetExtensionMembers(type, name).Count != count) throw new InvalidOperationException(name);
            if (Binder.GetExtensionMembers(type, name + "Price").Count != count) throw new InvalidOperationException(name + "Price");
            result += "/" + count;
        }
        return result;
    }
}
