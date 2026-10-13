using System.Globalization;

namespace BTCPayServer.Plugins.LightningManager.Wallet;

public sealed record WalletHistoryCursor(DateTimeOffset CreatedAt, Guid Id)
{
    public override string ToString() => CreatedAt.UtcTicks.ToString(CultureInfo.InvariantCulture) + "_" + Id.ToString("N");

    public static WalletHistoryCursor? Parse(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        if (value.Length > 64) throw new WalletException("Invalid history page. Open History to start again.");
        var parts = value.Split('_');
        if (parts.Length != 2 ||
            !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) ||
            ticks < DateTimeOffset.MinValue.Ticks || ticks > DateTimeOffset.MaxValue.Ticks ||
            !Guid.TryParseExact(parts[1], "N", out var id))
            throw new WalletException("Invalid history page. Open History to start again.");
        return new WalletHistoryCursor(new DateTimeOffset(ticks, TimeSpan.Zero), id);
    }
}

public sealed record WalletHistoryQuery(string? Direction = null, string? State = null,
    WalletHistoryCursor? Before = null, WalletHistoryCursor? After = null)
{
    public const int PageSize = 50;

    public static WalletHistoryQuery Parse(string? direction, string? state, string? before, string? after)
    {
        if (direction is not (null or "" or "Incoming" or "Outgoing") ||
            state is not (null or "" or "Submitting" or "Pending" or "Unknown" or "Settled" or "Failed" or "Expired"))
            throw new WalletException("Invalid history filter.");
        var query = new WalletHistoryQuery(string.IsNullOrEmpty(direction) ? null : direction,
            string.IsNullOrEmpty(state) ? null : state, WalletHistoryCursor.Parse(before), WalletHistoryCursor.Parse(after));
        if (query.Before is not null && query.After is not null)
            throw new WalletException("Choose one history page direction.");
        return query;
    }
}

public sealed record WalletHistoryPage(List<WalletOperation> Operations, string? OlderCursor, string? NewerCursor)
{
    public string Snapshot => string.Join(";", Operations.Select(x => $"{x.Id}:{x.State}:{x.SettledAmountMsat}")) +
        "|" + OlderCursor + "|" + NewerCursor;
}
