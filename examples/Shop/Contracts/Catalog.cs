using System.Text.Json;

namespace Shop;

public sealed class Product
{
    public int Price { get; set; }
    public int Discount { get; set; }
    public int Stock { get; set; }
}

public sealed class Catalog
{
    public Product Product { get; set; } = new();
    public int[][] Rounds { get; set; } = [];
    public static Catalog Read(string json) => JsonSerializer.Deserialize<Catalog>(json)!;
}

// Each refund returns the actual price paid for the most recent units.
public sealed class Till(int stock)
{
    private readonly Stack<int> sold = new();
    public int Stock { get; private set; } = stock;
    public int Sold => sold.Count;
    public int Total { get; private set; }
    public int Declined { get; private set; }

    public void Sell(int quantity, int unitPrice)
    {
        for (int i = 0; i < quantity; i++) sold.Push(unitPrice);
        Stock -= quantity;
        Total += quantity * unitPrice;
    }

    public void Refund(int quantity)
    {
        for (int i = 0; i < quantity; i++) Total -= sold.Pop();
        Stock += quantity;
    }

    public void Decline() => Declined++;
    public string Receipt() => $"{Total}/{Stock}/{Declined}";
}
