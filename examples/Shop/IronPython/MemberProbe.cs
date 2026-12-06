using IronPython.Hosting;
using IronPython.Runtime;
using IronPython.Runtime.Types;
using Microsoft.Scripting.Hosting.Providers;

namespace Shop;

public static class MemberProbe
{
    public static string Int32Members()
    {
        var engine = Python.CreateEngine(new Dictionary<string, object> { ["NoSite"] = true, ["NoImportLib"] = true });
        var language = (PythonContext)HostingHelpers.GetLanguageContext(engine);
        var context = new ModuleContext(new PythonDictionary(), language).GlobalContext;
        var integer = (IPythonMembersList)DynamicHelpers.GetPythonTypeFromType(typeof(int));
        var names = integer.GetMemberNames(context);
        return names.Contains("__add__") && names.Contains("bit_length") ? "int32 members found" : "missing";
    }
}
