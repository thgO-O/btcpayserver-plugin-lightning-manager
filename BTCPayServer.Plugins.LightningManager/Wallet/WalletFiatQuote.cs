using System.Globalization;

namespace BTCPayServer.Plugins.LightningManager.Wallet;

// Captured once when creating the operation. Never substitute a later market price.
public sealed record WalletFiatQuote
{
    public required string Currency { get; init; }
    public required int Divisibility { get; init; }
    public required decimal Rate { get; init; }
    public required DateTimeOffset QuotedAt { get; init; }

    public string? Format(long? msat, CultureInfo culture)
    {
        if (msat is null or < 0) return null;
        var value = msat.Value / 100_000_000_000m * Rate;
        var unit = 1m;
        for (var i = 0; i < Divisibility; i++) unit /= 10;
        var tiny = value > 0 && value < unit;
        var amount = (tiny ? unit : value).ToString($"N{Divisibility}", culture);
        return (tiny ? "≈ < " : "≈ ") + Currency + " " + amount;
    }
}
