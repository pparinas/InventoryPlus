using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using InventoryPlus.Models;
using Microsoft.JSInterop;
using Supabase;

namespace InventoryPlus.Services
{
    public class InventoryService
    {
        private readonly Client _supabase;
        private Guid _ownerGuid;

        public List<Ingredient> Ingredients { get; set; } = new();
        public List<Product> Products { get; set; } = new();
        public List<Sale> Sales { get; set; } = new();
        public List<Opex> OpexItems { get; set; } = new();

        public IEnumerable<Opex> ActiveOpex => OpexItems.Where(o => !o.IsArchived);

        public bool IsLoaded { get; set; }
        public bool IsLoading { get; private set; }
        public bool IsOffline { get; private set; }

        private const string CacheKeyPrefix = "inv_cache_";

        public IEnumerable<Ingredient> ActiveIngredients => Ingredients.Where(i => !i.IsArchived);
        public IEnumerable<Product> ActiveProducts => Products.Where(p => !p.IsArchived);

        public event Action? OnStateChanged;

        public InventoryService(Client supabase)
        {
            _supabase = supabase;
        }

        public async Task LoadAsync(string userId, IJSRuntime? js = null)
        {
            if (!Guid.TryParse(userId, out _ownerGuid)) return;
            if (IsLoading) return;

            IsLoading = true;
            bool hasCache = false;
            try
            {
                // 1. Load from cache immediately so the UI can render with last-known data
                if (js != null)
                {
                    _js = js;
                    hasCache = await LoadFromCacheAsync(js, userId);
                    await LoadPendingAsync();
                    if (hasCache)
                    {
                        IsLoaded = true;
                        NotifyStateChanged();
                    }
                }

                // 2. Send sales made offline before fetching, so the fetch already includes them
                await FlushPendingAsync();

                // Load all tables in parallel (5 queries → 1 round-trip window)
                var ingredientsTask = _supabase.From<Ingredient>()
                    .Where(i => i.OwnerGuid == _ownerGuid).Get();
                var productsTask = _supabase.From<Product>()
                    .Where(p => p.OwnerGuid == _ownerGuid).Get();
                var piTask = _supabase.From<ProductIngredient>()
                    .Where(pi => pi.OwnerId == _ownerGuid).Get();
                var salesTask = _supabase.From<Sale>()
                    .Where(s => s.OwnerId == _ownerGuid).Get();
                var opexTask = _supabase.From<Opex>()
                    .Where(o => o.OwnerGuid == _ownerGuid).Get();

                await Task.WhenAll(ingredientsTask, productsTask, piTask, salesTask, opexTask);

                Ingredients = ingredientsTask.Result.Models;
                Products = productsTask.Result.Models;
                var piModels = piTask.Result.Models;

                foreach (var product in Products)
                {
                    product.RequiredIngredients = piModels
                        .Where(pi => pi.ProductId == product.Guid)
                        .ToList();

                    foreach (var pi in product.RequiredIngredients)
                        pi.Ingredient = Ingredients.FirstOrDefault(i => i.Guid == pi.IngredientId);
                }

                // Refresh product image signed URLs in parallel
                await RefreshProductImageUrlsAsync();

                Sales = salesTask.Result.Models.OrderByDescending(s => s.Date).ToList();
                OpexItems = opexTask.Result.Models.OrderByDescending(o => o.Date).ToList();
                ReapplyPending();

                IsOffline = _pending.Count > 0;
                IsLoaded = true;

                // 3. Persist fresh data for next offline/fast load
                if (js != null) await SaveCacheAsync(js);

                NotifyStateChanged();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"InventoryService.LoadAsync error: {ex.Message}");
                if (hasCache)
                {
                    // Show cached data with offline indicator
                    IsOffline = true;
                    IsLoaded = true;
                    NotifyStateChanged();
                }
            }
            finally
            {
                IsLoading = false;
                NotifyStateChanged();
            }
        }

        // ── Ingredients ────────────────────────────────────────────────────────

        public async Task AddIngredientAsync(Ingredient ingredient, IJSRuntime? js = null)
        {
            ingredient.OwnerGuid = _ownerGuid;
            if (ingredient.Guid == Guid.Empty) ingredient.Guid = Guid.NewGuid();

            // Optimistic: update local immediately
            Ingredients.Add(ingredient);
            if (js != null) await SaveCacheAsync(js);
            NotifyStateChanged();

            await SyncSafeAsync(js, async () =>
            {
                var resp = await _supabase.From<Ingredient>().Insert(ingredient);
                var saved = resp.Models.FirstOrDefault();
                if (saved != null) ingredient.Guid = saved.Guid;
            });
        }

