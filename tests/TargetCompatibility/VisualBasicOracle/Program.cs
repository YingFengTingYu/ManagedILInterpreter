using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using ManagedILInterpreter;
using Microsoft.VisualBasic;
using Microsoft.VisualBasic.CompilerServices;
using System.Runtime.ExceptionServices;

var expected = Information.Err();
var actual = new PortableVisualBasicError();
int compared = 0, failures = 0;
var flags = BindingFlags.NonPublic;
var create = typeof(ErrObject).GetMethod("CreateException", flags | BindingFlags.Instance)!;
var resource = typeof(ErrObject).Assembly.GetType("System.SR")!.GetMethod("GetResourceString",
    flags | BindingFlags.Static, [typeof(string), typeof(string)])!;
Exception FrameworkCreate(int n)
{
    expected.Clear();
    expected.Number = n;
    string key = "ID" + Conversions.ToString(expected.Number);
    try { return (Exception)create.Invoke(expected, [n, resource.Invoke(null, [key, key])])!; }
    catch (TargetInvocationException e) when (e.InnerException is not null)
    { ExceptionDispatchInfo.Capture(e.InnerException).Throw(); throw; }
}
void Same(string label, Func<object?> framework, Func<object?> portable)
{
    static object? Outcome(Func<object?> run)
    {
        try { return run(); }
        catch (Exception e) { return Describe(e); }
    }
    object? a = Outcome(framework), b = Outcome(portable);
    compared++;
    if (!Equals(a, b))
    {
        if (++failures < 60) Console.Error.WriteLine($"{label}: [{a ?? "<null>"}] != [{b ?? "<null>"}]");
    }
}
static string Describe(Exception e) => $"{e.GetType().FullName}|{e.HResult}|{e.Message}|{(e as ArgumentException)?.ParamName}";
string? oldHelp = null, newHelp = null;
void State(string label)
{
    Same(label + " number", () => expected.Number, () => actual.Number);
    Same(label + " desc", () => expected.Description, () => actual.Description);
    Same(label + " source", () => expected.Source, () => actual.Source);
    Same(label + " file", () => oldHelp = expected.HelpFile, () => newHelp = actual.HelpFile);
    Same(label + " context", () => expected.HelpContext, () => actual.HelpContext);
    Same(label + " erl", () => expected.Erl, () => actual.Erl);
    Same(label + " exception", () => expected.GetException(), () => actual.GetException());
}

foreach (var culture in new[] { "en-US", "zh-CN", "ar-SA" })
{
    CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = new CultureInfo(culture);
    foreach (int n in Enumerable.Range(-3, 65542).Concat(new[] { int.MinValue, -1, int.MaxValue,
        unchecked((int)0x800A000B), unchecked((int)0x800AFFFF), 0xA000B }))
        Same($"{culture} conversion {n}", () => Conversion.ErrorToString(n), () => PortableVisualBasicError.ErrorToString(n));

    foreach (int n in Enumerable.Range(-3, 800).Concat(new[] { int.MinValue, int.MaxValue, 65535, 65536,
        unchecked((int)0x800A000B), unchecked((int)0x80004003) }))
    {
        expected.Clear(); actual.Clear();
        Same($"create {n}", () => Describe(FrameworkCreate(n)), () => Describe(actual.Create(n)));
        State($"created {n}");
        expected.Clear(); actual.Clear();
        Exception? e = null, p = null;
        Same($"raise {n}", () => { try { expected.Raise(n, "Guest"); } catch (Exception caught) { e = caught; return Describe(caught) + "|" + (n is 0 or > 65535 ? "implementation throw" : caught.Source) + "|" + caught.HelpLink; } return null; },
            () => { try { actual.Raise(n, "Guest", null, null, null); } catch (Exception caught) { p = caught; return Describe(caught) + "|" + (n is 0 or > 65535 ? "implementation throw" : caught.Source) + "|" + caught.HelpLink; } return null; });
        // The exceptions are separate instances. The subsequent capture must preserve pending fields once.
        if (e != null && p != null)
        {
            ProjectData.SetProjectError(e, 42); actual.Capture(p, 42);
            Same("raised nr", () => expected.Number, () => actual.Number);
            Same("raised desc", () => expected.Description, () => actual.Description);
            if (n is not (0 or > 65535)) Same("raised source", () => expected.Source, () => actual.Source);
            Same("raised help", () => expected.HelpFile, () => actual.HelpFile);
            Same("raised context", () => expected.HelpContext, () => actual.HelpContext);
            Same("raised line", () => expected.Erl, () => actual.Erl);
            Same("raised identity", () => ReferenceEquals(e, expected.GetException()), () => ReferenceEquals(p, actual.GetException()));
        }
    }
}

foreach (var e in new Exception[] { new IndexOutOfRangeException(), new RankException(), new DivideByZeroException(""),
    new OverflowException(), new NotFiniteNumberException("", 0), new NotFiniteNumberException("", 1), new NullReferenceException(),
    new AccessViolationException(), new InvalidCastException(), new NotSupportedException(), new SEHException("Exception from HRESULT: 0x800AAAAA"),
    new DllNotFoundException(), new EntryPointNotFoundException(), new TypeLoadException(), new OutOfMemoryException(),
    new FormatException(), new DirectoryNotFoundException(), new IOException(), new FileNotFoundException(), new MissingMethodException(),
    new InvalidOleVariantTypeException(), new Exception(""), new BlankException(), new ArgumentNullException() })
{
    foreach (string? link in new[] { null, "", "help", "help#7", "help#", "#-2", "first#2#3", "bad#line" })
    {
        expected.Clear(); actual.Clear();
        e.Source = "Game";
        e.HelpLink = link;
        ProjectData.SetProjectError(e, 17); actual.Capture(e, 17);
        State($"capture {e.GetType().Name} {link}");
        e.Source = "Later";
        ProjectData.SetProjectError(e); actual.Capture(e, null);
        State("recapture");
    }
}

expected.Clear(); actual.Clear();
int oldReads = 0, newReads = 0;
var oldError = new CallbackException(() => { oldReads++; expected.Clear(); return "callback"; });
var newError = new CallbackException(() => { newReads++; actual.Clear(); return "callback"; });
ProjectData.SetProjectError(oldError); actual.Capture(newError, null);
Same("lazy before getter", () => oldReads, () => newReads);
Same("lazy description reentry", () => expected.Description, () => actual.Description);
Same("lazy after getter", () => oldReads, () => newReads);
State("after lazy reentry");

var other = new PortableVisualBasicError();
actual.Number = 22;
Same("isolated state", () => 0, () => other.Number);
Console.WriteLine($"Visual Basic error oracle: {compared} comparisons, {failures} failures; portable {typeof(PortableVisualBasicError).Assembly.GetCustomAttribute<System.Runtime.Versioning.TargetFrameworkAttribute>()!.FrameworkName}");
return failures == 0 ? 0 : 1;

sealed class BlankException : Exception { public override string Message => null!; }
sealed class CallbackException(Func<string> callback) : Exception { public override string Message => callback(); }
