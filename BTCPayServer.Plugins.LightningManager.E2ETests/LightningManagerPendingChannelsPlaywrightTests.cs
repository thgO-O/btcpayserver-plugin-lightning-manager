using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using BTCPayServer.Payments;
using BTCPayServer.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Playwright;
using NBitcoin;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace BTCPayServer.Plugins.LightningManager.E2ETests;

public partial class LightningManagerPlaywrightTests
{
    [Fact(Timeout = 120_000)]
    public async Task CanRefreshPendingChannelStatus()
    {
        const string peer = "0279be667ef9dcbbac55a06295ce870b07029bfcdb2dce28d959f2815b16f81798";
        const string node = "038c0bcbad6a83cc11e8ec8c1cb0f2ffaa39e6ee5ded3d679b9a160ad18d2deda6";
        const string txId = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        var point = txId + ":0";
        long fundingHeight = 0;
        long tipHeight = 800_000;
        long confirmationsRemaining = 3;

        // Control the pending snapshots independently of the real-node fixture's activation depth.
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        await using var lnd = builder.Build();
        var json = new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
        lnd.MapGet("/v1/channels/pending", () =>
        {
            var remaining = Volatile.Read(ref confirmationsRemaining);
            return Results.Json(new
            {
                pending_open_channels = new[]
                {
                    new
                    {
                        confirmation_height = Volatile.Read(ref fundingHeight),
                        confirmations_until_active = remaining >= 0 ? remaining : (long?)null,
                        channel = new { remote_node_pub = peer, channel_point = point, capacity = "100000" }
                    }
                }
            }, json);
        });
        lnd.MapGet("/v1/channels", () => new { channels = Array.Empty<object>() });
        lnd.MapGet("/v1/getinfo", () => new
        {
            identity_pubkey = node,
            block_height = Volatile.Read(ref tipHeight),
            synced_to_chain = true,
            chains = new[] { new { chain = "bitcoin", network = "regtest" } },
            version = "pending-channel-test"
        });
        await lnd.StartAsync(TestContext.Current.CancellationToken);

        var previousDebugPlugins = Environment.GetEnvironmentVariable("DEBUG_PLUGINS");
        var previousPluginDirectory = Environment.GetEnvironmentVariable("BTCPAY_PLUGINDIR");
        var isolatedPluginDirectory = Path.Combine(Path.GetTempPath(), $"lightning-manager-pending-{Guid.NewGuid():N}");
        Directory.CreateDirectory(isolatedPluginDirectory);
        Environment.SetEnvironmentVariable("DEBUG_PLUGINS", GetPluginAssemblyPath());
        Environment.SetEnvironmentVariable("BTCPAY_PLUGINDIR", isolatedPluginDirectory);
        try
        {
            await using var tester = CreatePlaywrightTester(newDb: true);
            tester.Server.PayTester.MockRates = true;
            await tester.StartAsync();
            await tester.RegisterNewUser(true);
            var (_, storeId) = await tester.CreateNewStore();
            await ConfigureCustomBackendAsync(tester, storeId, $"type=lnd-rest;server={lnd.Urls.Single()}/;allowinsecure=true");

            var channelsPath = ManagerUrl(storeId, "channels");
            await tester.GoToUrl(channelsPath);
            var page = tester.Page;
            var channels = page.Locator("#existing-channels");
            var channelPoint = channels.GetByText(OutPoint.Parse(point).ToString(), new() { Exact = true });
            var pending = channels.GetByText("Pending", new() { Exact = true });
            var explorer = channels.GetByRole(AriaRole.Link, new() { Name = "View funding transaction", Exact = true });
            var refresh = channels.GetByRole(AriaRole.Button, new() { Name = "Refresh status", Exact = true });
            await Expect(channelPoint).ToHaveCountAsync(1);
            await Expect(pending).ToBeVisibleAsync();
            await Expect(channels.GetByText("Waiting for the first confirmation", new() { Exact = true })).ToBeVisibleAsync();
            await Expect(channels.GetByText("3 confirmations remaining", new() { Exact = true })).ToBeVisibleAsync();
            await Expect(explorer).ToHaveCountAsync(0);

            Task<IResponse> RefreshAsync() => page.RunAndWaitForResponseAsync(
                () => refresh.ClickAsync(),
                response => response.Request.Method == "GET" && new Uri(response.Url).AbsolutePath == channelsPath,
                new() { Timeout = 10_000 });

            // GetInfo can see a new block while PendingChannels still reports the previous count.
            Volatile.Write(ref fundingHeight, 800_000);
            Volatile.Write(ref confirmationsRemaining, 2);
            Volatile.Write(ref tipHeight, 800_001);
            Assert.True((await RefreshAsync()).Ok);
            await Expect(channels.GetByText("Funding transaction confirmed", new() { Exact = true })).ToBeVisibleAsync();
            await Expect(channels.GetByText("2 confirmations remaining", new() { Exact = true })).ToBeVisibleAsync();
            await Expect(channels.GetByText("2 funding confirmations", new() { Exact = true })).ToHaveCountAsync(0);
            await Expect(channelPoint).ToHaveCountAsync(1);

            Volatile.Write(ref confirmationsRemaining, 1);
            Assert.True((await RefreshAsync()).Ok);
            await Expect(channels.GetByText("1 confirmation remaining", new() { Exact = true })).ToBeVisibleAsync();
            await Expect(channelPoint).ToHaveCountAsync(1);
            await Expect(pending).ToBeVisibleAsync();

            Volatile.Write(ref tipHeight, 800_002);
            Volatile.Write(ref confirmationsRemaining, 0);
            Assert.True((await RefreshAsync()).Ok);
            await Expect(channels.GetByText("Waiting for the channel to finish opening.", new() { Exact = true })).ToBeVisibleAsync();
            await Expect(pending).ToBeVisibleAsync();

            Volatile.Write(ref confirmationsRemaining, -1); // Older LND responses omit the field.
            Assert.True((await RefreshAsync()).Ok);
            await Expect(channels.GetByText("3 funding confirmations", new() { Exact = true })).ToBeVisibleAsync();
            await Expect(channels.GetByText("Required confirmations unavailable.", new() { Exact = true })).ToBeVisibleAsync();

            Volatile.Write(ref tipHeight, 799_999);
            Assert.True((await RefreshAsync()).Ok);
            await Expect(channels.GetByText("Waiting for funding confirmations", new() { Exact = true })).ToBeVisibleAsync();
            await Expect(channels.GetByText("Funding transaction confirmed", new() { Exact = true })).ToHaveCountAsync(0);
            await Expect(channelPoint).ToHaveCountAsync(1);

            const string explorerAddress = "http://127.0.0.1:38000/tx/";
            var transactionLinks = tester.Server.PayTester.GetService<TransactionLinkProviders>();
            var policies = await transactionLinks.SettingsRepository.GetSettingAsync<PoliciesSettings>() ?? new PoliciesSettings();
            policies.BlockExplorerLinks.Add(new()
            {
                PaymentMethodId = PaymentTypes.CHAIN.GetPaymentMethodId("BTC"),
                Link = explorerAddress + "{0}"
            });
            await transactionLinks.SettingsRepository.UpdateSetting(policies);
            await transactionLinks.RefreshTransactionLinkTemplates();
            Assert.True((await RefreshAsync()).Ok);
            await Expect(explorer).ToHaveAttributeAsync("href", explorerAddress + txId);
        }
        finally
        {
            Environment.SetEnvironmentVariable("DEBUG_PLUGINS", previousDebugPlugins);
            Environment.SetEnvironmentVariable("BTCPAY_PLUGINDIR", previousPluginDirectory);
            Directory.Delete(isolatedPluginDirectory, recursive: true);
        }
    }
}
