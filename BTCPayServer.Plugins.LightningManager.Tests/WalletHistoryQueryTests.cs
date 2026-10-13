using BTCPayServer.Plugins.LightningManager.Wallet;
using Xunit;

namespace BTCPayServer.Plugins.LightningManager.Tests;

public class WalletHistoryQueryTests
{
    [Fact]
    public void CursorPreservesTimestampAndIdAcrossTimeZones()
    {
        var cursor = new WalletHistoryCursor(new DateTimeOffset(2026, 10, 13, 12, 34, 56, TimeSpan.FromHours(-3)).AddTicks(1230), Guid.NewGuid());
        Assert.Equal(cursor, WalletHistoryCursor.Parse(cursor.ToString()));
        Assert.Equal(new WalletHistoryQuery(), WalletHistoryQuery.Parse("", "", "", ""));
    }

    [Theory]
    [InlineData("not-a-page")]
    [InlineData("-1_00000000000000000000000000000000")]
    [InlineData("3155378976000000000_00000000000000000000000000000000")]
    [InlineData("1_invalid")]
    [InlineData("1_00000000000000000000000000000000_extra")]
    public void MalformedCursorIsRejected(string value) => Assert.Throws<WalletException>(() => WalletHistoryCursor.Parse(value));

    [Theory]
    [InlineData("Other", "Settled")]
    [InlineData("Incoming", "Other")]
    public void InvalidFiltersAreRejected(string direction, string state) =>
        Assert.Throws<WalletException>(() => WalletHistoryQuery.Parse(direction, state, null, null));

    [Fact]
    public void CannotRequestOlderAndNewerAtOnce()
    {
        var cursor = new WalletHistoryCursor(DateTimeOffset.UtcNow, Guid.NewGuid()).ToString();
        Assert.Throws<WalletException>(() => WalletHistoryQuery.Parse(null, null, cursor, cursor));
    }
}
