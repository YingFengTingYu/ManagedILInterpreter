package Shop

import System

public shared class Rules {
    public func Run(json string) string {
        let catalog = Catalog.Read(json)
        let product = catalog.Product
        let till = Till(product.Stock)
        let prices = slice[int32]{product.Price, product.Price - product.Discount}
        var receipt = ""
        for round in catalog.Rounds {
            for quantity in round {
                if quantity > 0 && quantity <= till.Stock {
                    var tier = 0
                    if quantity >= 2 { tier = 1 }
                    till.Sell(quantity, prices[tier])
                } else if quantity < 0 && -quantity <= till.Sold {
                    till.Refund(-quantity)
                } else {
                    till.Decline()
                }
            }
            if receipt != "" { receipt = receipt + "|" }
            receipt = receipt + till.Receipt()
        }
        return receipt
    }
}
