module Shop.Rules

type Transaction = Sale of int * int | Refund of int | Declined

let private quote (product: Shop.Product) (till: Shop.Till) quantity =
    match quantity with
    | n when n < 0 && -n <= till.Sold -> Refund -n
    | n when n > 0 && n <= till.Stock ->
        let price = if n >= 2 then product.Price - product.Discount else product.Price
        Sale (n, price)
    | _ -> Declined

let Run json =
    let catalog = Shop.Catalog.Read json
    let till = Shop.Till catalog.Product.Stock
    let receipts = ResizeArray<string>()
    for round in catalog.Rounds do
        for quantity in round do
            match quote catalog.Product till quantity with
            | Sale (n, price) -> till.Sell(n, price)
            | Refund n -> till.Refund n
            | Declined -> till.Decline()
        receipts.Add(till.Receipt())
    System.String.Join("|", receipts.ToArray())
