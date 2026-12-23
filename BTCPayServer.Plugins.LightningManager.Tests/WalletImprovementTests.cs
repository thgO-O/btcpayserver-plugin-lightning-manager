using System.Globalization;
using System.Net;
using System.Text;
using BTCPayServer.Lightning;
using BTCPayServer.Lightning.CLightning;
using BTCPayServer.Plugins.LightningManager.Services;
using BTCPayServer.Plugins.LightningManager.Wallet;
using Microsoft.Extensions.Caching.Memory;
using NBitcoin;
using Newtonsoft.Json.Linq;
using Xunit;

namespace BTCPayServer.Plugins.LightningManager.Tests;

public class WalletImprovementTests
{
    [Theory]
    [InlineData("200", "1", "1% (2 sats)", 2000)]
    [InlineData("201", "0.1234", "0.1234% (0.248 sats)", 248)]
    [InlineData("1", "0.0001", "0.0001% (0 sats)", 0)]
    [InlineData(null, "1", "1% (0.02 sats)", 20)]
    public async Task ClnReviewMatchesXpayWireLimit(string? amount, string percent, string display, long msat)
    {
        using var handler = new ClnTransport();
        using var http = new HttpClient(handler);
        var client = new CLightningClient(new CLightningRestSettings(new Uri("https://cln.example.test/"))
            { Rune = Convert.ToBase64String(new byte[32]) }, Network.RegTest, http);
        var context = TestContextFactory.CreateConfigured(LightningCapabilities.Full, client);
        var manager = TestLightningManagerServiceFactory.Create();
        var invoice = amount is null ? TestInvoiceData.FixedAmountBolt11 : TestInvoiceData.AmountlessBolt11;
        Assert.True(manager.TryCreateSendPreview(context, invoice, amount, percent, out var review, out _, "percent"));
        Assert.Equal(display, review!.MaxFeeDisplay);
        Assert.False(review.UsesBackendFeePolicy);
        Assert.Null(review.MaxFeeSats);
        var result = await manager.SendAsync(context, invoice, amount, review.FeeInput, feeUnit: review.FeeUnit);
        var request = Assert.Single(handler.Calls);
        Assert.Equal("/v1/xpay", request.Path);
        Assert.Equal(msat, request.Body.Value<long?>("maxfee"));
        Assert.Equal(amount is null ? null : long.Parse(amount, CultureInfo.InvariantCulture) * 1000, request.Body.Value<long?>("amount_msat"));
        Assert.True(result.Result.IsSuccess);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("100.0001")]
    [InlineData("1e2")]
    [InlineData("1,20")]
    [InlineData("0.00001")]
    [InlineData(null)]
    public void InvalidPercentageNeverFallsBackToDefaultSats(string? fee)
    {
        var context = TestContextFactory.CreateConfigured(LightningCapabilities.Full);
        Assert.False(TestLightningManagerServiceFactory.Create().TryCreateSendPreview(
            context, TestInvoiceData.FixedAmountBolt11, null, fee, out _, out _, "percent"));
    }

    [Fact]
    public void FeeUnitCannotBeSubstitutedOrUsedOnOtherNodes()
    {
        var manager = TestLightningManagerServiceFactory.Create();
        var context = TestContextFactory.CreateConfigured(LightningCapabilities.Full, connectionString: "type=lnd-rest;server=https://lnd.example.test/");
        Assert.False(manager.TryCreateSendPreview(context, TestInvoiceData.FixedAmountBolt11, null, "1", out _, out _, "percent"));
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var store = new LightningManagerPaymentConfirmationStore(cache);
        var token = store.Create("user", "store", "BTC", "backend", "invoice", 200, null, 1m);
        bool Consume(string? unit, string value) => store.TryConsume(token, "user", "store", "BTC", "backend", "invoice", "200", value, unit);
        Assert.False(Consume(null, "1"));
        Assert.False(Consume("sats", "1"));
        Assert.False(Consume("percent", "2"));
        Assert.True(Consume("percent", "1"));
        Assert.False(Consume("percent", "1"));
        token = store.Create("user", "store", "BTC", "backend", "invoice", 200, 1);
        Assert.False(Consume("percent", "1"));
        Assert.True(Consume(null, "1"));
    }

    [Fact]
    public void RecordedQuoteUsesActualMsatAndPreservesSmallPositiveAmounts()
    {
        var quote = new WalletFiatQuote { Currency = "BRL", Divisibility = 2, Rate = 500000, QuotedAt = DateTimeOffset.UnixEpoch };
        var culture = CultureInfo.GetCultureInfo("pt-BR");
        Assert.Null(quote.Format(null, culture));
        Assert.Equal("≈ < BRL 0,01", quote.Format(1, culture));
        Assert.Equal("≈ BRL 0,00", quote.Format(0, culture));
        Assert.Equal("≈ BRL 2,50", quote.Format(500000, culture));
    }

    private sealed class ClnTransport : HttpMessageHandler
    {
        public List<(string Path, JObject Body)> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var body = JObject.Parse(await request.Content!.ReadAsStringAsync(token));
            Calls.Add((request.RequestUri!.AbsolutePath, body));
            var amount = body.Value<long?>("amount_msat") ?? 2000;
            var response = new JObject
            {
                ["amount_msat"] = amount,
                ["amount_sent_msat"] = amount,
                ["payment_preimage"] = new string('0', 64)
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response.ToString(), Encoding.UTF8, "application/json") };
        }
    }
}
