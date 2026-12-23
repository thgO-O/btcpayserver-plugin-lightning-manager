using BTCPayServer;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Plugins.LightningManager.Filters;
using BTCPayServer.Plugins.LightningManager.Services;
using BTCPayServer.Plugins.LightningManager.Wallet;
using Microsoft.Extensions.DependencyInjection;

namespace BTCPayServer.Plugins.LightningManager;

public class LightningManagerPlugin : BaseBTCPayServerPlugin
{
    public override IBTCPayServerPlugin.PluginDependency[] Dependencies { get; } =
    [
        new() { Identifier = nameof(BTCPayServer), Condition = ">=2.5.1" }
    ];

    public override void Execute(IServiceCollection services)
    {
        var assembly = typeof(LightningManagerPlugin).Assembly;
        services.AddPluginTranslations(assembly);
        using var catalog = assembly.GetManifestResourceStream($"{assembly.GetName().Name}.Translations.pt.json")!;
        var messages = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(catalog)!;
        services.AddDefaultTranslations(messages.Keys.ToArray());

        services.AddSingleton<LightningManagerResultStore>();
        services.AddSingleton<LightningManagerChannelConfirmationStore>();
        services.AddSingleton<LightningManagerPaymentConfirmationStore>();
        services.AddSingleton<LightningManagerOperationGuard>();
        services.AddSingleton<IStoreLightningManagerContextFactory, StoreLightningManagerContextFactory>();
        services.AddSingleton<LightningManagerService>();
        services.AddScoped<LightningManagerInternalNodeAuthorizationFilter>();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<WalletAuthorizationStore>();
        services.AddSingleton<WalletDbContextFactory>();
        services.AddSingleton<WalletRepository>();
        services.AddSingleton<WalletService>();
        services.AddHostedService<WalletHostedService>();
        services.AddUIExtension("store-integrations-nav", "LightningManager/LightningManagerStoreNav");
    }
}
