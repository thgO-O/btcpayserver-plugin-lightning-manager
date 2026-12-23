using System.Globalization;
using BTCPayServer.Lightning;
using BTCPayServer.Plugins.LightningManager.Services;

namespace BTCPayServer.Plugins.LightningManager.ViewModels;

public static class LightningManagerNavPages
{
    public const string Overview = "LightningManagerOverview";
    public const string Send = "LightningManagerSend";
    public const string Channels = "LightningManagerChannels";
}

public class ActionResultViewModel
{
    public bool IsSuccess { get; init; }
    public bool InsufficientOnchainBalance { get; init; }
    public string Message { get; init; } = string.Empty;
}

public class ValueRowViewModel
{
    public string Label { get; init; } = string.Empty;
    public string Value { get; init; } = string.Empty;
}

public abstract class LightningManagerPageViewModel
{
    public string StoreId { get; init; } = string.Empty;
    public string CryptoCode { get; init; } = string.Empty;
    public string? BackendDisplayName { get; init; }
    public LightningCapabilities Capabilities { get; init; } = LightningCapabilities.None;
    public bool IsInternalNode { get; init; }
    public bool SupportsFeePercent { get; init; }
    public bool IsConfigured { get; init; }
    public string? ConfigurationMessage { get; init; }
}

public class OverviewViewModel : LightningManagerPageViewModel
{
    public List<string> NodeUris { get; } = [];
    public List<ValueRowViewModel> SummaryRows { get; } = [];
    public List<ValueRowViewModel> OnchainBalanceRows { get; } = [];
    public List<ValueRowViewModel> OffchainBalanceRows { get; } = [];
    public List<string> Notices { get; } = [];
    public List<string> Warnings { get; } = [];
}

public class SendPreviewViewModel
{
    public string Bolt11 { get; init; } = string.Empty;
    public LightMoney PaymentAmount { get; init; } = LightMoney.Zero;
    public long? UserAmountSats { get; init; }
    public bool IsAmountless => UserAmountSats is not null;
    public string AmountDisplay { get; init; } = string.Empty;
    public string AmountBtcDisplay =>
        $"{PaymentAmount.ToUnit(LightMoneyUnit.BTC).ToString("0.00000000###", CultureInfo.InvariantCulture)} BTC";
    public long? MaxFeeSats { get; init; }
    public string? MaxFeeDisplay => MaxFeePercent is null ? FixedFeeDisplay
        : FormattableString.Invariant($"{FeeInput}% ({FeeLimitSats:0.###} sats)");
    public string? FixedFeeDisplay { get; init; }
    public decimal? MaxFeePercent { get; init; }
    public string? FeeUnit => MaxFeePercent is null ? null : "percent";
    public string? FeeInput => MaxFeePercent?.ToString("0.####", CultureInfo.InvariantCulture)
        ?? MaxFeeSats?.ToString(CultureInfo.InvariantCulture);
    public decimal? FeeLimitSats => MaxFeePercent is decimal percent
        ? decimal.Truncate(PaymentAmount.MilliSatoshi * percent / 100m) / 1000m
        : MaxFeeSats;
    public bool UsesBackendFeePolicy => MaxFeeSats is null && MaxFeePercent is null;
    public string Description { get; init; } = string.Empty;
    public string PaymentHash { get; init; } = string.Empty;
    public string Payee { get; init; } = string.Empty;
    public DateTimeOffset ExpiresAt { get; init; }
}

public class SendResultDetailsViewModel
{
    public LightningPaymentStatus Status { get; init; }
    public string? PaymentAmountDisplay { get; init; }
    public string? TotalAmountDisplay { get; init; }
    public string? FeeAmountDisplay { get; init; }
    public string? PrimaryAmountDisplay => TotalAmountDisplay ?? PaymentAmountDisplay;
    public string? Payee { get; init; }
    public string? PaymentHash { get; init; }
    public string? Preimage { get; init; }
}

public class SendViewModel : LightningManagerPageViewModel
{
    public string? Bolt11 { get; set; }
    public string? AmountSats { get; set; }
    public string? MaxFeeSats { get; set; }
    public string? FeeUnit { get; set; }
    public SendPreviewViewModel? Preview { get; set; }
    public string? PaymentConfirmationToken { get; set; }
    public SendResultDetailsViewModel? Payment { get; set; }
    public ActionResultViewModel? Result { get; set; }
    public bool HasPaymentResult { get; set; }
}

public class PeersViewModel : LightningManagerPageViewModel;

public class OpenChannelPreviewViewModel
{
    public string NodeUri { get; init; } = string.Empty;
    public string ChannelAmountDisplay { get; init; } = string.Empty;
    public string FeeRateDisplay { get; init; } = string.Empty;
}

public class LightningChannelItemViewModel
{
    public string RemoteNode { get; init; } = string.Empty;
    public string? ChannelPoint { get; init; }
    public decimal CapacitySats { get; init; }
    public decimal LocalBalanceSats { get; init; }
    public string CapacityDisplay { get; init; } = string.Empty;
    public string LocalBalanceDisplay { get; init; } = string.Empty;
    public string RemoteBalanceDisplay { get; init; } = string.Empty;
    public bool TracksFundingConfirmations { get; init; }
    public long? FundingConfirmationHeight { get; init; }
    public long? FundingConfirmations { get; init; }
    public long? FundingConfirmationsRemaining { get; init; }
    public bool? IsPending { get; init; }
    public bool IsActive { get; init; }
    public bool? IsPublic { get; init; }
    public string Status => IsPending is true
        ? "Pending"
        : IsActive
            ? "Active"
            : IsPending is false
                ? "Inactive"
                : "Unknown";
}

public class ChannelsViewModel : LightningManagerPageViewModel
{
    public string? NodeUri { get; set; }
    public string? ChannelAmountSats { get; set; }
    public string? FeeRateSatsPerByte { get; set; }
    public string? OpenChannelConfirmationToken { get; set; }
    public OpenChannelPreviewViewModel? Preview { get; set; }
    public List<LightningChannelItemViewModel> Channels { get; } = [];
    public string? ChannelListMessage { get; set; }
    public string? PendingChannelListMessage { get; set; }
    public ActionResultViewModel? Result { get; set; }
}

public class FundViewModel : LightningManagerPageViewModel
{
    public string? NetworkName { get; set; }
    public string? Address { get; set; }
    public string? Error { get; set; }
    public string? BitcoinUri => Address is null ? null : $"bitcoin:{Address}";
}
