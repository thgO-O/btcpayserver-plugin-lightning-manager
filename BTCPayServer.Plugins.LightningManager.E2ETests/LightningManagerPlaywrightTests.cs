using System.Globalization;
using System.Text.RegularExpressions;
using BTCPayServer.Lightning;
using BTCPayServer.Services;
using BTCPayServer.Tests;
using BTCPayServer.Tests.Lnd;
using Microsoft.Playwright;
using NBitcoin;
using Xunit;
using ZXing;
using static Microsoft.Playwright.Assertions;

namespace BTCPayServer.Plugins.LightningManager.E2ETests;

[CollectionDefinition("Lightning Manager E2E", DisableParallelization = true)]
public sealed class LightningManagerE2ECollection;

[Trait("Playwright", "Playwright")]
[Trait("Lightning", "Lightning")]
[Collection("Lightning Manager E2E")]
public partial class LightningManagerPlaywrightTests(ITestOutputHelper output) : UnitTestBase(output)
{
    private const long ChannelAmountSats = 100_000;
    private const long PaymentAmountSats = 500;
    private const long MaxFeeSats = 100;
    private const float NavigationTimeoutMilliseconds = 60_000;
    private static string EclairConnection =>
        Environment.GetEnvironmentVariable("TEST_ECLAIR") ?? "type=eclair;server=http://127.0.0.1:4570/;password=lightning-manager-e2e";
    private const string CustomerLndConnection =
        "http://lnd:lnd@127.0.0.1:35532/";
    private const string PendingChannelMessage =
        "Channel opening may already be pending. Check the Lightning node before retrying.";
    private const string InternalNodeNotice =
        "You are managing BTCPay Server's shared internal Lightning node. Its balance, payments, peers, and channels are server-wide and are not isolated to this store.";

    [Fact(Timeout = 120_000)]
    public async Task CanScanInvoiceWithoutSubmittingPayment()
    {
        var previousDebugPlugins = Environment.GetEnvironmentVariable("DEBUG_PLUGINS");
        var previousPluginDirectory = Environment.GetEnvironmentVariable("BTCPAY_PLUGINDIR");
        var isolatedPluginDirectory = Path.Combine(Path.GetTempPath(), $"lightning-manager-qr-{Guid.NewGuid():N}");
        Directory.CreateDirectory(isolatedPluginDirectory);
        Environment.SetEnvironmentVariable("DEBUG_PLUGINS", GetPluginAssemblyPath());
        Environment.SetEnvironmentVariable("BTCPAY_PLUGINDIR", isolatedPluginDirectory);
        try
        {
            await using var tester = CreatePlaywrightTester(newDb: true);
            tester.Server.ActivateLightning(LightningTestImplementation.CoreLightning);
            // Start the server with CSP before the browser harness switches its default to NoCSP.
            tester.Server.PayTester.NoCSP = false;
            await tester.Server.StartAsync();
            await tester.StartAsync();
            await tester.RegisterNewUser(true);
            var (_, storeId) = await tester.CreateNewStore();
            var recipient = new LndMockTester(tester.Server, "TEST_CUSTOMERLND", CustomerLndConnection,
                "customer_lnd", Network.RegTest).Client;
            var eclair = new LightningClientFactory(Network.RegTest).Create(EclairConnection);
            await ConfigureBackendAsync(tester, storeId, CreateScenario(tester, ManagedBackend.Eclair, eclair, recipient));
            var invoice = await recipient.CreateInvoice(LightMoney.Satoshis(PaymentAmountSats),
                "Lightning Manager QR test", TimeSpan.FromMinutes(5), TestContext.Current.CancellationToken);
            await tester.GoToUrl(ManagerUrl(storeId, "send"));
            var response = await tester.Page.ReloadAsync();
            Assert.NotNull(response);
            Assert.Contains("script-src", response.Headers["content-security-policy"]);
            Assert.Contains("'unsafe-eval'", response.Headers["content-security-policy"]);
            await tester.Page.Locator("#bolt11").FillAsync("Keep this invoice when cancelling");
            var modal = await OpenInvoiceScannerAsync(tester.Page);
            await modal.GetByRole(AriaRole.Button, new() { Name = "Close", Exact = true }).ClickAsync();
            await Expect(modal).ToBeHiddenAsync();
            await Expect(tester.Page.Locator("#bolt11")).ToHaveValueAsync("Keep this invoice when cancelling");
            await ScanInvoiceAsync(tester.Page, invoice.BOLT11);
            await ScanInvoiceAsync(tester.Page, $"LIGHTNING:{invoice.BOLT11.ToUpperInvariant()}");
            await Expect(tester.Page.Locator("#execute-payment-form")).ToHaveCountAsync(0);
            await Expect(tester.Page.Locator("[aria-label='Payment progress'] [aria-current='step'] > span:last-child"))
                .ToHaveTextAsync("Invoice");
            response = await tester.Page.RunAndWaitForResponseAsync(
                () => tester.Page.GetByRole(AriaRole.Button, new() { Name = "Review payment" }).ClickAsync(),
                result => result.Url.EndsWith("/send/preview", StringComparison.Ordinal) && result.Request.Method == "POST");
            Assert.Contains("script-src", response.Headers["content-security-policy"]);
            Assert.DoesNotContain("'unsafe-eval'", response.Headers["content-security-policy"]);
            await Expect(tester.Page.GetByRole(AriaRole.Heading, new() { Name = "Review payment" })).ToBeVisibleAsync();
            await Expect(tester.Page.Locator("#execute-payment-form input[name=bolt11]")).ToHaveValueAsync(invoice.BOLT11);
            await Expect(tester.Page.Locator("#ScanInvoice")).ToHaveCountAsync(0);
            await Expect(tester.Page.Locator("#scanInvoiceModal")).ToHaveCountAsync(0);
        }
        finally
        {
            Environment.SetEnvironmentVariable("DEBUG_PLUGINS", previousDebugPlugins);
            Environment.SetEnvironmentVariable("BTCPAY_PLUGINDIR", previousPluginDirectory);
            Directory.Delete(isolatedPluginDirectory, recursive: true);
        }
    }

