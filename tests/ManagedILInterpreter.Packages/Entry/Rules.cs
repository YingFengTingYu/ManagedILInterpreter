namespace Shop;

public static class Rules
{
    public static string Run(string culture) => Consumer.Catalog.Label(culture);
}
