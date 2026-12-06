using System.Reflection;
using System.Runtime.Loader;

var directory = Path.GetFullPath(args[0]);
var input = args[2] == "members" ? null : File.ReadAllText(args[3]);
Directory.SetCurrentDirectory(directory);
AssemblyLoadContext.Default.Resolving += (context, name) =>
{
    string path = Path.Combine(directory, name.Name + ".dll");
    return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
};
var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(directory, args[1]));
var (type, method) = args[2] switch
{
    "run" => ("Shop.Rules", "Run"),
    "save" => ("Shop.Saves", "Inspect"),
    "restock" => ("Shop.Saves", "RestockApple"),
    "stock" => ("Shop.Saves", "InspectStock"),
    "catalog" => ("Shop.Saves", "InspectCatalog"),
    "members" => ("Shop.MemberProbe", "Int32Members"),
    _ => throw new ArgumentException("Unknown operation.")
};
var result = assembly.GetType(type, true)!.GetMethod(method)!.Invoke(null, input == null ? [] : [input]);
Console.WriteLine(result);
if (args.Length > 4 && !Equals(result, args[4])) throw new InvalidOperationException($"Expected {args[4]}, got {result}.");