    [Theory(Timeout = 360_000)]
    [InlineData(ManagedBackend.Cln)]
    [InlineData(ManagedBackend.Lnd)]
    [InlineData(ManagedBackend.Eclair)]
    [InlineData(ManagedBackend.InternalCln)]
    [InlineData(ManagedBackend.InternalLnd)]
    public async Task CanManageBackendThroughPluginUi(ManagedBackend backend)
    {
        var previousDebugPlugins = Environment.GetEnvironmentVariable("DEBUG_PLUGINS");
        var previousPluginDirectory = Environment.GetEnvironmentVariable("plugindir");
        var previousBtcpayPluginDirectory = Environment.GetEnvironmentVariable("BTCPAY_PLUGINDIR");
        var isolatedPluginDirectory = Path.Combine(
            Path.GetTempPath(),
            $"lightning-manager-e2e-{Guid.NewGuid():N}");
        Directory.CreateDirectory(isolatedPluginDirectory);

        Environment.SetEnvironmentVariable("DEBUG_PLUGINS", GetPluginAssemblyPath() + ";" + typeof(WalletWebAuthnTestPlugin).Assembly.Location);
        Environment.SetEnvironmentVariable("plugindir", isolatedPluginDirectory);
        Environment.SetEnvironmentVariable("BTCPAY_PLUGINDIR", isolatedPluginDirectory);

        try
        {
            await using var tester = CreatePlaywrightTester($"LightningManager{backend}E2E", newDb: true);
            var previousMerchantLnd = Environment.GetEnvironmentVariable("TEST_MERCHANTLND");
            try
            {
                if (backend == ManagedBackend.InternalLnd)
                {
                    // Give internal LND its own peer/channel pair in the shared regtest fixture.
                    Environment.SetEnvironmentVariable("TEST_MERCHANTLND",
                        Environment.GetEnvironmentVariable("TEST_CUSTOMERLND") ?? CustomerLndConnection);
                }
                tester.Server.ActivateLightning(backend == ManagedBackend.InternalLnd
                    ? LightningTestImplementation.LND : LightningTestImplementation.CoreLightning);
            }
            finally
            {
                Environment.SetEnvironmentVariable("TEST_MERCHANTLND", previousMerchantLnd);
            }

            var eclair = new LightningClientFactory(Network.RegTest).Create(EclairConnection);
            var customerLnd = new LndMockTester(
                tester.Server,
                "TEST_CUSTOMERLND",
                CustomerLndConnection,
                "customer_lnd",
                Network.RegTest).Client;
            var scenario = CreateScenario(tester, backend, eclair, customerLnd);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));

            await EnsureSpendableCoinbaseAsync(tester, timeout.Token);
            var managedInfo = await scenario.Managed.GetInfo(timeout.Token);
            var recipientInfo = await scenario.Recipient.GetInfo(timeout.Token);
            Assert.NotNull(managedInfo);
            Assert.NotNull(recipientInfo);
            if (scenario.ExpectedVersionPrefix is not null)
            {
                Assert.StartsWith(
                    scenario.ExpectedVersionPrefix,
                    managedInfo.Version,
                    StringComparison.Ordinal);
            }

            var managedNode = RequiredNodeInfo(managedInfo);
            var recipientNode = RequiredNodeInfo(recipientInfo);
            var existingChannel = (await scenario.Managed.ListChannels(timeout.Token))
                .Any(channel => channel.RemoteNode == recipientNode.NodeId);
            Assert.False(
                existingChannel,
                $"The disposable fixture already has a {scenario.Name} channel to the test recipient. " +
                "Recreate its volumes before rerunning this channel-opening test.");

            // Start the host with its real CSP before the core browser helper sets NoCSP.
            tester.Server.PayTester.NoCSP = false;
            await tester.Server.StartAsync();
            // Match the core WebAuthn tests: a trustworthy localhost origin is required.
            tester.ServerUri = new Uri(tester.Server.PayTester.ServerUriWithIP.AbsoluteUri.Replace("127.0.0.1", "localhost", StringComparison.Ordinal));
            await tester.StartAsync();
            tester.Page.SetDefaultNavigationTimeout(NavigationTimeoutMilliseconds);

