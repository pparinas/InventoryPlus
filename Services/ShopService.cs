using InventoryPlus.Models;
using Microsoft.JSInterop;
using Supabase;

namespace InventoryPlus.Services
{
    /// <summary>Cashiers, register open/close, utang (credit) and restocking.</summary>
    public class ShopService
    {
        private readonly Client _supabase;
        private readonly InventoryService _inventory;
        private Guid _owner;

        public ShopService(Client supabase, InventoryService inventory)
        {
            _supabase = supabase;
            _inventory = inventory;
        }

        public List<Cashier> Cashiers { get; private set; } = new();
        public List<RegisterShift> Shifts { get; private set; } = new();
        public List<CreditPayment> CreditPayments { get; private set; } = new();
        public List<StockPurchase> Purchases { get; private set; } = new();

        /// <summary>Set when the new tables can't be read, usually because the database update hasn't been run.</summary>
        public string? LoadError { get; private set; }
        public event Action? OnStateChanged;
        private void Changed() => OnStateChanged?.Invoke();

        public async Task LoadAsync(string userId, IJSRuntime js)
        {
            if (!Guid.TryParse(userId, out _owner)) return;
            try
            {
                var cashiers = _supabase.From<Cashier>().Where(c => c.OwnerGuid == _owner).Get();
                var shifts = _supabase.From<RegisterShift>().Where(s => s.OwnerGuid == _owner).Get();
                var payments = _supabase.From<CreditPayment>().Where(p => p.OwnerGuid == _owner).Get();
                var purchases = _supabase.From<StockPurchase>().Where(p => p.OwnerGuid == _owner).Get();
                await Task.WhenAll(cashiers, shifts, payments, purchases);

                Cashiers = cashiers.Result.Models.Where(c => !c.IsArchived).OrderBy(c => c.Name).ToList();
                Shifts = shifts.Result.Models.OrderByDescending(s => s.OpenedAt).ToList();
                CreditPayments = payments.Result.Models.OrderByDescending(p => p.Date).ToList();
                Purchases = purchases.Result.Models.OrderByDescending(p => p.Date).ToList();
                LoadError = null;

                var saved = await js.InvokeAsync<string?>("localStorage.getItem", CashierKey);
                CurrentCashier = Cashiers.FirstOrDefault(c => c.Guid.ToString() == saved);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"ShopService.LoadAsync error: {ex.Message}");
                LoadError = ex.Message;
            }
            Changed();
        }

        // ── Cashiers ───────────────────────────────────────────────────────────

        private string CashierKey => $"pos_cashier_{_owner:D}";
        public Cashier? CurrentCashier { get; private set; }
        public string CurrentCashierName => CurrentCashier?.Name ?? "";
        public bool NeedsCashier => Cashiers.Count > 0 && CurrentCashier == null;

        public async Task AddCashierAsync(string name, string pin)
        {
            var c = new Cashier { OwnerGuid = _owner, Name = name.Trim(), PinHash = SettingsService.HashPin(pin) };
            await _supabase.From<Cashier>().Insert(c);
            Cashiers.Add(c);
            Cashiers = Cashiers.OrderBy(x => x.Name).ToList();
            Changed();
        }

        public async Task RemoveCashierAsync(Cashier c, IJSRuntime js)
        {
            c.IsArchived = true;
            await _supabase.From<Cashier>().Upsert(c);
            Cashiers.Remove(c);
            if (CurrentCashier == c) await SignOutCashierAsync(js);
            Changed();
        }

        public async Task<bool> SignInCashierAsync(Cashier c, string pin, IJSRuntime js)
        {
            if (SettingsService.HashPin(pin) != c.PinHash) return false;
            CurrentCashier = c;
            await js.InvokeVoidAsync("localStorage.setItem", CashierKey, c.Guid.ToString());
            Changed();
            return true;
        }

        public async Task SignOutCashierAsync(IJSRuntime js)
        {
            CurrentCashier = null;
            await js.InvokeVoidAsync("localStorage.removeItem", CashierKey);
            Changed();
        }

        // ── Register open / close ──────────────────────────────────────────────

        public RegisterShift? OpenShift => Shifts.FirstOrDefault(s => s.ClosedAt == null);

        public async Task OpenRegisterAsync(double openingCash)
        {
            if (OpenShift != null) return;
            var s = new RegisterShift { OwnerGuid = _owner, OpeningCash = openingCash, CashierName = CurrentCashierName };
            await _supabase.From<RegisterShift>().Insert(s);
            Shifts.Insert(0, s);
            Changed();
        }

        public record ShiftSummary(double OpeningCash, double CashSales, double CashUtangPayments, double Expected,
                                   Dictionary<string, double> ByMethod, int Receipts);

        /// <summary>Cash that should be in the drawer: opening + cash sales (minus cash refunds) + utang paid in cash.</summary>
        public ShiftSummary Summarize(RegisterShift shift)
        {
            var end = shift.ClosedAt ?? DateTime.MaxValue;
            var sales = _inventory.Sales.Where(s => !s.IsVoided && s.Date >= shift.OpenedAt && s.Date <= end).ToList();
            var cashSales = sales.Where(s => s.PaymentMethod == "Cash").Sum(s => s.TotalAmount);
            var cashPaid = CreditPayments.Where(p => p.PaymentMethod == "Cash" && p.Date >= shift.OpenedAt && p.Date <= end).Sum(p => p.Amount);
            return new ShiftSummary(shift.OpeningCash, cashSales, cashPaid, Math.Round(shift.OpeningCash + cashSales + cashPaid, 2),
                sales.GroupBy(s => s.PaymentMethod).ToDictionary(g => g.Key, g => g.Sum(s => s.TotalAmount)),
                sales.Select(s => s.TxKey).Distinct().Count());
        }

