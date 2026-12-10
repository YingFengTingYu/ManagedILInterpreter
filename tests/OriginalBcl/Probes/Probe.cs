using System.Reflection;

namespace OriginalBcl;

public static class Probe
{
    public static int Collections()
    {
        IList<int> values = new List<int>();
        for (int i = 0; i < 12; ++i) values.Add(i);
        return values.Count + values[10];
    }

    public static int Dictionary()
    {
        var values = new Dictionary<int, int> { [2] = 19 };
        return values[2];
    }

    public static int Stack()
    {
        var values = new Stack<int>(2);
        values.Push(13);
        values.Push(29);
        return values.Pop() + values.Pop();
    }

    public static string Text(string prefix, string suffix) => string.Concat(prefix, suffix);
    public static int Numeric(int n) => Math.Clamp(Math.Abs(n), 3, 17);
    public static int Exceptions(int n)
    {
        try { if (n < 0) throw new ArgumentException("negative"); }
        catch (ArgumentException e) { return e.Message.Length; }
        return 0;
    }

    public static int Delegate(int n)
    {
        Func<int, int> twice = x => x * 2;
        return twice(n);
    }

    public static bool TypeIdentity(object? unused = null) => typeof(List<int>) == new List<int>().GetType();
    public static bool Reflection() => TypeIdentity() && typeof(int) != typeof(long);
    public static string TypeName() => typeof(List<int>).Name;
    public static int AbsentNumericMember(string name) => typeof(int).GetMember(name).Length;

    public static bool ObjectArrayContains(string name)
    {
        var copy = new string(name.ToCharArray());
        ICollection<object> names = new object[] { copy, 7 };
        return !ReferenceEquals(name, copy) && names.Contains(name) && names.Contains(7) &&
            !names.Contains("missing") && EqualityComparer<object>.Default.Equals(copy, name);
    }

    public static bool RepeatedReflection(string name)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance;
        var type = typeof(int);
        var methods = type.GetMember(name, MemberTypes.Method, flags);
        var all = type.GetMember(name, MemberTypes.All, flags);
        var nested = type.GetNestedTypes(flags);
        if (methods.Length != 0 || all.Length != 0 || nested.Length != 0 ||
            !ReferenceEquals(methods, type.GetMember(name, MemberTypes.Method, flags)) ||
            ReferenceEquals(all, type.GetMember(name, MemberTypes.All, flags)) ||
            !ReferenceEquals(nested, type.GetNestedTypes(flags))) return false;

