using System.Net;
using System.Net.Sockets;
using System.Text;
using BTCPayServer.Data;
using BTCPayServer.Lightning;
using BTCPayServer.Lightning.CLightning;
using BTCPayServer.Lightning.LND;
using BTCPayServer.Plugins.LightningManager.Services;
using BTCPayServer.Plugins.LightningManager.Wallet;
using Microsoft.Extensions.Logging.Abstractions;
using NBitcoin;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace BTCPayServer.Plugins.LightningManager.Tests;

public class WalletNodeIdentityTests
{
    private const string PublicKey = "0279be667ef9dcbbac55a06295ce870b07029bfcdb2dce28d959f2815b16f81798";
    private const string LndUrl = "https://lnd.example.test/";
    private const string LndConnection = "type=lnd-rest;server=" + LndUrl;
    private static readonly string IdentityJson = JsonConvert.SerializeObject(new { identity_pubkey = PublicKey });

    [Theory]
    [InlineData("lnd-rest", false)]
    [InlineData("lnd-rest", true)]
    [InlineData("lnd-grpc", false)]
    [InlineData("lnd-grpc", true)]
    public async Task LndIdentityDoesNotDependOnAdvertisedUris(string backend, bool advertised)
    {
        using var http = new HttpClient(new InfoHandler(JsonConvert.SerializeObject(new
        {
            identity_pubkey = PublicKey.ToUpperInvariant(),
            uris = advertised ? new[] { PublicKey + "@127.0.0.1:9735" } : []
        })));
        var client = new LndClient(new LndSwaggerClient(new LndRestSettings(new Uri("https://lnd.example.test/")), http), Network.RegTest);
        var node = await GetNodeAsync(client, $"type={backend};server=https://lnd.example.test/", CancellationToken.None);
        Assert.Equal("RegTest:" + PublicKey, node.Identity);
    }

