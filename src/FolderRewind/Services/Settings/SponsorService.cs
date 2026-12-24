using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Networking.Connectivity;
using Windows.System;
using Windows.Services.Store;

namespace FolderRewind.Services
{
    public sealed class SponsorOperationResult
    {
        public bool Success { get; init; }

        public bool IsUnlocked { get; init; }

        public string Message { get; init; } = string.Empty;
    }

    public static class SponsorService
    {
        private const string ServiceName = nameof(SponsorService);

        private enum LicenseState { Unknown, Owned, Absent }
        private static readonly SemaphoreSlim StoreGate = new(1, 1);
        private static readonly CancellationTokenSource Lifetime = new();
        private static StoreContext? _context;
        private static SponsorEntitlementCache _cache;
        private static bool _changeQueued;
        private static bool _changedAgain;

        // Durable product ID. License keys may additionally identify the SKU.
        public const string SponsorAddOnStoreId = "9NZ03GJSWHK1";

        private static bool _isUnlocked;
        private static string _statusMessage = I18n.GetString("Sponsor_Status_Unknown");

        public static event Action? StateChanged;
        public static event Action? StatusChanged;
        public static bool IsUnlocked => _isUnlocked;

        public static string StatusMessage
        {
            get => _statusMessage;
            private set
            {
                var next = value ?? string.Empty;
                if (string.Equals(_statusMessage, next, StringComparison.Ordinal))
                {
                    return;
                }

                _statusMessage = next;
                StatusChanged?.Invoke();
            }
        }

        public static void InitializeFromCache()
        {
            if (AppRuntimeInfo.IsMsiDistribution)
            {
                ApplyState(false, I18n.GetString("Sponsor_Status_StoreOnly"));
                return;
            }

            _cache = SponsorEntitlementCache.Load(ConfigService.CurrentConfig.GlobalSettings);
            ApplyState(_cache.Owned, I18n.GetString(_cache.Pending ? "Sponsor_Status_Pending"
                : _cache.Owned ? "Sponsor_Status_UnlockedCached" : "Sponsor_Status_Unknown"));
        }

        public static Task<SponsorOperationResult> RefreshLicenseAsync(bool showNotification = false)
            => RunStoreOperationAsync(purchase: false, notify: showNotification);

        public static Task<SponsorOperationResult> RestoreAsync() => RefreshLicenseAsync(true);

        public static Task<SponsorOperationResult> PurchaseAsync() => AppRuntimeInfo.IsMsiDistribution
            ? OpenStoreVersionAsync() : RunStoreOperationAsync(purchase: true, notify: true);

