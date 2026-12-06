from inventory import apply_round

receipts = []
paid = []
total = 0
declined = 0
for orders in rounds:
    total, stock, declined = apply_round(orders, paid, price, discount, total, stock, declined)
    receipts.append("/".join((str(total), str(stock), str(declined))))
receipt = "|".join(receipts)
