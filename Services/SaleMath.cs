namespace InventoryPlus.Services
{
    /// <summary>
    /// Money math for a cart. Kept dependency-free so InventoryPlus.Tests can compile it directly.
    /// </summary>
    public static class SaleMath
    {
        public record Line(double UnitPrice, double TaxRate, double UnitCost, int Quantity);
        public record Priced(double Total, double Tax, double Profit);

        public static double Gross(Line l) => l.UnitPrice * l.Quantity * (1 + Math.Clamp(l.TaxRate, 0, 1));

        /// <summary>Peso discount for the whole cart. Percentage is of price + tax; fixed can't exceed the cart.</summary>
        public static double CartDiscount(double gross, string discountType, double amount)
        {
            if (amount <= 0 || gross <= 0) return 0;
            return discountType switch
            {
                "Percentage" => Math.Round(gross * Math.Min(amount, 100) / 100, 2),
                "Fixed" => Math.Min(Math.Round(amount, 2), Math.Round(gross, 2)),
                _ => 0
            };
        }

        /// <summary>
        /// Prices every line of a cart. The cart discount is applied once and split across
        /// lines by their share of the gross; the last line takes the rounding remainder.
        /// Profit = what was actually paid, minus tax, minus cost.
        /// </summary>
        public static List<Priced> Price(IReadOnlyList<Line> lines, string discountType, double discountAmount)
        {
            var gross = lines.Select(Gross).ToList();
            var cartGross = gross.Sum();
            var discount = CartDiscount(cartGross, discountType, discountAmount);

            var result = new List<Priced>(lines.Count);
            double given = 0;
            for (int i = 0; i < lines.Count; i++)
            {
                var l = lines[i];
                var share = i == lines.Count - 1
                    ? Math.Round(discount - given, 2)
                    : Math.Round(cartGross > 0 ? discount * gross[i] / cartGross : 0, 2);
                given += share;

                var tax = Math.Round(l.UnitPrice * Math.Clamp(l.TaxRate, 0, 1) * l.Quantity, 2);
                var total = Math.Max(0, Math.Round(gross[i] - share, 2));
                var profit = Math.Round(total - tax - l.UnitCost * l.Quantity, 2);
                result.Add(new Priced(total, tax, profit));
            }
            return result;
        }

        /// <summary>Negative amounts for returning <paramref name="qty"/> of a line that sold <paramref name="soldQty"/>.</summary>
        public static Priced Refund(Priced sold, int soldQty, int qty)
        {
            if (soldQty <= 0 || qty <= 0) return new Priced(0, 0, 0);
            var f = (double)Math.Min(qty, soldQty) / soldQty;
            return new Priced(-Math.Round(sold.Total * f, 2), -Math.Round(sold.Tax * f, 2), -Math.Round(sold.Profit * f, 2));
        }
    }
}
