using System;
using System.Threading.Tasks;
using Windows.Services.Store;

namespace NtfyDesktop.Services;

/// <summary>
/// The optional "Notidesk Supporter" add-on: a one-time durable purchase that only
/// says thank you. Every feature stays free; owners see a supporter badge in Settings.
/// </summary>
/// <remarks>
/// Works only when the app is installed from the Microsoft Store. In a sideloaded or
/// debug build the Store returns no product, and the Settings card stays hidden.
/// </remarks>
public sealed class SupporterService
{
    /// <summary>Store ID of the add-on (Partner Center → Notidesk → Add-ons).</summary>
    public const string StoreId = "9NFQW5JM3GLM";

    /// <summary>Product ID given to the add-on in Partner Center.</summary>
    public const string OfferToken = "NotideskSupporter";

    private StoreContext? _context;
    private StoreProduct? _product;

    /// <summary>Localized price, e.g. "$4.99". Null when the add-on can't be sold here.</summary>
    public string? FormattedPrice => _product?.Price?.FormattedPrice;

    public bool IsAvailable => _product is not null;

    public bool IsSupporter { get; private set; }

    private StoreContext Context
    {
        get
        {
            if (_context is null)
            {
                var context = StoreContext.GetDefault();
                // Desktop (Win32) apps must give the Store a window for its purchase UI.
                WinRT.Interop.InitializeWithWindow.Initialize(context, App.WindowHandle);
                _context = context;
            }
            return _context;
        }
    }

    /// <summary>
    /// Loads the add-on and the user's license. Never throws; false when the Store could not
    /// be reached, and then what is already known stays. Needs the main window, so
    /// don't call it while the window is being created: the card never showed in 1.1.0.
    /// </summary>
    public async Task<bool> LoadAsync()
    {
        try
        {
            var result = await Context.GetStoreProductsAsync(new[] { "Durable" }, new[] { StoreId });
            if (result.ExtendedError is { } error)
            {
                Log.Info($"The Store did not return the supporter add-on (0x{error.HResult:X8}).");
                IsSupporter = IsSupporter || await HasLicenseAsync();
                return false;
            }
            _product = result.Products.TryGetValue(StoreId, out var p) ? p : null;
            IsSupporter = _product?.IsInUserCollection == true || await HasLicenseAsync();
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("Supporter add-on lookup failed", ex);
            return false;
        }
    }

    /// <summary>
    /// Shows the Store purchase dialog. Returns an error message to show, or null
    /// when the purchase went through or the user cancelled.
    /// </summary>
    public async Task<string?> PurchaseAsync()
    {
        if (_product is null)
        {
            return Loc.S("Supporter_StoreUnavailable");
        }
        try
        {
            var result = await _product.RequestPurchaseAsync();
            switch (result.Status)
            {
                case StorePurchaseStatus.Succeeded:
                case StorePurchaseStatus.AlreadyPurchased:
                    IsSupporter = true;
                    return null;
                case StorePurchaseStatus.NotPurchased:
                    return null; // cancelled
                case StorePurchaseStatus.NetworkError:
                    return Loc.S("Supporter_NetworkError");
                default:
                    return Loc.S("Supporter_PurchaseFailed");
            }
        }
        catch (Exception ex)
        {
            Log.Error("Supporter purchase failed", ex);
            return Loc.S("Supporter_PurchaseFailed");
        }
    }

    /// <summary>Cached app license; also works offline.</summary>
    private async Task<bool> HasLicenseAsync()
    {
        var license = await Context.GetAppLicenseAsync();
        foreach (var addOn in license.AddOnLicenses.Values)
        {
            if (addOn.IsActive &&
                (addOn.InAppOfferToken == OfferToken || addOn.SkuStoreId.StartsWith(StoreId, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }
        return false;
    }
}
