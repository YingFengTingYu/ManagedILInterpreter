Namespace Shop
    Public Module Rules
        Public Function Run(json As String) As String
            Dim catalog = Shop.Catalog.Read(json)
            Dim product = catalog.Product
            Dim till As New Till(product.Stock)
            Dim receipts As New List(Of String)
            For Each round In catalog.Rounds
                For Each quantity In round
                    Select Case quantity
                        Case 1 To till.Stock
                            Dim discount = If(quantity >= 2, product.Discount, 0)
                            till.Sell(quantity, product.Price - discount)
                        Case -till.Sold To -1
                            till.Refund(-quantity)
                        Case Else
                            till.Decline()
                    End Select
                Next
                receipts.Add(till.Receipt())
            Next
            Return String.Join("|", receipts.ToArray())
        End Function
    End Module
End Namespace