    [Fact]
    public async Task LndIdentityAcceptsAResponseAfterSixPointThreeSeconds()
    {
        using var caller = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var handler = new InfoHandler(async (_, token) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(6.3), token);
            return JsonContent(IdentityJson);
        });
        using var http = new HttpClient(handler);

        var node = await GetNodeAsync(CreateLndClient(http), LndConnection, caller.Token);

        Assert.Equal("RegTest:" + PublicKey, node.Identity);
        Assert.Equal(1, handler.Calls);
        Assert.False(caller.IsCancellationRequested);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LndIdentityCancelsStalledLookupsAndRetriesOnce(bool stallBothLookups)
    {
        using var caller = new CancellationTokenSource(TimeSpan.FromSeconds(13));
        var firstCancelled = NewSignal();
        var secondCancelled = NewSignal();
        var handler = new InfoHandler(async (call, token) =>
        {
            if (call == 1)
                await StallAsync(firstCancelled, token);
            else if (stallBothLookups)
                await StallAsync(secondCancelled, token);
            return JsonContent(IdentityJson);
        });
        using var http = new HttpClient(handler);

        var lookup = GetNodeAsync(CreateLndClient(http), LndConnection, caller.Token);
        if (stallBothLookups)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => lookup);
            Assert.True(secondCancelled.Task.IsCompletedSuccessfully);
        }
        else
        {
            Assert.Equal("RegTest:" + PublicKey, (await lookup).Identity);
        }

        Assert.Equal(2, handler.Calls);
        Assert.True(firstCancelled.Task.IsCompletedSuccessfully);
        Assert.False(caller.IsCancellationRequested);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LndIdentityCancelsAndDisposesStalledResponseBodies(bool stallBothBodies)
    {
        using var caller = new CancellationTokenSource(TimeSpan.FromSeconds(13));
        using var firstBody = new StalledContent();
        using var secondBody = stallBothBodies ? new StalledContent() : null;
        var handler = new InfoHandler((call, _) =>
        {
            if (call == 1)
                return Task.FromResult<HttpContent>(firstBody);

            Assert.True(firstBody.Cancelled.Task.IsCompletedSuccessfully);
            Assert.True(firstBody.Disposed);
            return Task.FromResult<HttpContent>(secondBody is null ? JsonContent(IdentityJson) : secondBody);
        })
        {
            CheckRequest = request =>
            {
                Assert.True(request.Headers.TryGetValues("Grpc-Metadata-macaroon", out var authorization));
                Assert.Equal("deadbeef", Assert.Single(authorization!));
            }
        };
        using var http = new HttpClient(handler);

        var lookup = GetNodeAsync(CreateLndClient(http, [0xde, 0xad, 0xbe, 0xef]), LndConnection, caller.Token)
            .WaitAsync(caller.Token);
        if (secondBody is null)
        {
            Assert.Equal("RegTest:" + PublicKey, (await lookup).Identity);
        }
        else
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => lookup);
            Assert.True(secondBody.Cancelled.Task.IsCompletedSuccessfully);
            Assert.True(secondBody.Disposed);
        }

        Assert.Equal(2, handler.Calls);
        Assert.False(caller.IsCancellationRequested);
    }

    [Fact]
    public async Task LndIdentityDoesNotRetryAfterCallerCancellation()
    {
        using var caller = new CancellationTokenSource();
        var started = NewSignal();
        var cancelled = NewSignal();
        var handler = new InfoHandler(async (_, token) =>
        {
            started.TrySetResult();
            await StallAsync(cancelled, token);
            return JsonContent(IdentityJson);
        });
        using var http = new HttpClient(handler);

        var lookup = GetNodeAsync(CreateLndClient(http), LndConnection, caller.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        caller.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => lookup);
        Assert.Equal(1, handler.Calls);
        Assert.True(cancelled.Task.IsCompletedSuccessfully);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClnIdentityDoesNotDependOnAdvertisedAddresses(bool advertised)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var endpoint = (IPEndPoint)listener.LocalEndpoint;
            var server = RespondAsync();
            var connection = $"type=clightning;server=tcp://127.0.0.1:{endpoint.Port}/";
            var client = new CLightningClient(new Uri($"tcp://127.0.0.1:{endpoint.Port}/"), Network.RegTest);
            var node = await GetNodeAsync(client, connection, timeout.Token);
            Assert.Equal("RegTest:" + PublicKey, node.Identity);
            await server;

            async Task RespondAsync()
            {
                using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
                await using var stream = peer.GetStream();
                using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
                using var jsonReader = new JsonTextReader(reader);
                var request = await JObject.LoadAsync(jsonReader, timeout.Token);
                Assert.Equal("getinfo", request["method"]!.Value<string>());
                var response = JsonConvert.SerializeObject(new
                {
                    jsonrpc = "2.0", id = 0,
                    result = new { id = PublicKey.ToUpperInvariant(), address = advertised
                        ? new[] { new { type = "ipv4", address = "127.0.0.1", port = 9735 } } : [] }
                });
                await stream.WriteAsync(Encoding.UTF8.GetBytes(response + "\n"), timeout.Token);
            }
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public async Task MissingNativeIdentityDoesNotFallBackToAnAdvertisedAddress()
    {
        using var http = new HttpClient(new InfoHandler(JsonConvert.SerializeObject(new
        {
            uris = new[] { PublicKey + "@127.0.0.1:9735" }
        })));
        var client = new LndClient(new LndSwaggerClient(new LndRestSettings(new Uri("https://lnd.example.test/")), http), Network.RegTest);
        await Assert.ThrowsAsync<WalletException>(() => GetNodeAsync(client, "type=lnd-rest;server=https://lnd.example.test/", CancellationToken.None));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NodeCarriesTheStoresPrivateRouteHintSetting(bool enabled)
    {
        using var http = new HttpClient(new InfoHandler(JsonConvert.SerializeObject(new { identity_pubkey = PublicKey })));
        var client = new LndClient(new LndSwaggerClient(new LndRestSettings(new Uri("https://lnd.example.test/")), http), Network.RegTest);
        var context = TestContextFactory.CreateConfigured(LightningCapabilities.Full, client, "type=lnd-rest;server=https://lnd.example.test/");
        var service = new WalletService(new FakeStoreLightningManagerContextFactory { Context = context },
            TestLightningManagerServiceFactory.Create(), null!, null!, NullLogger<WalletService>.Instance, null!);
        var store = new StoreData { Id = context.StoreId };
        store.SetStoreBlob(new StoreBlob { LightningPrivateRouteHints = enabled });
        Assert.Equal(enabled, (await service.GetNodeAsync(store, CancellationToken.None)).PrivateRouteHints);
    }

    private static Task<WalletNode> GetNodeAsync(ILightningClient client, string connection, CancellationToken token)
    {
        var context = TestContextFactory.CreateConfigured(LightningCapabilities.Full, client, connection);
        var service = new WalletService(new FakeStoreLightningManagerContextFactory { Context = context },
            TestLightningManagerServiceFactory.Create(), null!, null!, NullLogger<WalletService>.Instance, null!);
        return service.GetNodeAsync(new StoreData { Id = context.StoreId }, token);
    }

    private static LndClient CreateLndClient(HttpClient http, byte[]? macaroon = null)
    {
        var settings = new LndRestSettings(new Uri(LndUrl)) { Macaroon = macaroon };
        return new LndClient(new LndSwaggerClient(settings, http), Network.RegTest);
    }

    private static StringContent JsonContent(string json) => new(json, Encoding.UTF8, "application/json");

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task StallAsync(TaskCompletionSource cancelled, CancellationToken token)
    {
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            cancelled.TrySetResult();
            throw;
        }
    }

    private sealed class InfoHandler(Func<int, CancellationToken, Task<HttpContent>> getContent) : HttpMessageHandler
    {
        public InfoHandler(string json) : this((_, _) => Task.FromResult<HttpContent>(JsonContent(json))) { }

        public int Calls { get; private set; }
        public Action<HttpRequestMessage>? CheckRequest { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(LndUrl + "v1/getinfo", request.RequestUri!.AbsoluteUri);
            CheckRequest?.Invoke(request);
            var content = await getContent(++Calls, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }
    }

    private sealed class StalledContent : HttpContent
    {
        public TaskCompletionSource Cancelled { get; } = NewSignal();
        public bool Disposed { get; private set; }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new NotSupportedException("The response body must be read with a cancellation token.");

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken) =>
            StallAsync(Cancelled, cancellationToken);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                Disposed = true;
            base.Dispose(disposing);
        }
    }
}
