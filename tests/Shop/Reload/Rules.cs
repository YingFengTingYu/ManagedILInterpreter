using System.Reflection;

namespace Shop;

public static class Operators
{
#if SECOND
    public static string Neighbor() => "neighbor";
    public static string Bind() => "second";
#elif THIRD
    public static string Added() => "added";
    public static string Bind() => "third";
#else
    public static string Removed() => "removed";
    public static string Bind() => "first";
#endif
}

public static class Rules
{
    public static string Run(string unused)
    {
        var type = typeof(Operators);
        const BindingFlags flags = BindingFlags.Public | BindingFlags.Static;
        string result = (string)type.GetMethod("Bind", flags)!.Invoke(null, null)!;
        foreach (var name in new[] { "Removed", "Neighbor", "Added" })
            result += "/" + type.GetMember(name, MemberTypes.Method, flags).Length;
        return result;
    }
}
