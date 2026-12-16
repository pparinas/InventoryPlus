using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Authorization;
using System.Globalization;
using InventoryPlus.Services;
using InventoryPlus.Models;
using InventoryPlus.Components;

namespace InventoryPlus.Pages
{
    [Authorize]
    public partial class Sales : ComponentBase, IDisposable
    {
        [Inject] public InventoryService Inventory { get; set; } = default!;
        [Inject] public OrderService Orders { get; set; } = default!;
        [Inject] public ShopService Shop { get; set; } = default!;
        [Inject] public SettingsService AppSettings { get; set; } = default!;
        [Inject] public ToastService Toast { get; set; } = default!;
        [Inject] public NavigationManager Nav { get; set; } = default!;
        [Inject] public Microsoft.JSInterop.IJSRuntime JS { get; set; } = default!;

        protected string saleNote = "";
        protected string paymentMethod = "Cash";
        protected string customerName = "";
        protected string discountType = "None";
        protected double discountAmount = 0;
        protected string searchQuery = "";
        protected string selectedCategory = "All";
        protected bool showMobileCart = false;
        protected bool showReceipt = false;
        protected bool showClearConfirm = false;
        protected bool isProcessing = false;

        // Sales history
        protected string historyFilter = "Daily";
        protected int historyPage = 1;
        protected const int HistoryPageSize = 10;
        protected TransactionActions actions = default!;

        // POS mode PIN prompts
        protected bool showEnterPinPrompt = false;
        protected bool showExitPinPrompt = false;

        // Receipt for the sale just completed
        protected List<Sale>? lastSaleLines;
        protected double? lastCashReceived;

        // Cashier + register
        protected bool showCashierModal, showOpenRegister;
        protected string cashierPickId = "", cashierPin = "", cashierError = "";
        protected string openingCashInput = "", countedCashInput = "", closingNote = "";
        protected ShopService.ShiftSummary? closingSummary;

        protected class CartItem
        {
            public Product Product { get; set; } = new();
            public int Quantity { get; set; }
        }

        protected List<CartItem> Cart = new();

        protected override void OnInitialized()
        {
            Inventory.OnStateChanged += HandleStateChanged;
            AppSettings.OnStateChanged += HandleStateChanged;
            Orders.OnStateChanged += HandleStateChanged;
            Shop.OnStateChanged += HandleStateChanged;
            Orders.SubscribeRealtime(() => InvokeAsync(StateHasChanged));
        }

        private void HandleStateChanged() => InvokeAsync(StateHasChanged);

        public void Dispose()
        {
            Inventory.OnStateChanged -= HandleStateChanged;
            AppSettings.OnStateChanged -= HandleStateChanged;
            Orders.OnStateChanged -= HandleStateChanged;
            Shop.OnStateChanged -= HandleStateChanged;
        }

        protected IEnumerable<string> Categories => Inventory.ActiveProducts
            .Select(p => string.IsNullOrEmpty(p.Category) ? "Other" : p.Category)
            .Distinct().OrderBy(c => c);

        protected IEnumerable<Product> FilteredProducts
        {
            get
            {
                var products = Inventory.ActiveProducts.AsEnumerable();
                if (selectedCategory != "All")
                    products = products.Where(p => (string.IsNullOrEmpty(p.Category) ? "Other" : p.Category) == selectedCategory);
                if (!string.IsNullOrWhiteSpace(searchQuery))
                    products = products.Where(p => p.Name.Contains(searchQuery, StringComparison.OrdinalIgnoreCase)
                                                   || (p.Barcode.Length > 0 && p.Barcode == searchQuery.Trim()));
                return products;
            }
        }

        /// <summary>Barcode scanners type the code and press Enter.</summary>
        protected void OnSearchKeyDown(KeyboardEventArgs e)
        {
            if (e.Key != "Enter" || string.IsNullOrWhiteSpace(searchQuery)) return;
            var q = searchQuery.Trim();
            var match = Inventory.ActiveProducts.FirstOrDefault(p => p.Barcode.Length > 0 && p.Barcode == q)
                        ?? (FilteredProducts.Take(2).ToList() is { Count: 1 } one ? one[0] : null);
            if (match == null) { Toast.Show($"No product with barcode {q}", "info"); return; }
            if (match.AvailableCount <= 0) { Toast.Show($"{match.Name} is out of stock", "info"); return; }
            AddToCart(match);
            searchQuery = "";
        }

