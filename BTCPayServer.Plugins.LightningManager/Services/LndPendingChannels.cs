using System.Globalization;
using BTCPayServer.Lightning.LND;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.LightningManager.Services;

internal static class LndPendingChannels
{
    internal static async Task<(PendingChannelsResponsePendingOpenChannel Entry, long? Remaining)[]> ReadAsync(
        LndSwaggerClient client, CancellationToken cancellationToken)
    {
        // The bundled adapter drops confirmations_until_active.
        var body = LndRestGet.TryReadAsync(client, "/v1/channels/pending", cancellationToken);
        if (body is null)
        {
            var pending = await client.PendingChannelsAsync(cancellationToken);
            return pending?.Pending_open_channels?.Select(entry => (entry, (long?)null)).ToArray() ?? [];
        }

        var channels = JsonConvert.DeserializeObject<PendingResponse>(await body)?.Channels;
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