        var first = type.GetMember("Abs", MemberTypes.Method, flags);
        first[0] = null!;
        return type.GetMember("Abs", MemberTypes.Method, flags)[0].Name == "Abs" &&
            type.GetMember("ABS", MemberTypes.Method, flags).Length == 0 &&
            type.GetMember("ABS", MemberTypes.Method, flags | BindingFlags.IgnoreCase).Length == 1 &&
            type.GetMember("Abs", MemberTypes.Method, BindingFlags.Public | BindingFlags.Instance).Length == 0;
    }

    public static bool FrameworkInterfaceReflection()
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.Static;
        var type = typeof(IParsable<int>);
        var firstMethods = type.GetMember("NeverDeclaredFirst", MemberTypes.Method, flags);
        var secondMethods = type.GetMember("NeverDeclaredSecond", MemberTypes.Method, flags);
        var firstAll = type.GetMember("NeverDeclaredFirst", MemberTypes.All, flags);
        var secondAll = type.GetMember("NeverDeclaredSecond", MemberTypes.All, flags);
        return firstMethods.Length == 0 && ReferenceEquals(firstMethods, secondMethods) &&
            firstAll.Length == 0 && secondAll.Length == 0 && !ReferenceEquals(firstAll, secondAll) &&
            type.GetMember("Parse", MemberTypes.All, flags).Length == 1 &&
            type.GetMember("Par*", MemberTypes.All, flags).Length == 1 &&
            type.GetMember("PARSE", MemberTypes.Method, flags | BindingFlags.IgnoreCase).Length == 1 &&
            typeof(System.Numerics.IAdditiveIdentity<int, int>).GetMember("AdditiveIdentity", MemberTypes.All, flags).Length == 1;
    }

    public static bool NamedReflection(string prefix)
    {
        const BindingFlags members = BindingFlags.Public | BindingFlags.Instance;
        const BindingFlags inheritedStatic = BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy;
        var type = typeof(NamedDerived);
        var name = string.Concat(prefix, "Value");
        return string.Equals(name, "CalcValue") && name.Equals("CalcValue") &&
            type.GetMember(name, MemberTypes.Method, members).Length == 3 &&
            type.GetMethod(name, Type.EmptyTypes)?.DeclaringType == type &&
            type.GetMethod("CALCVALUE", members | BindingFlags.IgnoreCase, [typeof(int)])?.DeclaringType == typeof(NamedBase) &&
            type.GetMember("Calc*", MemberTypes.Method, members).Length == 4 &&
            type.GetMember("CalcMissing", MemberTypes.All, members).Length == 0 &&
            type.GetMethod("计算", Type.EmptyTypes)?.DeclaringType == type &&
            type.GetConstructors().Length == 2 && type.GetConstructor(Type.EmptyTypes) != null &&
            type.GetMember(".ctor", MemberTypes.Constructor, members).Length == 2 &&
            type.GetProperty("CalcProperty", members)?.DeclaringType == type &&
            type.GetField("CalcField", members)?.DeclaringType == type &&
            type.GetField("CalcConstant", inheritedStatic)?.DeclaringType == typeof(INamedField) &&
            type.GetEvent("CalcEvent", members)?.DeclaringType == type;
    }

    private class NamedBase
    {
        public virtual int CalcValue() => 0;
        public int CalcValue(int value) => value;
    }

    private interface INamedField
    {
        public const int CalcConstant = 42;
    }

    private sealed class NamedDerived : NamedBase, INamedField
    {
        public NamedDerived() { }
        public NamedDerived(int value) => CalcField = value;

        public override int CalcValue() => 1;
        public int CalcValue(string value) => value.Length;
        public int CalcOther() => 2;
        public int 计算() => 3;
        public int CalcProperty => CalcField;
        public int CalcField;
        public event Action CalcEvent { add { } remove { } }
    }

    public static async Task<int> Completed(int n) => 1 + await Task.FromResult(n);
    public static void Write(string path) => File.WriteAllText(path, "overwritten");
    public static int Processors() => Environment.ProcessorCount;

    public static string CompositeFormat() => string.Format(
        System.Globalization.CultureInfo.InvariantCulture, "{0:000} / {1:000}", 0, -7);

    public static long NativeWord()
    {
        byte[] bytes = [0x88, 0x77, 0x66, 0x55, 0x44, 0x33, 0x22, 0x11];
        var word = System.Runtime.CompilerServices.Unsafe.ReadUnaligned<nuint>(ref bytes[0]);
        return (long)(word >> 32);
    }

    public static bool DefaultValueHash()
    {
        var first = new DefaultHashKey("first");
        var second = new DefaultHashKey("second");
        var entries = new Dictionary<DefaultHashKey, int> { [first] = 1, [second] = 2 };
        return first.GetHashCode() != second.GetHashCode() &&
            first.GetHashCode() == new DefaultHashKey("first").GetHashCode() &&
            entries[new DefaultHashKey("second")] == 2;
    }

    private readonly struct DefaultHashKey(string text)
    {
        public readonly string Text = text;
    }

    public static int ActivateValues()
    {
        var boxed = (ConfiguredValue)Activator.CreateInstance(typeof(ConfiguredValue))!;
        var generic = Activator.CreateInstance<ConfiguredValue>();
        var zero = (ConfiguredValue)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(ConfiguredValue));
        return boxed.Count + generic.Count + zero.Count + (boxed.Label == "value" && generic.Label == "value" && zero.Label == null ? 2 : 0);
    }

    public static string ReadPackage()
    {
        var file = Directory.GetFiles("data", "*.txt").Single();
        return File.ReadAllText(file);
    }

    private struct ConfiguredValue
    {
        public readonly int Count;
        public readonly string Label;

        public ConfiguredValue()
        {
            Count = 20;
            Label = "value";
        }
    }
}