        private List<SaleMath.Line> CartLines => Cart
            .Select(c => new SaleMath.Line(c.Product.SellingPrice, c.Product.TaxRate, c.Product.TotalCost, c.Quantity)).ToList();

        protected double Subtotal => Cart.Sum(c => c.Product.SellingPrice * c.Quantity);
        protected double TaxTotal => Cart.Sum(c => c.Product.SellingPrice * Math.Clamp(c.Product.TaxRate, 0, 1) * c.Quantity);
        protected double DiscountDisplay => SaleMath.CartDiscount(CartLines.Sum(SaleMath.Gross), discountType, discountAmount);
        // Same math that gets saved, so the screen and the records always agree.
        protected double Total => SaleMath.Price(CartLines, discountType, discountAmount).Sum(p => p.Total);

        // Cash tendered / change
        protected string cashInput = "";
        protected double? cashPaid => ParseMoney(cashInput);
        protected double Change => Math.Round((cashPaid ?? 0) - Total, 2);
        protected static readonly double[] CashSuggestions = { 100, 200, 500, 1000 };

        protected static double? ParseMoney(string s) =>
            double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v >= 0 ? v : null;

        protected void AddToCart(Product p)
        {
            var existing = Cart.FirstOrDefault(c => c.Product.Guid == p.Guid);
            if (existing != null)
            {
                if (existing.Quantity < p.AvailableCount)
                    existing.Quantity++;
                else
                    Toast.Show($"Max stock reached for {p.Name}", "info");
            }
            else
            {
                Cart.Add(new CartItem { Product = p, Quantity = 1 });
            }
        }

        protected void IncreaseQty(CartItem item)
        {
            if (item.Quantity < item.Product.AvailableCount)
                item.Quantity++;
            else
                Toast.Show($"Max stock reached for {item.Product.Name}", "info");
        }

        protected void DecreaseQty(CartItem item)
        {
            if (item.Quantity > 1) item.Quantity--;
            else Cart.Remove(item);
        }

        protected void SetQty(CartItem item, ChangeEventArgs e)
        {
            if (int.TryParse(e.Value?.ToString(), out var qty))
            {
                if (qty <= 0) Cart.Remove(item);
                else if (qty > item.Product.AvailableCount) item.Quantity = item.Product.AvailableCount;
                else item.Quantity = qty;
            }
        }

        protected void RemoveFromCart(CartItem item) => Cart.Remove(item);

        protected void ClearCart() => showClearConfirm = true;

        protected void ConfirmClear()
        {
            Cart.Clear();
            showClearConfirm = false;
        }


        protected async Task CompleteSale()
        {
            if (!Cart.Any() || isProcessing) return;
            if (Shop.NeedsCashier)
            {
                showCashierModal = true;
                Toast.Show("Choose who's at the register first.", "info");
                return;
            }
            if (paymentMethod == "Utang" && string.IsNullOrWhiteSpace(customerName))
            {
                Toast.Show("Utang needs the customer's name.", "error");
                return;
            }
            if (paymentMethod == "Cash" && cashPaid.HasValue && Change < 0)
            {
                Toast.Show($"Cash received is short by ₱{AppSettings.FormatPrice(-Change)}", "error");
                return;
            }
            isProcessing = true;

            try
            {
                var lines = await Inventory.RecordCartAsync(
                    Cart.Select(c => (c.Product, c.Quantity)).ToList(),
                    new InventoryService.CartInfo(paymentMethod, customerName, saleNote, discountType, discountAmount, Shop.CurrentCashierName),
                    JS);
                if (lines == null)
                {
                    Toast.Show("Stock changed — check the quantities in the cart.", "error");
                    return;
                }

                Toast.Show(Inventory.PendingSyncCount > 0
                    ? $"Sale saved — {lines.Sum(l => l.QuantitySold)} item(s). It will sync when you're back online."
                    : $"Sale completed — {lines.Sum(l => l.QuantitySold)} item(s) sold!", "success");

                lastSaleLines = lines;
                lastCashReceived = paymentMethod == "Cash" ? cashPaid : null;
                Cart.Clear();
                saleNote = "";
                customerName = "";
                discountType = "None";
                discountAmount = 0;
                cashInput = "";
                paymentMethod = "Cash";
                showMobileCart = false;
                showReceipt = true;
            }
            catch (Exception ex)
            {
                Toast.Show($"Sale failed: {ex.Message}", "error");
            }
            finally
            {
                isProcessing = false;
            }
        }