        public async Task UpdateIngredientAsync(Ingredient ingredient, IJSRuntime? js = null)
        {
            ingredient.OwnerGuid = _ownerGuid;
            if (js != null) await SaveCacheAsync(js);
            NotifyStateChanged();

            await SyncSafeAsync(js, () => _supabase.From<Ingredient>().Upsert(ingredient));
        }

        public async Task DeleteIngredientAsync(Ingredient ingredient, IJSRuntime? js = null)
        {
            ingredient.IsArchived = true;
            if (js != null) await SaveCacheAsync(js);
            NotifyStateChanged();

            await SyncSafeAsync(js, () => _supabase.From<Ingredient>().Upsert(ingredient));
        }

        // ── Products ───────────────────────────────────────────────────────────

        public async Task AddProductAsync(Product product, IJSRuntime? js = null)
        {
            product.OwnerGuid = _ownerGuid;
            if (product.Guid == Guid.Empty) product.Guid = Guid.NewGuid();

            foreach (var pi in product.RequiredIngredients)
            {
                pi.ProductId = product.Guid;
                if (pi.Guid == Guid.Empty) pi.Guid = Guid.NewGuid();
            }

            // Optimistic: update local immediately
            Products.Add(product);
            if (js != null) await SaveCacheAsync(js);
            NotifyStateChanged();

            await SyncSafeAsync(js, async () =>
            {
                var requirements = product.RequiredIngredients.ToList();
                product.RequiredIngredients = new();
                await _supabase.From<Product>().Upsert(product);
                product.RequiredIngredients = requirements;

                var piTasks = requirements.Select(async pi =>
                {
                    pi.ProductId = product.Guid;
                    pi.OwnerId = _ownerGuid;
                    var savedIngredient = pi.Ingredient;
                    pi.Ingredient = null;
                    await _supabase.From<ProductIngredient>().Upsert(pi);
                    pi.Ingredient = savedIngredient;
                });
                await Task.WhenAll(piTasks);
            });
        }

        public async Task UpdateProductAsync(Product product, IJSRuntime? js = null)
        {
            product.OwnerGuid = _ownerGuid;
            if (js != null) await SaveCacheAsync(js);
            NotifyStateChanged();

            await SyncSafeAsync(js, async () =>
            {
                var requirements = product.RequiredIngredients.ToList();
                product.RequiredIngredients = new();
                await _supabase.From<Product>().Upsert(product);
                product.RequiredIngredients = requirements;

                var existingPIs = await _supabase.From<ProductIngredient>()
                    .Where(pi => pi.ProductId == product.Guid).Get();

                var toDelete = existingPIs.Models.Where(old => !requirements.Any(r => r.Guid == old.Guid));
                var deleteTasks = toDelete.Select(old => (Task)_supabase.From<ProductIngredient>().Delete(old));

                var upsertTasks = requirements.Select(async pi =>
                {
                    pi.ProductId = product.Guid;
                    pi.OwnerId = _ownerGuid;
                    var savedIngredient = pi.Ingredient;
                    pi.Ingredient = null;
                    await _supabase.From<ProductIngredient>().Upsert(pi);
                    pi.Ingredient = savedIngredient ?? Ingredients.FirstOrDefault(i => i.Guid == pi.IngredientId);
                });

                await Task.WhenAll(deleteTasks.Concat(upsertTasks));
            });
        }

        public async Task DeleteProductAsync(Product product, IJSRuntime? js = null)
        {
            product.IsArchived = true;
            if (js != null) await SaveCacheAsync(js);
            NotifyStateChanged();

            await SyncSafeAsync(js, async () =>
            {
                var requirements = product.RequiredIngredients.ToList();
                product.RequiredIngredients = new();
                await _supabase.From<Product>().Upsert(product);
                product.RequiredIngredients = requirements;
            });
        }

        // ── Sales ──────────────────────────────────────────────────────────────

        public record CartInfo(string PaymentMethod, string CustomerName, string Note,
                               string DiscountType, double DiscountAmount, string CashierName);

        /// <summary>A stock change sent with a cart. Qty &gt; 0 takes stock, &lt; 0 puts it back.</summary>
        public record StockDelta(string Kind, Guid Id, double Qty);

        /// <summary>A cart saved locally and not yet confirmed by the server.</summary>
        public class PendingCart
        {
            public Guid TransactionId { get; set; }
            public string Lines { get; set; } = "[]";
            public string Stock { get; set; } = "[]";
        }

        private record LineDto(Guid Guid, Guid ProductId, string ProductName, int QuantitySold, double? UnitPrice,
            double TotalAmount, double TaxAmount, double ProfitAmount, DateTime Date, string Note,
            string PaymentMethod, string CustomerName, double DiscountAmount, string DiscountType,
            string CashierName, Guid? RefundOf);

        private static readonly JsonSerializerOptions Snake = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

        private List<PendingCart> _pending = new();
        private IJSRuntime? _js;
        private System.Threading.Timer? _retryTimer;
        private readonly System.Threading.SemaphoreSlim _flushLock = new(1, 1);

