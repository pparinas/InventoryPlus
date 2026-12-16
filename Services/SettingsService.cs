using System;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InventoryPlus.Models;
using Microsoft.JSInterop;

namespace InventoryPlus.Services
{
    public class SettingsService
    {
        private readonly Supabase.Client _supabase;

        public SettingsService(Supabase.Client supabase)
        {
            _supabase = supabase;
        }

        private string _companyName = "Negosyo360";
        public string CompanyName 
        { 
            get => _companyName; 
            set 
            {
                if (_companyName != value)
                {
                    _companyName = value;
                    NotifyStateChanged();
                }
            } 
        }

        private string? _customLogoUrl = null;
        private string? _customLogoPath = null;

        public string? CustomLogoUrl
        {
            get => _customLogoUrl;
            set
            {
                if (_customLogoUrl == value) return;
                _customLogoUrl = value;
                if (string.IsNullOrEmpty(value))
                    _customLogoPath = null;
                else if (!value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    _customLogoPath = value;
                else
                    _customLogoPath = ExtractStoragePath(value, "branding") ?? _customLogoPath;
                NotifyStateChanged();
            }
        }

        private bool _useLogoForBranding = false;
        public bool UseLogoForBranding
        {
            get => _useLogoForBranding;
            set
            {
                if (_useLogoForBranding != value)
                {
                    _useLogoForBranding = value;
                    NotifyStateChanged();
                }
            }
        }

        // Dashboard widget visibility (flags-backed)
        private DashboardWidgets _dashboardWidgets = DashboardWidgets.All;
        public DashboardWidgets DashboardWidgetFlags
        {
            get => _dashboardWidgets;
            set { _dashboardWidgets = value; NotifyStateChanged(); }
        }

        public bool ShowRevenueChart     { get => _dashboardWidgets.HasFlag(DashboardWidgets.RevenueChart);     set => SetFlag(ref _dashboardWidgets, DashboardWidgets.RevenueChart, value); }
        public bool ShowTopProducts      { get => _dashboardWidgets.HasFlag(DashboardWidgets.TopProducts);      set => SetFlag(ref _dashboardWidgets, DashboardWidgets.TopProducts, value); }
        public bool ShowPaymentBreakdown { get => _dashboardWidgets.HasFlag(DashboardWidgets.PaymentBreakdown); set => SetFlag(ref _dashboardWidgets, DashboardWidgets.PaymentBreakdown, value); }
        public bool ShowTodaySnapshot    { get => _dashboardWidgets.HasFlag(DashboardWidgets.TodaySnapshot);    set => SetFlag(ref _dashboardWidgets, DashboardWidgets.TodaySnapshot, value); }
        public bool ShowProfitTrend      { get => _dashboardWidgets.HasFlag(DashboardWidgets.ProfitTrend);      set => SetFlag(ref _dashboardWidgets, DashboardWidgets.ProfitTrend, value); }
        public bool ShowLowStock         { get => _dashboardWidgets.HasFlag(DashboardWidgets.LowStock);         set => SetFlag(ref _dashboardWidgets, DashboardWidgets.LowStock, value); }
        public bool ShowRecentSales      { get => _dashboardWidgets.HasFlag(DashboardWidgets.RecentSales);      set => SetFlag(ref _dashboardWidgets, DashboardWidgets.RecentSales, value); }
        public bool ShowQuickActions     { get => _dashboardWidgets.HasFlag(DashboardWidgets.QuickActions);     set => SetFlag(ref _dashboardWidgets, DashboardWidgets.QuickActions, value); }

        // Report visibility (flags-backed)
        private ReportWidgets _reportWidgets = ReportWidgets.All;
        public ReportWidgets ReportWidgetFlags
        {
            get => _reportWidgets;
            set { _reportWidgets = value; NotifyStateChanged(); }
        }

        public bool ShowReportSalesSummary        { get => _reportWidgets.HasFlag(ReportWidgets.SalesSummary);        set => SetFlag(ref _reportWidgets, ReportWidgets.SalesSummary, value); }
        public bool ShowReportTopProducts         { get => _reportWidgets.HasFlag(ReportWidgets.TopProducts);         set => SetFlag(ref _reportWidgets, ReportWidgets.TopProducts, value); }
        public bool ShowReportPaymentMethods      { get => _reportWidgets.HasFlag(ReportWidgets.PaymentMethods);      set => SetFlag(ref _reportWidgets, ReportWidgets.PaymentMethods, value); }
        public bool ShowReportProfitLoss          { get => _reportWidgets.HasFlag(ReportWidgets.ProfitLoss);          set => SetFlag(ref _reportWidgets, ReportWidgets.ProfitLoss, value); }
        public bool ShowReportInventoryValuation  { get => _reportWidgets.HasFlag(ReportWidgets.InventoryValuation);  set => SetFlag(ref _reportWidgets, ReportWidgets.InventoryValuation, value); }
        public bool ShowReportStockMovement       { get => _reportWidgets.HasFlag(ReportWidgets.StockMovement);       set => SetFlag(ref _reportWidgets, ReportWidgets.StockMovement, value); }

        private void SetFlag<T>(ref T flags, T flag, bool on) where T : struct, Enum
        {
            var f = (int)(object)flags;
            var b = (int)(object)flag;
            flags = (T)(object)(on ? f | b : f & ~b);
            NotifyStateChanged();
        }

        // Onboarding
        public bool OnboardingCompleted { get; set; } = false;
        public bool ShowOnboardingOnLogin { get; set; } = true;

        // POS Mode
        private bool _isPosMode = false;
        public bool IsPosMode
        {
            get => _isPosMode;
            set
            {
                if (_isPosMode != value)
                {
                    _isPosMode = value;
                    if (!value) PosActiveView = "pos";
                    NotifyStateChanged();
                }
            }
        }

        // POS active view: "pos" or "history"
        private string _posActiveView = "pos";
        public string PosActiveView
        {
            get => _posActiveView;
            set
            {
                if (_posActiveView != value)
                {
                    _posActiveView = value;
                    NotifyStateChanged();
                }
            }
        }

        // Pending Orders view toggle (Pro feature)
        private bool _showPendingOrders = false;
        public bool ShowPendingOrders
        {
            get => _showPendingOrders;
            set { if (_showPendingOrders != value) { _showPendingOrders = value; NotifyStateChanged(); } }
        }

        // PIN
        private string _pinHash = string.Empty;
        private PinScope _pinScopes = PinScope.All;
        public string PinHash
        {
            get => _pinHash;
            set { _pinHash = value; }
        }

        public bool HasPin => !string.IsNullOrEmpty(_pinHash);

        public PinScope PinScopes
        {
            get => _pinScopes;
            set { _pinScopes = value; NotifyStateChanged(); }
        }

        public bool IsPinRequired(PinScope scope) => HasPin && _pinScopes.HasFlag(scope);

        public bool VerifyPin(string pin)
        {
            if (string.IsNullOrEmpty(_pinHash) || string.IsNullOrEmpty(pin)) return false;
            return _pinHash == HashPin(pin);
        }

        public void SetPin(string pin)
        {
            _pinHash = HashPin(pin);
            NotifyStateChanged();
        }

        // ponytail: unsalted SHA-256 of a 4-digit PIN is guessable offline; fine as a till lock, not as a password
        public static string HashPin(string pin)
        {
            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(pin));
            return Convert.ToHexStringLower(bytes);
        }

