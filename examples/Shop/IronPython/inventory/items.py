def apply_round(orders, paid, price, discount, total, stock, declined):
    for quantity in orders:
        if 0 < quantity <= stock:
            unit = price - discount if quantity >= 2 else price
            paid.extend([unit] * quantity)
            total += quantity * unit
        elif quantity < 0 and -quantity <= len(paid):
            for _ in range(-quantity):
                total -= paid.pop()
        else:
            declined += 1
            continue
        stock -= quantity
    return total, stock, declined
