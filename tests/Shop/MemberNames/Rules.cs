using IronPython.Hosting;
using IronPython.Runtime;
using IronPython.Runtime.Types;
using Microsoft.Scripting.Hosting.Providers;
using System.Reflection;

namespace Shop;

// Use the ordinary guest entry signature so the same published player can check the full set.
public static class Rules
{
    public static string Run(string unused)
    {
        var number = typeof(int);
        foreach (var contract in number.GetInterfaces())
        {
            if (!contract.IsAssignableFrom(number) || !number.IsAssignableTo(contract) ||
                !contract.GetTypeInfo().IsAssignableFrom(number.GetTypeInfo()))
                throw new InvalidOperationException("Int32 is missing interface " + contract.Name);
        }
        var engine = Python.CreateEngine(new Dictionary<string, object> { ["NoImportLib"] = true, ["NoSite"] = true });
        var language = (PythonContext)HostingHelpers.GetLanguageContext(engine);
        var context = new ModuleContext(new PythonDictionary(), language).GlobalContext;
        var integer = (IPythonMembersList)DynamicHelpers.GetPythonTypeFromType(typeof(int));
        var names = new List<string>();
        foreach (var name in integer.GetMemberNames(context)) names.Add((string)name);
        names.Sort(StringComparer.Ordinal);
        return string.Join("|", names.ToArray());
    }
}