        public int PendingSyncCount => _pending.Count;
        public string? LastSyncError { get; private set; }
        public bool IsPendingSync(Sale s) => s.TransactionId is Guid t && _pending.Any(p => p.TransactionId == t);

        /// <summary>Whether return / change payment / void make sense for this sale's receipt.</summary>
        public bool CanChange(Sale s) => !s.IsVoided && !s.IsRefund && !IsPendingSync(s);

        /// <summary>Voiding puts stock back, so a receipt that already has returns can't be voided.</summary>
        public bool CanVoid(Sale s) => CanChange(s) && !TransactionLines(s).Any(l => ReturnedQty(l) > 0);

        /// <summary>All lines of the receipt this sale belongs to.</summary>
        public List<Sale> TransactionLines(Sale s) => Sales.Where(x => x.TxKey == s.TxKey).ToList();

        /// <summary>How many of this line have already been returned.</summary>
        public int ReturnedQty(Sale line) => -Sales.Where(s => s.RefundOf == line.Guid && !s.IsVoided).Sum(s => s.QuantitySold);

        /// <summary>
        /// Saves a whole cart as one transaction. Stock and the sales list update right away;
        /// the server write is queued and retried until it goes through, so going offline
        /// never loses a sale. Returns null if any line no longer has enough stock.
        /// </summary>
        public async Task<List<Sale>?> RecordCartAsync(IReadOnlyList<(Product Product, int Quantity)> cart, CartInfo info, IJSRuntime? js = null)
        {
            if (cart.Count == 0) return null;
            foreach (var g in cart.GroupBy(c => c.Product.Guid))
                if (g.Sum(c => c.Quantity) is var q && (q <= 0 || g.First().Product.AvailableCount < q)) return null;

            var priced = SaleMath.Price(
                cart.Select(c => new SaleMath.Line(c.Product.SellingPrice, c.Product.TaxRate, c.Product.TotalCost, c.Quantity)).ToList(),
                info.DiscountType, info.DiscountAmount);

            var txId = Guid.NewGuid();
            var now = DateTime.Now; // local, like rows loaded from the database, so date filters and shift math agree
            var lines = cart.Select((c, i) => new Sale
            {
                OwnerId = _ownerGuid,
                TransactionId = txId,
                ProductId = c.Product.Guid,
                ProductName = c.Product.Name,
                QuantitySold = c.Quantity,
                UnitPrice = c.Product.SellingPrice,
                TotalAmount = priced[i].Total,
                TaxAmount = priced[i].Tax,
                ProfitAmount = priced[i].Profit,
                Date = now,
                Note = info.Note,
                PaymentMethod = info.PaymentMethod,
                CustomerName = info.CustomerName.Trim(),
                DiscountAmount = info.DiscountType == "None" ? 0 : info.DiscountAmount,
                DiscountType = info.DiscountType,
                CashierName = info.CashierName
            }).ToList();

            var stock = cart.SelectMany(c => StockDeltas(c.Product, c.Quantity)).ToList();
            await CommitAsync(txId, lines, stock, js);
            return lines;
        }

        /// <summary>Returns items from earlier sales as one new (negative) transaction.</summary>
        public async Task<List<Sale>?> RecordReturnAsync(IReadOnlyList<(Sale Line, int Quantity)> returns, bool restock, string cashierName, IJSRuntime? js = null)
        {
            var valid = returns.Where(r => r.Quantity > 0 && r.Quantity <= r.Line.QuantitySold - ReturnedQty(r.Line)).ToList();
            if (valid.Count == 0) return null;

            var txId = Guid.NewGuid();
            var now = DateTime.Now; // local, like rows loaded from the database, so date filters and shift math agree
            var lines = valid.Select(r =>
            {
                var refund = SaleMath.Refund(new SaleMath.Priced(r.Line.TotalAmount, r.Line.TaxAmount, r.Line.ProfitAmount), r.Line.QuantitySold, r.Quantity);
                return new Sale
                {
                    OwnerId = _ownerGuid,
                    TransactionId = txId,
                    RefundOf = r.Line.Guid,
                    ProductId = r.Line.ProductId,
                    ProductName = r.Line.ProductName,
                    QuantitySold = -r.Quantity,
                    UnitPrice = r.Line.UnitPrice,
                    TotalAmount = refund.Total,
                    TaxAmount = refund.Tax,
                    ProfitAmount = refund.Profit,
                    Date = now,
                    Note = r.Line.ReceiptNo is int n ? $"Return from receipt #{n}" : "Return",
                    PaymentMethod = r.Line.PaymentMethod,
                    CustomerName = r.Line.CustomerName,
                    CashierName = cashierName
                };
            }).ToList();

            var stock = restock
                ? valid.SelectMany(r => Products.FirstOrDefault(p => p.Guid == r.Line.ProductId) is Product p
                    ? StockDeltas(p, -r.Quantity) : Enumerable.Empty<StockDelta>()).ToList()
                : new List<StockDelta>();

            await CommitAsync(txId, lines, stock, js);
            return lines;
        }