        // Startup, license events and both windows share the same Store context and ordering.
        private static async Task<SponsorOperationResult> RunStoreOperationAsync(bool purchase, bool notify)
        {
            if (AppRuntimeInfo.IsMsiDistribution)
            {
                var text = I18n.GetString("Sponsor_Status_StoreOnly");
                if (notify) NotificationService.ShowInfo(text, I18n.GetString("Sponsor_Title"));
                return CreateResult(false, text);
            }

            await StoreGate.WaitAsync();
            try
            {
                if (Lifetime.IsCancellationRequested) return CreateResult(false, StatusMessage);
                var context = GetStoreContext();
                var state = await ProbeAsync(context);
                if (Lifetime.IsCancellationRequested) return CreateResult(false, StatusMessage);
                string? successKey = null;
                if (purchase && state == LicenseState.Owned)
                    successKey = "Sponsor_Purchase_AlreadyPurchased";
                else if (purchase && state == LicenseState.Unknown && _cache.Owned)
                    return Publish(state, notify, null);
                else if (purchase && !_cache.Pending)
                {
                    var result = await context.RequestPurchaseAsync(SponsorAddOnStoreId);
                    if (Lifetime.IsCancellationRequested) return CreateResult(false, StatusMessage);
                    if (result.Status is not (StorePurchaseStatus.Succeeded or StorePurchaseStatus.AlreadyPurchased))
                    {
                        var key = result.Status switch
                        {
                            StorePurchaseStatus.NetworkError => "Sponsor_Purchase_NetworkError",
                            StorePurchaseStatus.ServerError => "Sponsor_Purchase_ServerError",
                            _ => "Sponsor_Purchase_NotPurchased"
                        };
                        if (result.ExtendedError is { } error)
                            LogService.LogWarning(I18n.Format("Sponsor_Log_PurchaseStatus", result.Status, error.Message), ServiceName);
                        var message = I18n.GetString(key);
                        StatusMessage = message;
                        NotificationService.ShowInfo(message, I18n.GetString("Sponsor_Title"));
                        return CreateResult(false, message);
                    }
                    successKey = result.Status == StorePurchaseStatus.Succeeded
                        ? "Sponsor_Purchase_Succeeded" : "Sponsor_Purchase_AlreadyPurchased";
                    SetCache(_cache with { PendingSinceTicks = DateTime.UtcNow.Ticks });
                    StatusMessage = I18n.GetString("Sponsor_Status_Pending");
                    state = await ProbeAsync(context);
                }

                if (_cache.AwaitingSync && state != LicenseState.Owned)
                {
                    foreach (var delay in new[] { 1, 2, 4 })
                    {
                        await Task.Delay(TimeSpan.FromSeconds(delay), Lifetime.Token);
                        state = await ProbeAsync(context);
                        if (state == LicenseState.Owned) break;
                    }
                }
                else if ((_cache.Owned || _cache.Pending) && state == LicenseState.Absent)
                {
                    // A single empty response during account sync must not discard the offline entitlement.
                    await Task.Delay(TimeSpan.FromSeconds(2), Lifetime.Token);
                    state = await ProbeAsync(context);
                }
                if (Lifetime.IsCancellationRequested) return CreateResult(false, StatusMessage);
                return Publish(state, notify, successKey);
            }
            catch (Exception ex)
            {
                if (Lifetime.IsCancellationRequested) return CreateResult(false, StatusMessage);
                LogService.LogError(I18n.Format(purchase ? "Sponsor_Log_PurchaseFailed" : "Sponsor_Log_RefreshFailed", ex.Message), ServiceName, ex);
                if (!purchase || _cache.Pending) return Publish(LicenseState.Unknown, notify, null);
                var message = I18n.Format("Sponsor_Purchase_Failed", ex.Message);
                StatusMessage = message;
                NotificationService.ShowError(message, I18n.GetString("Sponsor_Title"));
                return CreateResult(false, message);
            }
            finally { StoreGate.Release(); }
        }

        private static void SetCache(SponsorEntitlementCache next)
        {
            _cache = next;
            next.Save();
        }

        private static SponsorOperationResult Publish(LicenseState state, bool notify, string? successKey)
        {
            if (state == LicenseState.Owned) SetCache(new(true, DateTime.UtcNow.Ticks, 0));
            else if (state == LicenseState.Absent && !_cache.AwaitingSync && (_cache.Owned || _cache.Pending)) SetCache(default);

            var changed = IsUnlocked != _cache.Owned;
            var text = I18n.GetString(_cache.Pending ? "Sponsor_Status_Pending"
                : state == LicenseState.Owned ? "Sponsor_Status_Unlocked"
                : _cache.Owned ? "Sponsor_Status_UnlockedCached"
                : state == LicenseState.Unknown ? "Sponsor_Status_Unavailable" : "Sponsor_Status_Locked");
            ApplyState(_cache.Owned, text);
            if (changed)
            {
                SponsorAppearancePreviewService.End();
                MainWindowService.ApplySponsorVisuals();
            }
            if (notify)
            {
                if (state == LicenseState.Owned)
                    NotificationService.ShowSuccess(successKey is null ? text : I18n.GetString(successKey), I18n.GetString("Sponsor_Title"));
                else NotificationService.ShowInfo(text, I18n.GetString("Sponsor_Title"));
            }
            return CreateResult(!_cache.Pending && state != LicenseState.Unknown, text);
        }

        private static async Task<LicenseState> ProbeAsync(StoreContext context)
        {
            var appConfirmed = false;
            try
            {
                var license = await context.GetAppLicenseAsync();
                if (license?.AddOnLicenses is { } addOns)
                {
                    if (addOns.Any(pair => pair.Value?.IsActive == true
                        && (IsSponsorId(pair.Key) || IsSponsorId(pair.Value.SkuStoreId)))) return LicenseState.Owned;
                    appConfirmed = license.IsActive;
                }
            }
            catch (Exception ex)
            {
                LogService.LogWarning(I18n.Format("Sponsor_Log_AppLicenseProbeFailed", ex.Message), ServiceName);
            }

            try
            {
                var collection = await context.GetUserCollectionAsync(new[] { "Durable" });
                if (collection?.ExtendedError is { } error)
                    LogService.LogWarning(I18n.Format("Sponsor_Log_UserCollectionProbeFailed", error.Message), ServiceName);
                else if (collection?.Products is { } products)
                {
                    if (products.Any(pair => IsSponsorId(pair.Key) || IsSponsorId(pair.Value?.StoreId)
                        || pair.Value?.Skus?.Any(sku => IsSponsorId(sku.StoreId)) == true)) return LicenseState.Owned;
                    if (appConfirmed && NetworkInformation.GetInternetConnectionProfile()?.GetNetworkConnectivityLevel()
                        == NetworkConnectivityLevel.InternetAccess) return LicenseState.Absent;
                }
            }
            catch (Exception ex)
            {
                LogService.LogWarning(I18n.Format("Sponsor_Log_UserCollectionProbeFailed", ex.Message), ServiceName);
            }

            return LicenseState.Unknown;
        }