        // Inventory tab
        private bool _showInventoryTab = true;
        public bool ShowInventoryTab
        {
            get => _showInventoryTab;
            set
            {
                if (_showInventoryTab != value)
                {
                    _showInventoryTab = value;
                    NotifyStateChanged();
                }
            }
        }

        // OPEX tab
        private bool _showOpexTab = true;
        public bool ShowOpexTab
        {
            get => _showOpexTab;
            set
            {
                if (_showOpexTab != value)
                {
                    _showOpexTab = value;
                    NotifyStateChanged();
                }
            }
        }

        // Color Scheme
        private string _colorScheme = "lime";
        public string ColorScheme
        {
            get => _colorScheme;
            set
            {
                if (_colorScheme != value)
                {
                    _colorScheme = value;
                    NotifyStateChanged();
                }
            }
        }

        // Online menu
        private string? _menuSlug;
        public string? MenuSlug
        {
            get => _menuSlug;
            set
            {
                if (_menuSlug != value)
                {
                    _menuSlug = value;
                    NotifyStateChanged();
                }
            }
        }

        // Currency display
        public bool ShowDecimals { get; set; } = true;
        public string FormatCurrency(double value) => ShowDecimals ? value.ToString("N2") : value.ToString("N0");
        public string FormatPrice(double value) => ShowDecimals ? value.ToString("0.00") : value.ToString("0");

        // ── Pro Subscription ──
        public DateTime? SubscriptionExpiry { get; set; }

        /// <summary>True when user has an active Pro subscription.</summary>
        public bool IsPro =>
            SubscriptionExpiry.HasValue && SubscriptionExpiry.Value > DateTime.UtcNow;

