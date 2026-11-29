using System.Globalization;
using System.Net.Http.Headers;
using System.Reflection;
using BTCPayServer.Lightning.LND;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.LightningManager.Services;

internal static class LndPendingChannels
{
    private static readonly FieldInfo? HttpClientField = typeof(LndSwaggerClient)
        .GetField("_httpClient", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? AuthenticationField = typeof(LndSwaggerClient)
        .GetField("_Authentication", BindingFlags.Instance | BindingFlags.NonPublic);

    internal static async Task<(PendingChannelsResponsePendingOpenChannel Entry, long? Remaining)[]> ReadAsync(
        LndSwaggerClient client, CancellationToken cancellationToken)
    {
        // The bundled adapter drops confirmations_until_active. Reuse its transport and
        // macaroon provider so this read has the same TLS and authentication as the other RPCs.
        if (HttpClientField?.GetValue(client) is not HttpClient http ||
            AuthenticationField?.GetValue(client) is not LndAuthentication authentication)
        {
            var pending = await client.PendingChannelsAsync(cancellationToken);
            return pending?.Pending_open_channels?.Select(entry => (entry, (long?)null)).ToArray() ?? [];
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, $"{client.BaseUrl}/v1/channels/pending");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        authentication.AddAuthentication(request);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        var channels = JsonConvert.DeserializeObject<PendingResponse>(body)?.Channels;
        return channels?.Select(entry => ((PendingChannelsResponsePendingOpenChannel)entry, entry.Remaining)).ToArray() ?? [];
    }

    private sealed class PendingResponse
    {
        [JsonProperty("pending_open_channels")]
        public PendingOpenChannel[]? Channels { get; init; }
    }

    private sealed class PendingOpenChannel : PendingChannelsResponsePendingOpenChannel
    {
        [JsonProperty("confirmations_until_active")]
        private JToken? ReportedRemaining { get; init; }

        public long? Remaining => ReportedRemaining is { Type: JTokenType.Integer } count &&
                                  uint.TryParse(count.ToString(Formatting.None), NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }
}