        private static IEnumerable<StockDelta> StockDeltas(Product p, double qty) => p.HasIngredients
            ? p.RequiredIngredients.Where(r => r.Ingredient != null).Select(r => new StockDelta("ingredient", r.IngredientId,
                UnitConverter.ConvertSafe(r.QuantityRequired, r.EffectiveUsageUnit, r.Ingredient!.Unit) * qty))
            : new[] { new StockDelta("product", p.Guid, qty) };

        private void ApplyStockLocally(IEnumerable<StockDelta> stock)
        {
            foreach (var d in stock)
            {
                if (d.Kind == "ingredient" && Ingredients.FirstOrDefault(i => i.Guid == d.Id) is Ingredient ing)
                    ing.Stock -= d.Qty;
                else if (d.Kind == "product" && Products.FirstOrDefault(p => p.Guid == d.Id) is Product prod)
                    prod.StockCount = Math.Max(0, prod.StockCount - d.Qty);
            }
        }

        private async Task CommitAsync(Guid txId, List<Sale> lines, List<StockDelta> stock, IJSRuntime? js)
        {
            if (js != null) _js = js;
            ApplyStockLocally(stock);
            Sales.InsertRange(0, lines);

            _pending.Add(new PendingCart
            {
                TransactionId = txId,
                Lines = JsonSerializer.Serialize(lines.Select(ToDto), Snake),
                Stock = JsonSerializer.Serialize(stock, Snake)
            });
            await SavePendingAsync();
            if (_js != null) await SaveCacheAsync(_js);
            NotifyStateChanged();

            await FlushPendingAsync();
        }

        /// <summary>Sends queued carts to the server, oldest first. Safe to call any time.</summary>
        public async Task FlushPendingAsync()
        {
            if (_pending.Count == 0 || !await _flushLock.WaitAsync(0)) return;
            try
            {
                while (_pending.Count > 0)
                {
                    var p = _pending[0];
                    var res = await _supabase.Rpc("record_cart_sale", new Dictionary<string, object>
                    {
                        ["p_transaction_id"] = p.TransactionId.ToString(),
                        ["p_lines"] = p.Lines,
                        ["p_stock"] = p.Stock
                    });
                    if (int.TryParse(res?.Content?.Trim('"'), out var no))
                        foreach (var s in Sales.Where(s => s.TransactionId == p.TransactionId)) s.ReceiptNo = no;

                    _pending.RemoveAt(0);
                    await SavePendingAsync();
                }
                LastSyncError = null;
                IsOffline = false;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Sale sync failed, will retry: {ex.Message}");
                LastSyncError = ex.Message;
                IsOffline = true;
            }
            finally
            {
                _flushLock.Release();
                // ponytail: fixed 30s retry while anything is queued; add backoff if it ever matters
                if (_pending.Count > 0) _retryTimer ??= new System.Threading.Timer(_ => _ = FlushPendingAsync(), null, 30_000, 30_000);
                else { _retryTimer?.Dispose(); _retryTimer = null; }
                if (_js != null) await SaveCacheAsync(_js);
                NotifyStateChanged();
            }
        }

        private string PendingKey => $"inv_pending_{_ownerGuid:D}";

        private async Task SavePendingAsync()
        {
            if (_js == null) return;
            try { await _js.InvokeVoidAsync("localStorage.setItem", PendingKey, JsonSerializer.Serialize(_pending)); }
            catch (Exception ex) { Console.WriteLine($"SavePendingAsync error: {ex.Message}"); }
        }

        private async Task LoadPendingAsync()
        {
            if (_js == null) return;
            try
            {
                var json = await _js.InvokeAsync<string?>("localStorage.getItem", PendingKey);
                _pending = string.IsNullOrEmpty(json) ? new() : JsonSerializer.Deserialize<List<PendingCart>>(json) ?? new();
            }
            catch (Exception ex) { Console.WriteLine($"LoadPendingAsync error: {ex.Message}"); }
        }

        /// <summary>After a fresh server load, put still-unsynced carts back on top of it.</summary>
        private void ReapplyPending()
        {
            foreach (var p in _pending)
            {
                if (Sales.Any(s => s.TransactionId == p.TransactionId)) continue;
                var lines = JsonSerializer.Deserialize<List<LineDto>>(p.Lines, Snake) ?? new();
                Sales.InsertRange(0, lines.Select(l => FromDto(l, p.TransactionId)));
                ApplyStockLocally(JsonSerializer.Deserialize<List<StockDelta>>(p.Stock, Snake) ?? new());
            }
        }