        public async Task CloseRegisterAsync(double countedCash, string note)
        {
            if (OpenShift is not RegisterShift s) return;
            s.ClosedAt = DateTime.Now;
            s.ExpectedCash = Summarize(s).Expected;
            s.CountedCash = countedCash;
            s.Note = note;
            await _supabase.From<RegisterShift>().Upsert(s);
            Changed();
        }

        // ── Utang ──────────────────────────────────────────────────────────────

        public static string CustomerKey(string name) => name.Trim().ToLowerInvariant();

        public record CustomerBalance(string Name, double Charged, double Paid, DateTime LastActivity)
        {
            public double Balance => Math.Round(Charged - Paid, 2);
        }

        public List<CustomerBalance> CustomerBalances()
        {
            var charged = _inventory.Sales.Where(s => !s.IsVoided && s.PaymentMethod == "Utang" && !string.IsNullOrWhiteSpace(s.CustomerName))
                .Select(s => (Key: CustomerKey(s.CustomerName), Name: s.CustomerName.Trim(), Charged: s.TotalAmount, Paid: 0.0, s.Date));
            var paid = CreditPayments
                .Select(p => (Key: CustomerKey(p.CustomerName), Name: p.CustomerName.Trim(), Charged: 0.0, Paid: p.Amount, p.Date));
            return charged.Concat(paid).GroupBy(x => x.Key)
                .Select(g => new CustomerBalance(g.OrderByDescending(x => x.Date).First().Name, g.Sum(x => x.Charged), g.Sum(x => x.Paid), g.Max(x => x.Date)))
                .OrderByDescending(b => b.Balance).ThenBy(b => b.Name)
                .ToList();
        }

        public double BalanceOf(string customer) =>
            CustomerBalances().FirstOrDefault(b => CustomerKey(b.Name) == CustomerKey(customer))?.Balance ?? 0;

        public async Task AddCreditPaymentAsync(string customer, double amount, string method, string note)
        {
            var p = new CreditPayment
            {
                OwnerGuid = _owner, CustomerName = customer.Trim(), Amount = Math.Round(amount, 2),
                PaymentMethod = method, Note = note, CashierName = CurrentCashierName
            };
            await _supabase.From<CreditPayment>().Insert(p);
            CreditPayments.Insert(0, p);
            Changed();
        }

        /// <summary>Names already used on sales, for autocomplete.</summary>
        public IEnumerable<string> KnownCustomers => _inventory.Sales.Select(s => s.CustomerName.Trim())
            .Concat(CreditPayments.Select(p => p.CustomerName.Trim()))
            .Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n);

        // ── Restocking ─────────────────────────────────────────────────────────

        public IEnumerable<string> Suppliers => Purchases.Select(p => p.Supplier.Trim()).Where(s => s.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(s => s);

        /// <summary>Weighted-average cost after adding stock; total cost 0 means unknown, so the cost stays.</summary>
        public static double NewAverageCost(double stock, double cost, double qty, double totalCost) =>
            totalCost <= 0 ? cost : (Math.Max(stock, 0) * cost + totalCost) / (Math.Max(stock, 0) + qty);

        /// <summary>Adds stock to an ingredient or a product without ingredients, and records who it came from.</summary>
        public async Task RestockAsync(object item, double qty, double totalCost, string supplier, string note, IJSRuntime js)
        {
            var (kind, id, name) = item switch
            {
                Ingredient i => ("ingredient", i.Guid, i.Name),
                Product p => ("product", p.Guid, p.Name),
                _ => throw new ArgumentException("Can only restock an ingredient or a product")
            };
            var purchase = new StockPurchase
            {
                OwnerGuid = _owner, ItemKind = kind, ItemId = id, ItemName = name, Quantity = qty,
                TotalCost = Math.Round(totalCost, 2), Supplier = supplier.Trim(), Note = note
            };

            await _supabase.Rpc("record_stock_purchase", new Dictionary<string, object>
            {
                ["p_guid"] = purchase.Guid.ToString(), ["p_kind"] = kind, ["p_item_id"] = id.ToString(), ["p_item_name"] = name,
                ["p_quantity"] = qty, ["p_total_cost"] = purchase.TotalCost, ["p_supplier"] = purchase.Supplier, ["p_note"] = note
            });

            // Mirror what the database just did
            if (item is Ingredient ing)
            {
                ing.CostPerUnit = NewAverageCost(ing.Stock, ing.CostPerUnit, qty, totalCost);
                ing.Stock = Math.Max(ing.Stock, 0) + qty;
            }
            else if (item is Product prod)
            {
                prod.CostPrice = NewAverageCost(prod.StockCount, prod.CostPrice, qty, totalCost);
                prod.StockCount = Math.Max(prod.StockCount, 0) + qty;
            }
            Purchases.Insert(0, purchase);
            await _inventory.SaveCacheAsync(js);
            _inventory.NotifyStateChanged();
            Changed();
        }
    }
}
