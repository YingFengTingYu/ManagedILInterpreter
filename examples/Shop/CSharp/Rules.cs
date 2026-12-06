namespace Shop;

public static class Rules
{
    public static string Run(string json)
    {
        var catalog = Catalog.Read(json);
        var product = catalog.Product;
        var till = new Till(product.Stock);
        var receipts = new List<string>();
        foreach (var round in catalog.Rounds)
        {
            foreach (int quantity in round)
            {
                if (quantity < 0 && -quantity <= till.Sold) till.Refund(-quantity);
                else if (quantity > 0 && quantity <= till.Stock)
                    till.Sell(quantity, quantity >= 2 ? product.Price - product.Discount : product.Price);
                else till.Decline();
            }
            receipts.Add(till.Receipt());
        }
        return string.Join("|", receipts);
    }
}
