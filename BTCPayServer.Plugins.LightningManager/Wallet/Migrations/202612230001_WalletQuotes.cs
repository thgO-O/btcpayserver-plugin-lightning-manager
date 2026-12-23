using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace BTCPayServer.Plugins.LightningManager.Wallet.Migrations;

[DbContext(typeof(WalletDbContext))]
[Migration("20261223000100_WalletQuotes")]
public sealed class WalletQuotes : Migration
{
    private const string Table = "LightningManagerWalletOperations";

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<decimal>("MaxFeePercent", Table, nullable: true);
        migrationBuilder.AddColumn<string>("FiatQuote_Currency", Table, nullable: true);
        migrationBuilder.AddColumn<int>("FiatQuote_Divisibility", Table, nullable: true);
        migrationBuilder.AddColumn<decimal>("FiatQuote_Rate", Table, nullable: true);
        migrationBuilder.AddColumn<DateTimeOffset>("FiatQuote_QuotedAt", Table, nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn("MaxFeePercent", Table);
        migrationBuilder.DropColumn("FiatQuote_Currency", Table);
        migrationBuilder.DropColumn("FiatQuote_Divisibility", Table);
        migrationBuilder.DropColumn("FiatQuote_Rate", Table);
        migrationBuilder.DropColumn("FiatQuote_QuotedAt", Table);
    }
}