        private static LineDto ToDto(Sale s) => new(s.Guid, s.ProductId, s.ProductName, s.QuantitySold, s.UnitPrice,
            s.TotalAmount, s.TaxAmount, s.ProfitAmount, s.Date, s.Note, s.PaymentMethod, s.CustomerName,
            s.DiscountAmount, s.DiscountType, s.CashierName, s.RefundOf);

        private Sale FromDto(LineDto l, Guid txId) => new()
        {
            Guid = l.Guid, OwnerId = _ownerGuid, TransactionId = txId, ProductId = l.ProductId, ProductName = l.ProductName,
            QuantitySold = l.QuantitySold, UnitPrice = l.UnitPrice, TotalAmount = l.TotalAmount, TaxAmount = l.TaxAmount,
            ProfitAmount = l.ProfitAmount, Date = l.Date, Note = l.Note, PaymentMethod = l.PaymentMethod,
            CustomerName = l.CustomerName, DiscountAmount = l.DiscountAmount, DiscountType = l.DiscountType,
            CashierName = l.CashierName, RefundOf = l.RefundOf
        };

        public void NotifyStateChanged() => OnStateChanged?.Invoke();

        // ── OPEX ───────────────────────────────────────────────────────────────

        public async Task AddOpexAsync(Opex opex, IJSRuntime? js = null)
        {
            opex.OwnerGuid = _ownerGuid;
            if (opex.Guid == Guid.Empty) opex.Guid = Guid.NewGuid();

            OpexItems.Insert(0, opex);
            if (js != null) await SaveCacheAsync(js);
            NotifyStateChanged();

            await SyncSafeAsync(js, async () =>
            {
                var resp = await _supabase.From<Opex>().Insert(opex);
                var saved = resp.Models.FirstOrDefault();
                if (saved != null) opex.Guid = saved.Guid;
            });
        }

        public async Task UpdateOpexAsync(Opex opex, IJSRuntime? js = null)
        {
            opex.OwnerGuid = _ownerGuid;
            if (js != null) await SaveCacheAsync(js);
            NotifyStateChanged();

            await SyncSafeAsync(js, () => _supabase.From<Opex>().Upsert(opex));
        }

        public async Task DeleteOpexAsync(Opex opex, IJSRuntime? js = null)
        {
            opex.IsArchived = true;
            if (js != null) await SaveCacheAsync(js);
            NotifyStateChanged();

            await SyncSafeAsync(js, () => _supabase.From<Opex>().Upsert(opex));
        }

        // ── Void Sale ──────────────────────────────────────────────────────────

        /// <summary>Voids every line of the receipt this sale belongs to.</summary>
        public async Task VoidTransactionAsync(Sale any, IJSRuntime? js = null)
        {
            if (IsPendingSync(any)) throw new InvalidOperationException("This sale hasn't synced yet. Try again once you're back online.");
            var lines = TransactionLines(any);
            // Voiding restores stock; with returns in the mix that would count stock twice.
            if (lines.Any(l => l.IsRefund || ReturnedQty(l) > 0))
                throw new InvalidOperationException("This receipt has returns, so it can't be voided. Use Return instead.");
            foreach (var line in lines.Where(l => !l.IsVoided))
                await VoidSaleAsync(line, js);
        }

        /// <summary>Changes the payment method on every line of a receipt.</summary>
        public async Task SetTransactionPaymentAsync(Sale any, string paymentMethod, IJSRuntime? js = null)
        {
            if (IsPendingSync(any)) throw new InvalidOperationException("This sale hasn't synced yet. Try again once you're back online.");
            var lines = TransactionLines(any);
            foreach (var l in lines) l.PaymentMethod = paymentMethod;
            if (js != null) await SaveCacheAsync(js);
            NotifyStateChanged();
            await SyncSafeAsync(js, () => Task.WhenAll(lines.Select(l => _supabase.From<Sale>().Upsert(l))));
        }