        private static string? ExtractStoragePath(string? urlOrPath, string bucket)
        {
            if (string.IsNullOrEmpty(urlOrPath)) return null;
            if (!urlOrPath.StartsWith("https://")) return urlOrPath;
            foreach (var marker in new[] { $"/object/public/{bucket}/", $"/object/sign/{bucket}/" })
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

        public bool IsLoaded { get; set; } = false;

        // Cache signed logo URL to avoid re-signing on every load
        private string? _cachedLogoPath;
        private string? _cachedLogoSignedUrl;
        private DateTime _logoUrlExpiry = DateTime.MinValue;

        private const string SettingsCachePrefix = "inv_settings_";

        public async Task LoadAsync(string userId, IJSRuntime? js = null)
        {
            if (!Guid.TryParse(userId, out var ownerGuid)) return;

            // 1. Load from localStorage first for instant render
            if (js != null)
            {
                var loaded = await LoadFromCacheAsync(js, userId);
                if (loaded)
                {
                    IsLoaded = true;
                    NotifyStateChanged();
                }
            }

            try
            {
                var response = await _supabase.From<AccountSettings>()
                    .Where(s => s.OwnerGuid == ownerGuid)
                    .Get();
                var result = response.Models.FirstOrDefault();
                if (result != null)
                {
                    _companyName = result.CompanyName;
                    _useLogoForBranding = result.UseLogoForBranding;
                    _pinHash = result.PinHash ?? string.Empty;
                    _pinScopes = (PinScope)result.PinScopeFlags;
                    _showInventoryTab = result.ShowInventoryTab;
                    _showOpexTab = result.ShowOpexTab;
                    _colorScheme = result.ColorScheme ?? "lime";
                    _menuSlug = result.MenuSlug;

                    _dashboardWidgets = (DashboardWidgets)result.DashboardWidgetFlags;
                    _reportWidgets = (ReportWidgets)result.ReportWidgetFlags;

                    OnboardingCompleted = result.OnboardingCompleted;
                    ShowOnboardingOnLogin = result.ShowOnboardingOnLogin;
                    ShowDecimals = result.ShowDecimals;

                    var path = ExtractStoragePath(result.LogoUrl, "branding");
                    _customLogoPath = path;
                    if (!string.IsNullOrEmpty(path))
                    {
                        try
                        {
                            var publicUrl = _supabase.Storage.From("branding").GetPublicUrl(path);
                            if (!string.IsNullOrEmpty(publicUrl))
                            {
                                _customLogoUrl = publicUrl;
                                _cachedLogoPath = path;
                                _cachedLogoSignedUrl = publicUrl;
                                _logoUrlExpiry = DateTime.MaxValue;
                            }
                            else
                            {
                                throw new Exception("Empty public URL");
                            }
                        }
                        catch
                        {
                            try
                            {
                                if (path == _cachedLogoPath && _cachedLogoSignedUrl != null && _logoUrlExpiry > DateTime.UtcNow)
                                {
                                    _customLogoUrl = _cachedLogoSignedUrl;
                                }
                                else
                                {
                                    _customLogoUrl = await _supabase.Storage
                                        .From("branding")
                                        .CreateSignedUrl(path, 60 * 60 * 24 * 365);
                                    _cachedLogoPath = path;
                                    _cachedLogoSignedUrl = _customLogoUrl;
                                    _logoUrlExpiry = DateTime.UtcNow.AddDays(364);
                                }
                            }
                            catch
                            {
                                if (_cachedLogoSignedUrl != null)
                                    _customLogoUrl = _cachedLogoSignedUrl;
                                else
                                    _customLogoUrl = null;
                            }
                        }
                    }
                    else
                    {
                        _customLogoUrl = null;
                    }

                    IsLoaded = true;

                    // Persist fresh data to localStorage
                    if (js != null) await SaveToCacheAsync(js, userId);

                    NotifyStateChanged();
                }
                else
                {
                    IsLoaded = true;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Settings load error: {ex.Message}");
                // Keep localStorage-loaded values if Supabase failed
                if (!IsLoaded) IsLoaded = true;
            }

            // Load subscription status from user_profiles
            try
            {
                var profileResponse = await _supabase.From<UserProfile>()
                    .Where(p => p.Guid == ownerGuid)
                    .Get();
                var profile = profileResponse.Models.FirstOrDefault();
                if (profile != null)
                {
                    SubscriptionExpiry = profile.SubscriptionExpiry;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Subscription load error: {ex.Message}");
            }
        }

        public async Task SaveAsync(string userId, IJSRuntime? js = null)
        {
            if (!Guid.TryParse(userId, out var ownerGuid)) return;

            // Always persist to localStorage first (works offline)
            if (js != null) await SaveToCacheAsync(js, userId);

            try
            {
                var settings = new AccountSettings
                {
                    OwnerGuid = ownerGuid,
                    CompanyName = _companyName,
                    LogoUrl = _customLogoPath ?? string.Empty,
                    UseLogoForBranding = _useLogoForBranding,
                    PinHash = _pinHash,
                    PinScopeFlags = (int)_pinScopes,
                    ShowInventoryTab = _showInventoryTab,
                    ShowOpexTab = _showOpexTab,
                    ColorScheme = _colorScheme,
                    DashboardWidgetFlags = (int)_dashboardWidgets,
                    ReportWidgetFlags = (int)_reportWidgets,
                    OnboardingCompleted = OnboardingCompleted,
                    ShowOnboardingOnLogin = ShowOnboardingOnLogin,
                    ShowDecimals = ShowDecimals,
                    MenuSlug = _menuSlug
                };
                var response = await _supabase.From<AccountSettings>().Upsert(settings);
                if (response.Models.Count == 0)
                    Console.WriteLine("Settings upsert returned no rows — check RLS policies.");
                IsLoaded = true;
            }
            catch (Exception ex)
            {
                // Don't throw — local save already succeeded
                Console.WriteLine($"Settings sync to Supabase failed (local save OK): {ex.Message}");
            }
        }

        // ── localStorage cache helpers ─────────────────────────────────────────

        private async Task SaveToCacheAsync(IJSRuntime js, string userId)
        {
            try
            {
                var snapshot = new
                {
                    companyName = _companyName,
                    colorScheme = _colorScheme,
                    showInventoryTab = _showInventoryTab,
                    showOpexTab = _showOpexTab,
                    dashboardWidgetFlags = (int)_dashboardWidgets,
                    reportWidgetFlags = (int)_reportWidgets,
                    pinHash = _pinHash,
                    pinScopeFlags = (int)_pinScopes,
                    onboardingCompleted = OnboardingCompleted,
                    showOnboardingOnLogin = ShowOnboardingOnLogin,
                    showDecimals = ShowDecimals,
                    useLogoForBranding = _useLogoForBranding,
                    logoPath = _customLogoPath ?? string.Empty
                };
                var json = System.Text.Json.JsonSerializer.Serialize(snapshot);
                var normalizedId = Guid.TryParse(userId, out var g) ? g.ToString("D") : userId.ToLowerInvariant();
                await js.InvokeVoidAsync("localStorage.setItem", $"{SettingsCachePrefix}{normalizedId}", json);
            }
            catch (Exception ex) { Console.WriteLine($"SaveToCacheAsync error: {ex.Message}"); }
        }

        private async Task<bool> LoadFromCacheAsync(IJSRuntime js, string userId)
        {
            try
            {
                var normalizedId = Guid.TryParse(userId, out var g) ? g.ToString("D") : userId.ToLowerInvariant();
                var json = await js.InvokeAsync<string?>("localStorage.getItem", $"{SettingsCachePrefix}{normalizedId}");
                if (string.IsNullOrEmpty(json)) return false;

                using var doc = System.Text.Json.JsonDocument.Parse(json);
                var root = doc.RootElement;

                if (root.TryGetProperty("companyName", out var cn)) _companyName = cn.GetString() ?? _companyName;
                if (root.TryGetProperty("colorScheme", out var cs)) _colorScheme = cs.GetString() ?? _colorScheme;
                if (root.TryGetProperty("showInventoryTab", out var sit)) _showInventoryTab = sit.GetBoolean();
                if (root.TryGetProperty("showOpexTab", out var sot)) _showOpexTab = sot.GetBoolean();
                if (root.TryGetProperty("dashboardWidgetFlags", out var dwf)) _dashboardWidgets = (DashboardWidgets)dwf.GetInt32();
                if (root.TryGetProperty("reportWidgetFlags", out var rwf)) _reportWidgets = (ReportWidgets)rwf.GetInt32();
                if (root.TryGetProperty("pinHash", out var ph)) _pinHash = ph.GetString() ?? string.Empty;
                if (root.TryGetProperty("pinScopeFlags", out var psf)) _pinScopes = (PinScope)psf.GetInt32();
                if (root.TryGetProperty("onboardingCompleted", out var oc)) OnboardingCompleted = oc.GetBoolean();
                if (root.TryGetProperty("showOnboardingOnLogin", out var sol)) ShowOnboardingOnLogin = sol.GetBoolean();
                if (root.TryGetProperty("showDecimals", out var sd)) ShowDecimals = sd.GetBoolean();
                if (root.TryGetProperty("useLogoForBranding", out var ulb)) _useLogoForBranding = ulb.GetBoolean();
                if (root.TryGetProperty("logoPath", out var lp))
                {
                    var path = lp.GetString();
                    if (!string.IsNullOrEmpty(path)) _customLogoPath = path;
                }

                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"LoadFromCacheAsync (settings) error: {ex.Message}");
                return false;
            }
        }

        public event Action? OnStateChanged;
        
        private void NotifyStateChanged() => OnStateChanged?.Invoke();
    }
}