            var adminEmail = await tester.RegisterNewUser(true);
            var (_, storeId) = await tester.CreateNewStore();

            string? nonAdminOwner = null;
            if (scenario.IsInternalNode)
            {
                await tester.Logout();
                await tester.GoToRegister();
                nonAdminOwner = await tester.RegisterNewUser();
                await tester.SkipWizard();
                await tester.Logout();
                await tester.GoToLogin();
                await tester.LogIn(adminEmail);
                await tester.AddUserToStore(storeId, nonAdminOwner, "Owner");
            }

            await ConfigureBackendAsync(tester, storeId, scenario);
            await FundNodeAsync(tester, storeId, scenario, timeout.Token);
            await AssertOverviewAsync(tester, storeId, scenario);
            await OpenChannelAsync(tester, storeId, recipientNode, scenario.IsInternalNode);
            string? pendingPoint = null;
            if (backend is ManagedBackend.Lnd or ManagedBackend.InternalLnd)
            {
                await tester.GoToUrl(ManagerUrl(storeId, "channels"));
                var pendingCard = tester.Page.Locator("div.border.rounded.p-3")
                    .Filter(new() { HasText = recipientNode.NodeId.ToString() });
                await Expect(pendingCard).ToHaveCountAsync(1);
                await Expect(pendingCard.GetByText("Pending", new() { Exact = true })).ToBeVisibleAsync();
                await Expect(pendingCard.GetByText("100,000 sats", new() { Exact = true })).ToBeVisibleAsync();
                await Expect(pendingCard.GetByText("Waiting for the first confirmation", new() { Exact = true })).ToBeVisibleAsync();
                await tester.Page.RunAndWaitForResponseAsync(
                    () => tester.Page.GetByRole(AriaRole.Button, new() { Name = "Refresh status", Exact = true }).ClickAsync(),
                    response => response.Request.Method == "GET" && new Uri(response.Url).AbsolutePath == ManagerUrl(storeId, "channels"));
                await Expect(pendingCard.GetByText("Waiting for the first confirmation", new() { Exact = true })).ToBeVisibleAsync();
                await Expect(pendingCard.GetByText(new Regex("^[1-9][0-9]* confirmations? remaining$"))).ToBeVisibleAsync();
                await Expect(pendingCard.Locator("[role=progressbar]")).ToHaveCountAsync(0);
                pendingPoint = await VisibleTextAsync(pendingCard.Locator(".font-monospace").Nth(1));
                Assert.True(OutPoint.TryParse(pendingPoint, out _));
                var artifacts = Environment.GetEnvironmentVariable("TESTS_ARTIFACTS_DIR");
                if (!string.IsNullOrEmpty(artifacts))
                    await tester.Page.ScreenshotAsync(new()
                    {
                        Path = Path.Combine(artifacts, $"pending-{scenario.Name.Replace(' ', '-')}.png"),
                        FullPage = true
                    });
            }
            await ConnectPeerAsync(tester, storeId, recipientNode, scenario.IsInternalNode);

            await tester.Server.ExplorerNode.GenerateAsync(6, timeout.Token);
            await WaitForChainSyncAsync(tester, scenario, timeout.Token);
            await WaitForActiveChannelAsync(
                scenario,
                recipientNode.NodeId,
                managedNode.NodeId,
                timeout.Token);
            await WaitForActiveChannelInUiAsync(
                tester,
                storeId,
                recipientNode.NodeId,
                scenario.Name,
                timeout.Token);
            if (pendingPoint is not null)
                await Expect(tester.Page.GetByText(pendingPoint, new() { Exact = true })).ToHaveCountAsync(1);

            await LightningRouteReadiness.WaitAsync(scenario.Managed, recipientNode.NodeId, PaymentAmountSats, timeout.Token);
            await PayThroughUiAsync(
                tester,
                storeId,
                scenario,
                $"{scenario.Name} fixed",
                amountless: false,
                timeout.Token);
            await PayThroughUiAsync(
                tester,
                storeId,
                scenario,
                $"{scenario.Name} amountless",
                amountless: true,
                timeout.Token);

            if (backend != ManagedBackend.Eclair)
                await AssertWalletModeAsync(tester, storeId, scenario, timeout.Token);