        private async Task VoidSaleAsync(Sale sale, IJSRuntime? js = null)
        {
            if (sale.IsVoided) return;

            // Restore stock locally
            var product = Products.FirstOrDefault(p => p.Guid == sale.ProductId);
            if (product != null)
            {
                if (product.HasIngredients)
                {
                    foreach (var req in product.RequiredIngredients)
                    {
                        if (req.Ingredient != null)
                        {
                            var restore = UnitConverter.ConvertSafe(req.QuantityRequired, req.EffectiveUsageUnit, req.Ingredient.Unit) * sale.QuantitySold;
                            req.Ingredient.Stock += restore;
                        }
                    }
                }
                else
                {
                    product.StockCount += sale.QuantitySold;
                }
            }

            sale.IsVoided = true;
            if (js != null) await SaveCacheAsync(js);
            NotifyStateChanged();

            await SyncSafeAsync(js, async () =>
            {
                try
                {
                    var ingredientUpdates = (product?.HasIngredients == true)
                        ? product.RequiredIngredients
                            .Where(r => r.Ingredient != null)
                            .Select(r => new { id = r.IngredientId, restore = UnitConverter.ConvertSafe(r.QuantityRequired, r.EffectiveUsageUnit, r.Ingredient!.Unit) * sale.QuantitySold })
                            .ToArray()
                        : Array.Empty<object>();

                    var rpcParams = new Dictionary<string, object>
                    {
                        ["p_owner_id"] = _ownerGuid.ToString(),
                        ["p_sale_id"] = sale.Guid.ToString(),
                        ["p_product_id"] = sale.ProductId.ToString(),
                        ["p_quantity_sold"] = sale.QuantitySold,
                        ["p_has_ingredients"] = product?.HasIngredients ?? false,
                        ["p_ingredient_updates"] = JsonSerializer.Serialize(ingredientUpdates)
                    };

                    await _supabase.Rpc("void_sale_with_stock", rpcParams);
                }
                catch
                {
                    if (product != null)
                    {
                        if (product.HasIngredients)
                        {
                            var stockTasks = product.RequiredIngredients
                                .Where(req => req.Ingredient != null)
                                .Select(req => _supabase.From<Ingredient>().Upsert(req.Ingredient!));
                            await Task.WhenAll(stockTasks);
                        }
                        else
                        {
                            var reqs = product.RequiredIngredients.ToList();
                            product.RequiredIngredients = new();
                            await _supabase.From<Product>().Upsert(product);
                            product.RequiredIngredients = reqs;
                        }
                    }
                    await _supabase.From<Sale>().Upsert(sale);
                }
            });
        }

        // ── Background sync helper ─────────────────────────────────────────────

        /// <summary>
        /// Runs a Supabase operation and awaits the result.
        /// On failure, marks the service as offline and re-throws so callers can handle it.
        /// </summary>
        private async Task SyncSafeAsync(IJSRuntime? js, Func<Task> operation)
        {
            try
            {
                await operation();
                if (IsOffline)
                {
                    IsOffline = false;
                    NotifyStateChanged();
                }
                // Re-save cache after confirmed sync to keep it fresh
                if (js != null) await SaveCacheAsync(js);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Sync failed: {ex.Message}");
                IsOffline = true;
                NotifyStateChanged();
                throw;
            }
        }

        // ── Cache ──────────────────────────────────────────────────────────────

        public async Task ClearCacheAsync(IJSRuntime js, string userId)
        {
            var normalizedId = Guid.TryParse(userId, out var g) ? g.ToString("D") : userId.ToLowerInvariant();
            try { await js.InvokeVoidAsync("localStorage.removeItem", $"{CacheKeyPrefix}{normalizedId}"); }
            catch { }
        }

        public async Task SaveCacheAsync(IJSRuntime js)
        {
            try
            {
                var snapshot = new
                {
                    ingredients = Ingredients.Select(i => new
                    {
                        guid = i.Guid, ownerGuid = i.OwnerGuid, name = i.Name,
                        unit = i.Unit, stock = i.Stock, costPerUnit = i.CostPerUnit,
                        type = i.Type, isArchived = i.IsArchived, createdAt = i.CreatedAt,
                        lowStockThreshold = i.LowStockThreshold, itemSize = i.ItemSize
                    }),
                    products = Products.Select(p => new
                    {
                        guid = p.Guid, ownerGuid = p.OwnerGuid, name = p.Name,
                        sellingPrice = p.SellingPrice, taxRate = p.TaxRate,
                        imageUrl = ExtractProductImagePath(p.ImageUrl) ?? p.ImageUrl,
                        isArchived = p.IsArchived,
                        hasIngredients = p.HasIngredients,
                        stockCount = p.StockCount,
                        category = p.Category, showOnMenu = p.ShowOnMenu,
                        barcode = p.Barcode, costPrice = p.CostPrice
                    }),
                    productIngredients = Products.SelectMany(p => p.RequiredIngredients).Select(pi => new
                    {
                        guid = pi.Guid, ownerId = pi.OwnerId, productId = pi.ProductId,
                        ingredientId = pi.IngredientId, quantityRequired = pi.QuantityRequired,
                        usageUnit = pi.UsageUnit
                    }),
                    sales = Sales.Select(s => new
                    {
                        guid = s.Guid, ownerId = s.OwnerId, productId = s.ProductId,
                        productName = s.ProductName, quantitySold = s.QuantitySold,
                        totalAmount = s.TotalAmount, taxAmount = s.TaxAmount,
                        profitAmount = s.ProfitAmount, date = s.Date,
                        note = s.Note, paymentMethod = s.PaymentMethod,
                        isVoided = s.IsVoided, customerName = s.CustomerName,
                        discountAmount = s.DiscountAmount, discountType = s.DiscountType,
                        transactionId = s.TransactionId, receiptNo = s.ReceiptNo, unitPrice = s.UnitPrice,
                        cashierName = s.CashierName, refundOf = s.RefundOf
                    }),
                    opex = OpexItems.Select(o => new
                    {
                        guid = o.Guid, ownerGuid = o.OwnerGuid, name = o.Name,
                        category = o.Category, amount = o.Amount, date = o.Date,
                        note = o.Note, isRecurring = o.IsRecurring,
                        recurrence = o.Recurrence, isArchived = o.IsArchived
                    })
                };
                var json = JsonSerializer.Serialize(snapshot);
                await js.InvokeVoidAsync("localStorage.setItem", $"{CacheKeyPrefix}{_ownerGuid:D}", json);
            }
            catch (Exception ex) { Console.WriteLine($"SaveCacheAsync error: {ex.Message}"); }
        }

