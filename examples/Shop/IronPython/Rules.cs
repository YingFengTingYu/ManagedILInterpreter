using IronPython.Compiler;
using IronPython.Hosting;
using Microsoft.Scripting;
using Microsoft.Scripting.Hosting;

namespace Shop;

public static class Rules
{
    private static readonly ScriptEngine Engine = CreateEngine();

    private static ScriptEngine CreateEngine()
    {
        var engine = Python.CreateEngine(new Dictionary<string, object>
        {
            // This package ships its own modules and uses IronPython's built-in importer.
            ["NoSite"] = true, ["NoImportLib"] = true, ["CompilationThreshold"] = int.MaxValue, ["Interpreted"] = true
        });
        engine.SetSearchPaths(new[] { Directory.GetCurrentDirectory() });
        return engine;
    }

    public static string Run(string json)
    {
        var catalog = Catalog.Read(json);
        var scope = Engine.CreateScope();
        scope.SetVariable("rounds", catalog.Rounds);
        scope.SetVariable("stock", catalog.Product.Stock);
        scope.SetVariable("price", catalog.Product.Price);
        scope.SetVariable("discount", catalog.Product.Discount);
        var source = Engine.CreateScriptSourceFromString(File.ReadAllText("main.py"), "main.py", SourceCodeKind.File);
        var settings = (PythonCompilerOptions)Engine.GetCompilerOptions(scope);
        settings.Interpreted = true;
        source.Compile(settings).Execute(scope);
        return scope.GetVariable<string>("receipt");
    }
}