        // ── POS Mode: Sales history (one row per receipt) ──
        protected IEnumerable<Sale> HistorySales
        {
            get
            {
                var now = DateTime.Now;
                return historyFilter switch
                {
                    "Weekly" => Inventory.Sales.Where(s => s.Date.ToLocalTime() >= now.AddDays(-7)),
                    "Monthly" => Inventory.Sales.Where(s => s.Date.ToLocalTime() >= now.AddDays(-30)),
                    _ => Inventory.Sales.Where(s => s.Date.ToLocalTime().Date == now.Date)
                };
            }
        }

        protected List<List<Sale>> HistoryReceipts => HistorySales
            .GroupBy(s => s.TxKey)
            .Select(g => g.ToList())
            .OrderByDescending(g => g[0].Date)
            .ToList();

        protected void SetHistoryPage(int p) { historyPage = p; }

        // ── POS Mode: Enter / Exit (PIN-guarded) ──
        protected void EnterPosMode()
        {
            if (AppSettings.IsPinRequired(PinScope.PosMode))
                showEnterPinPrompt = true;
            else
                AppSettings.IsPosMode = true;
        }

        protected void OnEnterPinVerified()
        {
            showEnterPinPrompt = false;
            AppSettings.IsPosMode = true;
        }

        protected void RequestExitPosMode()
        {
            if (AppSettings.IsPinRequired(PinScope.PosMode))
            {
                showExitPinPrompt = true;
            }
            else
            {
                AppSettings.IsPosMode = false;
                Nav.NavigateTo("dashboard");
            }
        }

        protected void OnExitPinVerified()
        {
            showExitPinPrompt = false;
            AppSettings.IsPosMode = false;
            Nav.NavigateTo("dashboard");
        }

        // ── Cashier ──
        protected async Task SignInCashier()
        {
            var c = Shop.Cashiers.FirstOrDefault(x => x.Guid.ToString() == cashierPickId);
            if (c == null) { cashierError = "Choose a cashier."; return; }
            if (!await Shop.SignInCashierAsync(c, cashierPin, JS)) { cashierError = "Wrong PIN."; cashierPin = ""; return; }
            cashierError = cashierPin = "";
            showCashierModal = false;
            Toast.Show($"Hi {c.Name}!", "success");
        }

        protected async Task SignOutCashier()
        {
            await Shop.SignOutCashierAsync(JS);
            cashierPickId = cashierPin = cashierError = "";
        }

        // ── Register ──
        protected async Task OpenRegister()
        {
            try
            {
                await Shop.OpenRegisterAsync(ParseMoney(openingCashInput) ?? 0);
                showOpenRegister = false;
                Toast.Show("Register opened.", "success");
            }
            catch (Exception ex) { Toast.Show($"Couldn't open the register: {ex.Message}", "error"); }
        }

        protected void OpenCloseRegister()
        {
            if (Shop.OpenShift is not RegisterShift s) return;
            closingSummary = Shop.Summarize(s);
            countedCashInput = closingNote = "";
        }

        protected async Task CloseRegister()
        {
            if (ParseMoney(countedCashInput) is not double counted || closingSummary == null) return;
            try
            {
                var diff = Math.Round(counted - closingSummary.Expected, 2);
                await Shop.CloseRegisterAsync(counted, closingNote);
                closingSummary = null;
                Toast.Show(diff == 0 ? "Register closed — balanced." : $"Register closed — {(diff > 0 ? "over" : "short")} ₱{AppSettings.FormatPrice(Math.Abs(diff))}.",
                    diff == 0 ? "success" : "info");
            }
            catch (Exception ex) { Toast.Show($"Couldn't close the register: {ex.Message}", "error"); }
        }
    }
}