        private async Task<bool> LoadFromCacheAsync(IJSRuntime js, string userId)
        {
            try
            {
                var normalizedId = Guid.TryParse(userId, out var g) ? g.ToString("D") : userId.ToLowerInvariant();
                var json = await js.InvokeAsync<string?>("localStorage.getItem", $"{CacheKeyPrefix}{normalizedId}");
                if (string.IsNullOrEmpty(json)) return false;

                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                Ingredients = root.GetProperty("ingredients").EnumerateArray().Select(e => new Ingredient
                {
                    Guid = e.GetProperty("guid").GetGuid(),
                    OwnerGuid = e.GetProperty("ownerGuid").GetGuid(),
                    Name = e.GetProperty("name").GetString() ?? "",
                    Unit = e.GetProperty("unit").GetString() ?? "",
                    Stock = e.GetProperty("stock").GetDouble(),
                    CostPerUnit = e.GetProperty("costPerUnit").GetDouble(),
                    Type = e.GetProperty("type").GetString() ?? "Ingredient",
                    IsArchived = e.GetProperty("isArchived").GetBoolean(),
                    CreatedAt = e.TryGetProperty("createdAt", out var ca) ? ca.GetDateTime() : DateTime.MinValue,
                    LowStockThreshold = e.TryGetProperty("lowStockThreshold", out var lst) && lst.ValueKind == JsonValueKind.Number ? lst.GetDouble() : 5.0,
                    ItemSize = e.TryGetProperty("itemSize", out var isz) && isz.ValueKind == JsonValueKind.Number ? isz.GetDouble() : (double?)null
                }).ToList();

                var piList = root.GetProperty("productIngredients").EnumerateArray().Select(e => new ProductIngredient
                {
                    Guid = e.GetProperty("guid").GetGuid(),
                    OwnerId = e.GetProperty("ownerId").GetGuid(),
                    ProductId = e.GetProperty("productId").GetGuid(),
                    IngredientId = e.GetProperty("ingredientId").GetGuid(),
                    QuantityRequired = e.GetProperty("quantityRequired").GetDouble(),
                    UsageUnit = e.TryGetProperty("usageUnit", out var uu) ? uu.GetString() ?? "" : ""
                }).ToList();

                Products = root.GetProperty("products").EnumerateArray().Select(e =>
                {
                    var g = e.GetProperty("guid").GetGuid();
                    var product = new Product
                    {
                        Guid = g,
                        OwnerGuid = e.GetProperty("ownerGuid").GetGuid(),
                        Name = e.GetProperty("name").GetString() ?? "",
                        SellingPrice = e.GetProperty("sellingPrice").GetDouble(),
                        TaxRate = e.GetProperty("taxRate").GetDouble(),
                        ImageUrl = e.GetProperty("imageUrl").GetString() ?? "",
                        IsArchived = e.GetProperty("isArchived").GetBoolean(),
                        HasIngredients = e.TryGetProperty("hasIngredients", out var hi) && hi.GetBoolean(),
                        StockCount = e.TryGetProperty("stockCount", out var sc) ? sc.GetDouble() : 0,
                        Category = e.TryGetProperty("category", out var cat) ? cat.GetString() ?? "Other" : "Other",
                        ShowOnMenu = !e.TryGetProperty("showOnMenu", out var som) || som.GetBoolean(),
                        Barcode = e.TryGetProperty("barcode", out var bc) ? bc.GetString() ?? "" : "",
                        CostPrice = e.TryGetProperty("costPrice", out var cp) ? cp.GetDouble() : 0,
                        RequiredIngredients = piList.Where(pi => pi.ProductId == g).ToList()
                    };
                    foreach (var pi in product.RequiredIngredients)
                        pi.Ingredient = Ingredients.FirstOrDefault(i => i.Guid == pi.IngredientId);
                    return product;
                }).ToList();

                // Refresh product image signed URLs from cache paths
                await RefreshProductImageUrlsAsync();

                Sales = root.GetProperty("sales").EnumerateArray().Select(e => new Sale
                {
                    Guid = e.GetProperty("guid").GetGuid(),
                    OwnerId = e.GetProperty("ownerId").GetGuid(),
                    ProductId = e.GetProperty("productId").GetGuid(),
                    ProductName = e.GetProperty("productName").GetString() ?? "",
                    QuantitySold = e.GetProperty("quantitySold").GetInt32(),
                    TotalAmount = e.GetProperty("totalAmount").GetDouble(),
                    TaxAmount = e.GetProperty("taxAmount").GetDouble(),
                    ProfitAmount = e.GetProperty("profitAmount").GetDouble(),
                    Date = e.GetProperty("date").GetDateTime(),
                    Note = e.GetProperty("note").GetString() ?? "",
                    PaymentMethod = e.GetProperty("paymentMethod").GetString() ?? "Cash",
                    IsVoided = e.TryGetProperty("isVoided", out var iv) && iv.GetBoolean(),
                    CustomerName = e.TryGetProperty("customerName", out var cn) ? cn.GetString() ?? "" : "",
                    DiscountAmount = e.TryGetProperty("discountAmount", out var da) ? da.GetDouble() : 0,
                    DiscountType = e.TryGetProperty("discountType", out var dt) ? dt.GetString() ?? "None" : "None",
                    TransactionId = e.TryGetProperty("transactionId", out var tx) && tx.ValueKind == JsonValueKind.String ? tx.GetGuid() : null,
                    ReceiptNo = e.TryGetProperty("receiptNo", out var rn) && rn.ValueKind == JsonValueKind.Number ? rn.GetInt32() : null,
                    UnitPrice = e.TryGetProperty("unitPrice", out var up) && up.ValueKind == JsonValueKind.Number ? up.GetDouble() : null,
                    CashierName = e.TryGetProperty("cashierName", out var cn2) ? cn2.GetString() ?? "" : "",
                    RefundOf = e.TryGetProperty("refundOf", out var ro) && ro.ValueKind == JsonValueKind.String ? ro.GetGuid() : null
                }).OrderByDescending(s => s.Date).ToList();

                if (root.TryGetProperty("opex", out var opexEl))
                    OpexItems = opexEl.EnumerateArray().Select(e => new Opex
                    {
                        Guid = e.GetProperty("guid").GetGuid(),
                        OwnerGuid = e.GetProperty("ownerGuid").GetGuid(),
                        Name = e.GetProperty("name").GetString() ?? "",
                        Category = e.GetProperty("category").GetString() ?? "Other",
                        Amount = e.GetProperty("amount").GetDouble(),
                        Date = e.GetProperty("date").GetDateTime(),
                        Note = e.GetProperty("note").GetString() ?? "",
                        IsRecurring = e.GetProperty("isRecurring").GetBoolean(),
                        Recurrence = e.GetProperty("recurrence").GetString() ?? "None",
                        IsArchived = e.GetProperty("isArchived").GetBoolean()
                    }).OrderByDescending(o => o.Date).ToList();

                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"LoadFromCacheAsync error: {ex.Message}");
                return false;
            }
        }

        // ── Image URL helpers ──────────────────────────────────────────────────
        // The product-images bucket is public, so GetPublicUrl is a permanent,
        // non-expiring URL -- no signing or caching needed. This also self-heals
        // any product whose ImageUrl still holds an old, now-expired signed URL
        // from before the bucket was made public: the path is extracted from
        // whatever was stored (bare path, public URL, or legacy signed URL) and
        // re-resolved to a fresh public URL on every load.

        private static string? ExtractProductImagePath(string? urlOrPath)
        {
            if (string.IsNullOrEmpty(urlOrPath)) return null;
            if (!urlOrPath.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return urlOrPath;
            foreach (var marker in new[] { "/object/public/product-images/", "/object/sign/product-images/" })
            {
                var idx = urlOrPath.IndexOf(marker, StringComparison.Ordinal);
                if (idx >= 0)
                {
                    var p = urlOrPath.Substring(idx + marker.Length);
                    var q = p.IndexOf('?');
                    return q >= 0 ? p.Substring(0, q) : p;
                }
            }
            return null;
        }

        private Task RefreshProductImageUrlsAsync()
        {
            foreach (var product in Products)
            {
                if (string.IsNullOrEmpty(product.ImageUrl)) continue;
                var path = ExtractProductImagePath(product.ImageUrl);
                if (string.IsNullOrEmpty(path)) continue;
                try
                {
                    product.ImageUrl = _supabase.Storage.From("product-images").GetPublicUrl(path);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Failed to resolve image URL for {product.Name}: {ex.Message}");
                }
            }
            return Task.CompletedTask;
        }

    }
}