            await tester.Page.AssertNoError();
            if (nonAdminOwner is not null)
            {
                tester.Server.PayTester.GetService<PoliciesSettings>()
                    .AllowLightningInternalNodeForAll = true;
                await AssertInternalNodeDeniedForNonAdminOwnerAsync(tester, storeId, nonAdminOwner);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("DEBUG_PLUGINS", previousDebugPlugins);
            Environment.SetEnvironmentVariable("plugindir", previousPluginDirectory);
            Environment.SetEnvironmentVariable("BTCPAY_PLUGINDIR", previousBtcpayPluginDirectory);
            if (Directory.Exists(isolatedPluginDirectory))
            {
                Directory.Delete(isolatedPluginDirectory, recursive: true);
            }
        }
    }

    private static BackendScenario CreateScenario(
        PlaywrightTester tester,
        ManagedBackend backend,
        ILightningClient eclair,
        ILightningClient customerLnd)
    {
        return backend switch
        {
            ManagedBackend.Cln => new BackendScenario(
                "CLN",
                tester.Server.MerchantLightningD,
                customerLnd,
                LightningTestImplementation.CoreLightning,
                null),
            ManagedBackend.Lnd => new BackendScenario(
                "LND",
                tester.Server.MerchantLnd.Client,
                customerLnd,
                LightningTestImplementation.LND,
                null),
            ManagedBackend.Eclair => new BackendScenario(
                "Eclair",
                eclair,
                tester.Server.CustomerLightningD,
                null,
                "0.8"),
            ManagedBackend.InternalCln => new BackendScenario(
                "Internal CLN",
                tester.Server.MerchantLightningD,
                tester.Server.MerchantLnd.Client,
                LightningTestImplementation.Internal,
                null,
                true),
            ManagedBackend.InternalLnd => new BackendScenario(
                "Internal LND",
                customerLnd,
                tester.Server.CustomerLightningD,
                LightningTestImplementation.Internal,
                null,
                true),
            _ => throw new ArgumentOutOfRangeException(nameof(backend), backend, null)
        };
    }

    private static async Task EnsureSpendableCoinbaseAsync(
        PlaywrightTester tester,
        CancellationToken cancellationToken)
    {
        if (await tester.Server.ExplorerNode.GetBlockCountAsync() <=
            tester.Server.ExplorerNode.Network.Consensus.CoinbaseMaturity)
        {
            await tester.Server.ExplorerNode.GenerateAsync(
                tester.Server.ExplorerNode.Network.Consensus.CoinbaseMaturity + 1,
                cancellationToken);
        }
    }

    private static async Task FundNodeAsync(
        PlaywrightTester tester,
        string storeId,
        BackendScenario scenario,
        CancellationToken cancellationToken)
    {
        var balanceBefore = (await scenario.Managed.GetBalance(cancellationToken)).OnchainBalance.Confirmed;
        await tester.GoToUrl(ManagerUrl(storeId, "overview"));
        await tester.Page.GetByRole(AriaRole.Button, new() { Name = "Add funds to node", Exact = true }).ClickAsync();
        await AssertInternalNodeNoticeAsync(tester, scenario.IsInternalNode);
        await Expect(tester.Page.Locator("#node-deposit-address")).ToBeVisibleAsync();
        var addressText = await tester.Page.Locator("#node-deposit-address").InnerTextAsync();
        var address = BitcoinAddress.Create(addressText, Network.RegTest);
        await Expect(tester.Page.GetByRole(AriaRole.Link, new() { Name = "Open in wallet" }))
            .ToHaveAttributeAsync("href", $"bitcoin:{addressText}");
        var qrImage = tester.Page.Locator("img.qr-code");
        await Expect(qrImage).ToBeVisibleAsync();
        var pixels = await qrImage.EvaluateAsync<QrPixels>("""
            async image => {
                await image.decode();
                const canvas = document.createElement('canvas');
                canvas.width = image.naturalWidth;
                canvas.height = image.naturalHeight;
                const context = canvas.getContext('2d');
                context.drawImage(image, 0, 0);
                const rgba = context.getImageData(0, 0, canvas.width, canvas.height).data;
                return {
                    Width: canvas.width,
                    Height: canvas.height,
                    Data: btoa(Array.from(rgba, value => String.fromCharCode(value)).join(''))
                };
            }
            """);
        // The canvas contains the original QR bitmap, without a surrounding scene to search.
        var qrReader = new BarcodeReaderGeneric
        {
            Options = { PureBarcode = true, PossibleFormats = [BarcodeFormat.QR_CODE] }
        };
        var decodedQr = qrReader.Decode(
            Convert.FromBase64String(pixels.Data), pixels.Width, pixels.Height,
            RGBLuminanceSource.BitmapFormat.RGBA32);
        Assert.NotNull(decodedQr);
        Assert.Equal($"bitcoin:{addressText}", decodedQr.Text);

        await tester.Page.Context.GrantPermissionsAsync(["clipboard-read", "clipboard-write"],
            new() { Origin = new Uri(tester.Page.Url).GetLeftPart(UriPartial.Authority) });
        try
        {
            // A no-op copy must fail even if an earlier scenario copied the same address.
            await tester.Page.EvaluateAsync("() => navigator.clipboard.writeText('not-the-deposit-address')");
            var copyButton = tester.Page.GetByRole(AriaRole.Button, new() { Name = "Copy address", Exact = true });
            await copyButton.ClickAsync();
            await Expect(tester.Page.Locator("[data-clipboard-target='#node-deposit-address']"))
                .ToHaveTextAsync("Copied");
            Assert.Equal(addressText, await tester.Page.EvaluateAsync<string>("() => navigator.clipboard.readText()"));
        }
        finally
        {
            await tester.Page.Context.ClearPermissionsAsync();
        }
        var artifactsDirectory = Environment.GetEnvironmentVariable("TESTS_ARTIFACTS_DIR");
        if (!string.IsNullOrEmpty(artifactsDirectory))
        {
            Directory.CreateDirectory(artifactsDirectory);
            await tester.Page.ScreenshotAsync(new()
            {
                Path = Path.Combine(artifactsDirectory, $"funding-{scenario.Name.Replace(' ', '-')}.png"),
                FullPage = true
            });
        }
        await tester.Server.ExplorerNode.SendToAddressAsync(address, Money.Coins(0.01m), cancellationToken);
        await tester.Server.ExplorerNode.GenerateAsync(6, cancellationToken);
        await WaitForChainSyncAsync(tester, scenario, cancellationToken);

        await WaitUntilAsync(
            async () => (await scenario.Managed.GetBalance(cancellationToken)).OnchainBalance.Confirmed >=
                        balanceBefore + Money.Coins(0.01m),
            $"{scenario.Name} did not observe its confirmed funding transaction.",
            cancellationToken);
    }

    private static async Task ConfigureBackendAsync(
        PlaywrightTester tester,
        string storeId,
        BackendScenario scenario)
    {
        if (scenario.ConnectionType is { } connectionType)
        {
            await tester.AddLightningNode(connectionType);
            return;
        }

        await ConfigureCustomBackendAsync(tester, storeId, EclairConnection);
    }

    private static async Task ConfigureCustomBackendAsync(PlaywrightTester tester, string storeId, string connection)
    {
        await tester.GoToUrl($"/stores/{storeId}/lightning/BTC/setup");
        await tester.Page.ClickAsync("label[for=\"LightningNodeType-Custom\"]");
        await tester.Page.Locator("#ConnectionString").FillAsync(connection);
        await tester.ClickPagePrimary();
        await tester.FindAlertMessage(partialText: "BTC Lightning node updated.");
    }

    private static async Task AssertOverviewAsync(
        PlaywrightTester tester,
        string storeId,
        BackendScenario scenario)
    {
        await tester.GoToUrl(ManagerUrl(storeId, "overview"));
        await AssertInternalNodeNoticeAsync(tester, scenario.IsInternalNode);
        await Expect(tester.Page.GetByRole(AriaRole.Heading, new() { Name = "BTC Lightning Manager" }))
            .ToBeVisibleAsync();

        foreach (var capability in new[]
                 {
                     "Info", "Balance", "Pay BOLT11", "Amountless BOLT11", "Set Max Fee",
                     "Connect Peer", "Open Channel", "List Channels"
                 })
        {
            await Expect(tester.Page.Locator(".badge.bg-success").Filter(new() { HasText = capability }))
                .ToHaveCountAsync(1);
        }

        var version = tester.Page.Locator("dt:has-text(\"Version\") + dd");
        await Expect(version).ToHaveTextAsync(new Regex("\\S+"));
        if (scenario.ExpectedVersionPrefix is not null)
        {
            await Expect(version).ToContainTextAsync(scenario.ExpectedVersionPrefix);
        }

        await Expect(tester.Page.Locator(
                ".card:has(h3:has-text(\"Onchain Balance\")) dt:text-is(\"Confirmed\") + dd"))
            .ToHaveTextAsync(new Regex("^[1-9][0-9,]* sats \\("));
        if (scenario.IsInternalNode)
        {
            await Expect(tester.Page.Locator("dt:has-text(\"Node\") + dd"))
                .ToHaveTextAsync(scenario.Name == "Internal LND" ? "LND · Internal" : "Core Lightning · Internal");
        }

        await Expect(tester.Page.Locator(".alert-warning"))
            .ToHaveCountAsync(scenario.IsInternalNode ? 1 : 0);

        foreach (var page in new[] { "send", "channels" })
        {
            await Expect(tester.Page.Locator($"a[href$=\"/manager/{page}\"]"))
                .ToHaveCountAsync(1);
        }

        await Expect(tester.Page.Locator("a[href$=\"/manager/peers\"]")).ToHaveCountAsync(0);
        await tester.Page.AssertNoError();
    }

    private static async Task ConnectPeerAsync(
        PlaywrightTester tester,
        string storeId,
        NodeInfo remoteNode,
        bool isInternalNode)
    {
        await tester.GoToUrl(ManagerUrl(storeId, "channels"));
        await tester.Page.GetByRole(AriaRole.Link, new() { Name = "Manage peers", Exact = true }).ClickAsync();
        await AssertInternalNodeNoticeAsync(tester, isInternalNode);
        await tester.Page.Locator("#nodeUri").FillAsync(remoteNode.ToString());
        await tester.Page.GetByRole(AriaRole.Button, new() { Name = "Connect peer" }).ClickAsync();
        await tester.FindAlertMessage(partialText: "Connected to peer successfully.");
    }

    private static async Task OpenChannelAsync(
        PlaywrightTester tester,
        string storeId,
        NodeInfo remoteNode,
        bool isInternalNode)
    {
        await tester.GoToUrl(ManagerUrl(storeId, "channels"));
        await AssertInternalNodeNoticeAsync(tester, isInternalNode);
        await tester.Page.Locator("#channelNodeUri").FillAsync(remoteNode.ToString());
        await tester.Page.Locator("#channelAmountSats")
            .FillAsync(ChannelAmountSats.ToString(CultureInfo.InvariantCulture));
        await tester.Page.Locator("#feeRateSatsPerByte").FillAsync("1");
        await tester.Page.GetByRole(AriaRole.Button, new() { Name = "Preview channel open" }).ClickAsync();

        await Expect(tester.Page.GetByRole(AriaRole.Heading, new() { Name = "Confirm Channel Open" }))
            .ToBeVisibleAsync();
        await Expect(tester.Page.Locator("#open-channel-form input[name=confirmationToken]"))
            .ToHaveValueAsync(new Regex("^[0-9a-f]{32}$"));
        await Expect(tester.Page.Locator("#open-channel-form input[name=nodeUri]"))
            .ToHaveValueAsync(remoteNode.ToString());
        await Expect(tester.Page.Locator("#open-channel-form input[name=channelAmountSats]"))
            .ToHaveValueAsync(ChannelAmountSats.ToString(CultureInfo.InvariantCulture));

        await tester.Page.GetByRole(AriaRole.Button, new() { Name = "Open channel", Exact = true })
            .ClickAsync(new() { Timeout = NavigationTimeoutMilliseconds });
        Assert.Matches("[?&]resultId=[0-9a-f]{32}(?:&|$)", tester.Page.Url);
        var result = await VisibleTextAsync(tester.Page.Locator(".alert-success, .alert-danger").First);
        Assert.True(
            result is "Channel opening request submitted." or PendingChannelMessage,
            $"Unexpected channel result: {result}");
    }

    private static async Task PayThroughUiAsync(
        PlaywrightTester tester,
        string storeId,
        BackendScenario scenario,
        string description,
        bool amountless,
        CancellationToken cancellationToken)
    {
        var expectedAmount = LightMoney.Satoshis(PaymentAmountSats);
        var invoice = await scenario.Recipient.CreateInvoice(
            amountless ? LightMoney.Zero : expectedAmount,
            $"Lightning Manager UI E2E {description} {Guid.NewGuid():N}",
            TimeSpan.FromMinutes(5),
            cancellationToken);
        var parsedInvoice = BOLT11PaymentRequest.Parse(invoice.BOLT11, Network.RegTest);

        await tester.GoToUrl(ManagerUrl(storeId, "send"));
        await AssertInternalNodeNoticeAsync(tester, scenario.IsInternalNode);
        await Expect(tester.Page.Locator("[aria-label='Payment progress'] [aria-current='step'] > span:last-child"))
            .ToHaveTextAsync("Invoice");
        await tester.Page.Locator("#bolt11").FillAsync($"LIGHTNING:{invoice.BOLT11.ToUpperInvariant()}");
        var amountInput = tester.Page.Locator("#amountSats");
        await Expect(amountInput).ToHaveCountAsync(1);
        if (amountless)
        {
            await amountInput.FillAsync(PaymentAmountSats.ToString(CultureInfo.InvariantCulture));
        }
        else
        {
            await Expect(amountInput).ToHaveValueAsync(string.Empty);
        }

        var cln = scenario.Managed is BTCPayServer.Lightning.CLightning.CLightningClient;
        await Expect(tester.Page.Locator("[name=feeUnit]")).ToHaveCountAsync(cln ? 1 : 0);
        var percentage = !amountless && cln;
        if (percentage) await tester.Page.Locator("[name=feeUnit]").SelectOptionAsync("percent");
        await tester.Page.Locator("#maxFeeSats").FillAsync(percentage ? "0.4" : MaxFeeSats.ToString(CultureInfo.InvariantCulture));
        await tester.Page.GetByRole(AriaRole.Button, new() { Name = "Review payment" }).ClickAsync();
        await Expect(tester.Page.GetByRole(AriaRole.Heading, new() { Name = "Review payment" }))
            .ToBeVisibleAsync();
        await Expect(tester.Page.Locator("[aria-label='Payment progress'] [aria-current='step'] > span:last-child"))
            .ToHaveTextAsync("Review");
        if (percentage)
            await Expect(tester.Page.GetByText("0.4% (2 sats)", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(tester.Page.Locator("#execute-payment-form input[name=confirmationToken]"))
            .ToHaveValueAsync(new Regex("^[0-9a-f]{32}$"));
        await Expect(tester.Page.Locator("#payment-amount"))
            .ToHaveTextAsync($"{PaymentAmountSats.ToString("N0", CultureInfo.InvariantCulture)} sats");
        await Expect(tester.Page.GetByText(
                amountless
                    ? "You set the amount for this amountless invoice."
                    : "The invoice amount is signed and cannot be changed.",
                new() { Exact = true }))
            .ToBeVisibleAsync();

        await tester.Page.GetByRole(
                AriaRole.Button,
                new()
                {
                    Name = $"Pay {PaymentAmountSats.ToString("N0", CultureInfo.InvariantCulture)} sats",
                    Exact = true
                })
            .ClickAsync(new() { Timeout = NavigationTimeoutMilliseconds });
        Assert.Matches("[?&]resultId=[0-9a-f]{32}(?:&|$)", tester.Page.Url);
        await Expect(tester.Page.GetByRole(AriaRole.Heading, new() { Name = "Payment sent" }))
            .ToBeVisibleAsync();
        await Expect(tester.Page.Locator("[aria-label='Payment progress'] [aria-current='step'] > span:last-child"))
            .ToHaveTextAsync("Done");
        await Expect(tester.Page.Locator("#payment-status")).ToHaveTextAsync("Settled");

        await tester.Page.GetByRole(AriaRole.Button, new() { Name = "Show technical details" }).ClickAsync();
        await Expect(tester.Page.Locator("#payment-hash code"))
            .ToHaveTextAsync(parsedInvoice.PaymentHash!.ToString());
        await Expect(tester.Page.Locator("#payment-preimage code"))
            .ToHaveTextAsync(new Regex("^[0-9a-f]{64}$"));

        var totalAmountSats = ParseSats(await VisibleTextAsync(tester.Page.Locator("#payment-total")));
        var feeAmountSats = ParseSats(await VisibleTextAsync(tester.Page.Locator("#payment-fee")));
        Assert.Equal(PaymentAmountSats + feeAmountSats, totalAmountSats);

        await WaitUntilAsync(
            async () =>
            {
                var settled = await scenario.Recipient.GetInvoice(invoice.Id, cancellationToken);
                return settled.Status == LightningInvoiceStatus.Paid && settled.AmountReceived == expectedAmount;
            },
            "The destination did not receive the expected payment amount.",
            cancellationToken);
    }

    private static async Task AssertInternalNodeDeniedForNonAdminOwnerAsync(
        PlaywrightTester tester,
        string storeId,
        string ownerEmail)
    {
        await tester.GoToUrl(ManagerUrl(storeId, "overview"));
        await tester.Logout();
        await tester.LogIn(ownerEmail);
        await tester.GoToUrl($"/stores/{storeId}");

        await Expect(tester.Page.Locator($"a[href$=\"{ManagerUrl(storeId, "overview")}\"]"))
            .ToHaveCountAsync(0);
        await tester.AssertPageAccess(false, ManagerUrl(storeId, "overview"));
        await tester.AssertPageAccess(false, ManagerUrl(storeId, "fund"));
        await tester.AssertPageAccess(false, $"/stores/{storeId}/lightning/BTC/wallet/");
        await tester.AssertPageAccess(false, $"/stores/{storeId}/lightning/BTC/wallet/settings");
        await tester.AssertPageAccess(false, $"/stores/{storeId}/lightning/BTC/wallet/operations/{Guid.NewGuid()}/status");
    }

    private static async Task AssertInternalNodeNoticeAsync(
        PlaywrightTester tester,
        bool isInternalNode)
    {
        var notice = tester.Page.GetByText(InternalNodeNotice, new() { Exact = true });
        await Expect(notice).ToHaveCountAsync(isInternalNode ? 1 : 0);
        if (isInternalNode)
        {
            await Expect(notice).ToBeVisibleAsync();
        }
    }

    private static async Task WaitForChainSyncAsync(
        PlaywrightTester tester,
        BackendScenario scenario,
        CancellationToken cancellationToken)
    {
        await WaitUntilAsync(
            async () =>
            {
                var blockCount = await tester.Server.ExplorerNode.GetBlockCountAsync();
                var managedInfo = await scenario.Managed.GetInfo(cancellationToken);
                var recipientInfo = await scenario.Recipient.GetInfo(cancellationToken);
                return managedInfo.BlockHeight == blockCount && recipientInfo.BlockHeight == blockCount;
            },
            $"{scenario.Name} or its test recipient did not synchronize to the Bitcoin tip.",
            cancellationToken);
    }

    private static async Task WaitForActiveChannelAsync(
        BackendScenario scenario,
        PubKey managedRemoteNode,
        PubKey recipientRemoteNode,
        CancellationToken cancellationToken)
    {
        await WaitUntilAsync(
            async () =>
            {
                try
                {
                    var managedChannels = await scenario.Managed.ListChannels(cancellationToken);
                    var recipientChannels = await scenario.Recipient.ListChannels(cancellationToken);
                    var expectedCapacity = LightMoney.Satoshis(ChannelAmountSats);
                    return managedChannels.Count(channel =>
                               channel.IsActive &&
                               channel.RemoteNode == managedRemoteNode &&
                               channel.Capacity == expectedCapacity) == 1 &&
                           recipientChannels.Count(channel =>
                               channel.IsActive &&
                               channel.RemoteNode == recipientRemoteNode &&
                               channel.Capacity == expectedCapacity) == 1;
                }
                catch when (!cancellationToken.IsCancellationRequested)
                {
                    return false;
                }
            },
            $"The {scenario.Name} channel did not become active on both nodes.",
            cancellationToken);
    }

    private static async Task<ILocator> OpenInvoiceScannerAsync(IPage page)
    {
        var modal = page.Locator("#scanInvoiceModal");
        await modal.EvaluateAsync("""
            element => {
                element.dataset.shown = 'false';
                element.addEventListener('shown.bs.modal', () => element.dataset.shown = 'true', { once: true });
            }
            """);
        await page.GetByRole(AriaRole.Button, new() { Name = "Scan QR", Exact = true }).ClickAsync();
        await Expect(modal).ToHaveAttributeAsync("data-shown", "true");
        return modal;
    }

    private static async Task ScanInvoiceAsync(IPage page, string invoice)
    {
        // Decode an actual QR image through the shared scanner's drop zone.
        // This exercises the decoder without requiring a physical camera in CI.
        var qr = new ZXing.QrCode.QRCodeWriter().encode(invoice, BarcodeFormat.QR_CODE, 0, 0);
        var rows = Enumerable.Range(0, qr.Height)
            .Select(y => new string(Enumerable.Range(0, qr.Width)
                .Select(x => qr[x, y] ? '1' : '0').ToArray()))
            .ToArray();

        var modal = await OpenInvoiceScannerAsync(page);
        await modal.Locator(".modal-body .d-flex > div:not(.spinner-border)").EvaluateAsync("""
            async (element, rows) => {
                const canvas = document.createElement('canvas');
                canvas.width = rows[0].length * 6;
                canvas.height = rows.length * 6;
                const context = canvas.getContext('2d');
                context.fillStyle = 'white';
                context.fillRect(0, 0, canvas.width, canvas.height);
                context.fillStyle = 'black';
                rows.forEach((row, y) => Array.from(row).forEach((pixel, x) => {
                    if (pixel === '1') context.fillRect(x * 6, y * 6, 6, 6);
                }));
                const blob = await new Promise(resolve => canvas.toBlob(resolve, 'image/png'));
                const dataTransfer = new DataTransfer();
                dataTransfer.items.add(new File([blob], 'invoice.png', { type: 'image/png' }));
                element.dispatchEvent(new DragEvent('drop', { bubbles: true, dataTransfer }));
            }
            """, rows);
        await Expect(modal).ToBeHiddenAsync();
        await Expect(page.Locator("#bolt11")).ToHaveValueAsync(invoice);
        await Expect(page.Locator("#bolt11")).ToBeFocusedAsync();
    }

    private static async Task WaitForActiveChannelInUiAsync(
        PlaywrightTester tester,
        string storeId,
        PubKey remoteNode,
        string backendName,
        CancellationToken cancellationToken)
    {
        await WaitUntilAsync(
            async () =>
            {
                await tester.GoToUrl(ManagerUrl(storeId, "channels"));
                var card = tester.Page.Locator("div.border.rounded.p-3")
                    .Filter(new() { HasText = remoteNode.ToString() });
                return await card.CountAsync() == 1 &&
                       await card.GetByText("Active", new() { Exact = true }).CountAsync() == 1;
            },
            $"The active {backendName} channel did not appear in Lightning Manager.",
            cancellationToken);
    }

    private static async Task WaitUntilAsync(
        Func<Task<bool>> condition,
        string failureMessage,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 60; attempt++)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
        }

        Assert.Fail(failureMessage);
    }

    private static async Task<string> VisibleTextAsync(ILocator locator)
    {
        await locator.WaitForAsync(new() { State = WaitForSelectorState.Visible });
        return (await locator.InnerTextAsync()).Trim();
    }

    private static decimal ParseSats(string display)
    {
        const string suffix = " sats";
        Assert.EndsWith(suffix, display, StringComparison.Ordinal);
        return decimal.Parse(display[..^suffix.Length], NumberStyles.Number, CultureInfo.InvariantCulture);
    }

    private static NodeInfo RequiredNodeInfo(LightningNodeInformation info)
    {
        return info.NodeInfoList.FirstOrDefault() ??
               throw new InvalidOperationException("The Lightning node did not advertise a peer URI.");
    }

    private static string ManagerUrl(string storeId, string page)
    {
        return $"/stores/{storeId}/lightning/BTC/manager/{page}";
    }

    private static string GetPluginAssemblyPath()
    {
        var path = Path.GetFullPath(
            Path.Combine(
                AppContext.BaseDirectory,
                "../../../../BTCPayServer.Plugins.LightningManager/bin/Debug/net10.0/BTCPayServer.Plugins.LightningManager.dll"));
        return File.Exists(path)
            ? path
            : throw new FileNotFoundException("Build the E2E project in Debug so the plugin can be loaded.", path);
    }

    public enum ManagedBackend
    {
        Cln,
        Lnd,
        Eclair,
        InternalCln,
        InternalLnd
    }

    private sealed class QrPixels
    {
        public int Width { get; set; }
        public int Height { get; set; }
        public string Data { get; set; } = string.Empty;
    }

    private sealed record BackendScenario(
        string Name,
        ILightningClient Managed,
        ILightningClient Recipient,
        LightningTestImplementation? ConnectionType,
        string? ExpectedVersionPrefix,
        bool IsInternalNode = false);
}
