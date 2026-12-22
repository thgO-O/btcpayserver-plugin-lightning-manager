using BTCPayServer;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Configuration;
using BTCPayServer.Data;
using BTCPayServer.Lightning;
using BTCPayServer.Payments;
using BTCPayServer.Payments.Lightning;
using BTCPayServer.Services;
using BTCPayServer.Services.Invoices;
using Microsoft.Extensions.Options;

namespace BTCPayServer.Plugins.LightningManager.Services;

public sealed class StoreLightningManagerContext
{
    public required string StoreId { get; init; }
    public required string CryptoCode { get; init; }
    public BTCPayNetwork? Network { get; init; }
    public ILightningClient? Client { get; init; }
    public string? BackendType { get; init; }
    public required string BackendFingerprint { get; init; }
    public required string BackendIdentityFingerprint { get; init; }
    public required LightningCapabilities Capabilities { get; init; }
    public string? DisplayName { get; init; }
    public string? NodeHost { get; init; }
    public bool IsInternalNode { get; init; }
    public string? ConfigurationError { get; init; }
    public bool IsConfigured =>
        Client is not null &&
        !string.IsNullOrEmpty(BackendType) &&
        !string.IsNullOrEmpty(BackendFingerprint) &&
        !string.IsNullOrEmpty(BackendIdentityFingerprint) &&
        string.IsNullOrEmpty(ConfigurationError);
}

public interface IStoreLightningManagerContextFactory
{
    StoreLightningManagerContext Create(StoreData store, string cryptoCode);
}

public sealed class StoreLightningManagerContextFactory : IStoreLightningManagerContextFactory
{
    private readonly BTCPayNetworkProvider _networkProvider;
    private readonly PaymentMethodHandlerDictionary _handlers;
    private readonly LightningClientFactoryService _lightningClientFactory;
    private readonly IOptions<LightningNetworkOptions> _lightningNetworkOptions;

    public StoreLightningManagerContextFactory(
        BTCPayNetworkProvider networkProvider,
        PaymentMethodHandlerDictionary handlers,
        LightningClientFactoryService lightningClientFactory,
        IOptions<LightningNetworkOptions> lightningNetworkOptions)
    {
        _networkProvider = networkProvider;
        _handlers = handlers;
        _lightningClientFactory = lightningClientFactory;
        _lightningNetworkOptions = lightningNetworkOptions;
    }

    public StoreLightningManagerContext Create(StoreData store, string cryptoCode)
    {
        if (!LightningManagerCrypto.IsSupported(cryptoCode))
        {
            return CreateUnavailableContext(
                store,
                cryptoCode?.ToUpperInvariant() ?? string.Empty,
                LightningManagerCrypto.UnsupportedMessage);
        }

        cryptoCode = LightningManagerCrypto.Bitcoin;
        var network = _networkProvider.GetNetwork<BTCPayNetwork>(cryptoCode);
        if (network is null)
        {
            return CreateUnavailableContext(store, cryptoCode, "Unsupported cryptocurrency.");
        }

        var paymentMethodId = PaymentTypes.LN.GetPaymentMethodId(cryptoCode);
        var config = store.GetPaymentMethodConfig<LightningPaymentMethodConfig>(paymentMethodId, _handlers);
        if (config is null)
        {
            return CreateUnavailableContext(store, cryptoCode, "Lightning is not configured for this store.");
        }

        var connectionString = config.GetExternalLightningUrl();
        var isInternalNode = false;
        if (connectionString is null)
        {
            if (!config.IsInternalNode)
            {
                return CreateUnavailableContext(store, cryptoCode, "Lightning configuration is invalid.");
            }

            isInternalNode = true;
            if (!_lightningNetworkOptions.Value.InternalLightningByCryptoCode.TryGetValue(cryptoCode, out connectionString))
            {
                return CreateUnavailableContext(
                    store,
                    cryptoCode,
                    "BTCPay Server's internal BTC Lightning node is not configured.",
                    isInternalNode: true);
            }
        }

        const string unsupportedInternal = "BTCPay Server's internal Lightning backend is not supported by Lightning Manager.";
        try
        {
            var capabilities = LightningCapabilityService.GetCapabilities(connectionString);
            if (!capabilities.HasAny)
            {
                return CreateUnavailableContext(
                    store,
                    cryptoCode,
                    isInternalNode ? unsupportedInternal : "Lightning backend is not supported by Lightning Manager.",
                    isInternalNode);
            }

            var client = config.CreateLightningClient(network, _lightningNetworkOptions.Value, _lightningClientFactory);
            var displayName = client.GetDisplayName(connectionString);
            return new StoreLightningManagerContext
            {
                StoreId = store.Id,
                CryptoCode = cryptoCode,
                Network = network,
                Client = client,
                BackendType = LightningBackendTypes.TryGet(connectionString),
                BackendFingerprint = LightningBackendTypes.GetFingerprint(
                    isInternalNode ? $"internal:{connectionString}" : connectionString),
                BackendIdentityFingerprint = LightningBackendTypes.GetIdentityFingerprint(connectionString),
                Capabilities = capabilities,
                DisplayName = isInternalNode ? $"{displayName} · Internal" : displayName,
                NodeHost = client.GetServerUri(connectionString)?.Host,
                IsInternalNode = isInternalNode
            };
        }
        catch (Exception)
        {
            return CreateUnavailableContext(
                store,
                cryptoCode,
                isInternalNode ? unsupportedInternal : "Lightning backend unavailable.",
                isInternalNode);
        }
    }

    private static StoreLightningManagerContext CreateUnavailableContext(
        StoreData store,
        string cryptoCode,
        string configurationError,
        bool isInternalNode = false)
    {
        return new StoreLightningManagerContext
        {
            StoreId = store.Id,
            CryptoCode = cryptoCode,
            BackendFingerprint = string.Empty,
            BackendIdentityFingerprint = string.Empty,
            Capabilities = LightningCapabilities.None,
            IsInternalNode = isInternalNode,
            ConfigurationError = configurationError
        };
    }

}
