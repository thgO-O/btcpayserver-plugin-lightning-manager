using BTCPayServer.Plugins.LightningManager.Controllers;
using Microsoft.AspNetCore.Mvc;

namespace BTCPayServer.Plugins.LightningManager.Services;

internal static class LightningWalletUrls
{
    // The service worker controls /wallet/ and its children. The trailing slash matters.
    public static string LightningWalletRoot(this IUrlHelper url, string storeId) =>
        url.Action(nameof(LightningWalletController.Home), "LightningWallet", new { storeId })!.TrimEnd('/') + "/";
}
