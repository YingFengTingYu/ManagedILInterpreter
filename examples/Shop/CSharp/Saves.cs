using System.Text.Json;
using System.Text.Json.Serialization;

namespace Shop;

public sealed class Backpack
{
    public string Owner { get; set; } = "guest";
    [JsonPropertyName("bags")]
    public List<Bag> Bags { get; set; } = [];
}

public sealed class Bag
{
    public Dictionary<string, int> Items { get; set; } = new();
}

public static class Saves
{
    public static string InspectCatalog(string json)
    {
        try { return Catalog.Read(json).Product.Price.ToString(); }
        catch (JsonException error) { return error.GetType().Name + " " + error.Path; }
    }

    public static string Inspect(string json)
    {
        try
        {
            var save = JsonSerializer.Deserialize<Backpack>(json)!;
            return $"{save.Owner}/{save.Bags.Count}/{save.Bags[0].Items["red.apple"]}";
        }
        catch (JsonException error)
        {
            return error.GetType().Name + " " + error.Path;
        }
    }
}