        private static bool IsSponsorId(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return false;
            var segments = value.Trim().Split('/');
            return segments[0].Equals(SponsorAddOnStoreId, StringComparison.OrdinalIgnoreCase)
                && (segments.Length == 1 || (segments.Length == 2 && segments[1].Length == 4
                    && segments[1].All(char.IsAsciiLetterOrDigit)));
        }

        public static Task OpenContributorGuideAsync()
        {
            return OpenUriAsync("https://github.com/Leafuke/FolderRewind/blob/dev/CONTRIBUTING.md", "Sponsor_Log_OpenContributorGuideFailed");
        }

        public static Task OpenSponsorPolicyAsync()
        {
            return OpenUriAsync(OfficialLinksService.GetSponsorPolicyUrl(), "Sponsor_Log_OpenSponsorPolicyFailed");
        }

        public static async Task<SponsorOperationResult> OpenStoreVersionAsync()
        {
            var message = I18n.GetString("Sponsor_Status_StoreOnly");
            try
            {
                var opened = await Launcher.LaunchUriAsync(new Uri(AppDistributionService.MicrosoftStoreProductUrl));
                if (!opened)
                {
                    message = I18n.GetString("Sponsor_OpenLinkFailed");
                }
            }
            catch (Exception ex)
            {
                message = I18n.Format("Sponsor_OpenLinkFailedWithReason", ex.Message);
                LogService.LogError(I18n.Format("Sponsor_Log_OpenLinkFailed", ex.Message), ServiceName, ex);
            }

            return CreateResult(false, message);
        }

        private static StoreContext GetStoreContext()
        {
            if (_context is not null) return _context;
            _context = StoreContext.GetDefault();
            MainWindowService.InitializeStoreContext(_context);
            _context.OfflineLicensesChanged += OnLicensesChanged;
            return _context;
        }

        private static void OnLicensesChanged(StoreContext sender, object args)
        {
            UiDispatcherService.Enqueue(() =>
            {
                if (Lifetime.IsCancellationRequested) return;
                if (_changeQueued) { _changedAgain = true; return; }
                _changeQueued = true;
                TaskObserver.Observe(RefreshAfterChangeAsync(), ServiceName);
            });
        }

        private static async Task RefreshAfterChangeAsync()
        {
            try
            {
                do
                {
                    _changedAgain = false;
                    await RefreshLicenseAsync();
                } while (_changedAgain && !Lifetime.IsCancellationRequested);
            }
            finally { _changeQueued = false; }
        }

        internal static void Shutdown()
        {
            Lifetime.Cancel();
            if (_context != null) _context.OfflineLicensesChanged -= OnLicensesChanged;
        }

        private static async Task OpenUriAsync(string uri, string logKey)
        {
            try
            {
                if (!await Launcher.LaunchUriAsync(new Uri(uri)))
                {
                    var message = I18n.GetString("Sponsor_OpenLinkFailed");
                    LogService.LogWarning(I18n.Format(logKey, message), ServiceName);
                    NotificationService.ShowWarning(message, I18n.GetString("Sponsor_Title"));
                }
            }
            catch (Exception ex)
            {
                LogService.LogError(I18n.Format(logKey, ex.Message), ServiceName, ex);
                NotificationService.ShowError(I18n.Format("Sponsor_OpenLinkFailedWithReason", ex.Message), I18n.GetString("Sponsor_Title"));
            }
        }

        private static void ApplyState(bool unlocked, string message)
        {
            var stateChanged = _isUnlocked != unlocked;
            var statusChanged = _statusMessage != message;
            _isUnlocked = unlocked;
            _statusMessage = message;
            if (stateChanged) StateChanged?.Invoke();
            if (stateChanged || statusChanged) StatusChanged?.Invoke();
        }

        private static SponsorOperationResult CreateResult(bool success, string message)
        {
            return new SponsorOperationResult
            {
                Success = success,
                IsUnlocked = IsUnlocked,
                Message = message
            };
        }
    }
}
