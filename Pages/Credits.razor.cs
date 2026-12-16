using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using InventoryPlus.Services;

namespace InventoryPlus.Pages
{
    [Authorize]
    public partial class Credits : ComponentBase, IDisposable
    {
        [Inject] public ShopService Shop { get; set; } = default!;
        [Inject] public InventoryService Inventory { get; set; } = default!;
        [Inject] public SettingsService AppSettings { get; set; } = default!;
        [Inject] public ToastService Toast { get; set; } = default!;

        protected string search = "";
        protected bool showAll;
        protected string? selected;
        protected string amountInput = "", method = "Cash", note = "";
        protected bool busy;

        protected override void OnInitialized()
        {
            Shop.OnStateChanged += Refresh;
            Inventory.OnStateChanged += Refresh;
        }

        private void Refresh() => InvokeAsync(StateHasChanged);

        public void Dispose()
        {
            Shop.OnStateChanged -= Refresh;
            Inventory.OnStateChanged -= Refresh;
        }

        protected List<ShopService.CustomerBalance> Balances => Shop.CustomerBalances();

        protected IEnumerable<ShopService.CustomerBalance> Visible => Balances
            .Where(b => showAll || b.Balance > 0)
            .Where(b => string.IsNullOrWhiteSpace(search) || b.Name.Contains(search, StringComparison.OrdinalIgnoreCase));

        protected void Open(string name)
        {
            selected = name;
            amountInput = note = "";
            method = "Cash";
        }

        protected record Entry(DateTime Date, string What, double Amount);

        protected IEnumerable<Entry> History(string name)
        {
            var key = ShopService.CustomerKey(name);
            var sales = Inventory.Sales
                .Where(s => !s.IsVoided && s.PaymentMethod == "Utang" && ShopService.CustomerKey(s.CustomerName) == key)
                .GroupBy(s => s.TxKey)
                .Select(g => new Entry(g.First().Date,
                    $"{(g.First().IsRefund ? "Return" : "Bought")} {(g.First().ReceiptNo is int n ? $"#{n} " : "")}— {string.Join(", ", g.Select(l => $"{l.ProductName} ×{Math.Abs(l.QuantitySold)}"))}",
                    g.Sum(l => l.TotalAmount)));
            var payments = Shop.CreditPayments
                .Where(p => ShopService.CustomerKey(p.CustomerName) == key)
                .Select(p => new Entry(p.Date, $"Paid ({p.PaymentMethod}){(string.IsNullOrEmpty(p.Note) ? "" : " — " + p.Note)}", -p.Amount));
            return sales.Concat(payments).OrderByDescending(e => e.Date);
        }

        protected async Task RecordPayment()
        {
            if (selected == null) return;
            if (!double.TryParse(amountInput, NumberStyles.Float, CultureInfo.InvariantCulture, out var amount) || amount <= 0)
            {
                Toast.Show("Enter an amount.", "error");
                return;
            }
            busy = true;
            try
            {
                await Shop.AddCreditPaymentAsync(selected, amount, method, note);
                Toast.Show($"₱{AppSettings.FormatPrice(amount)} recorded for {selected}.", "success");
                amountInput = note = "";
            }
            catch (Exception ex) { Toast.Show($"Couldn't record payment: {ex.Message}", "error"); }
            finally { busy = false; }
        }
    }
}
