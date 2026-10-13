using BTCPayServer.Abstractions.Models;
using BTCPayServer.Plugins.LightningManager.Wallet;
using BTCPayServer.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace BTCPayServer.Plugins.LightningManager.E2ETests;

[Collection("Lightning Manager E2E")]
public class WalletHistoryTests(ITestOutputHelper output) : UnitTestBase(output)
{
    [Fact(Timeout = 120_000)]
    public async Task HistoryPagesPreserveOrderingFiltersAndStoreNodeIsolation()
    {
        var token = TestContext.Current.CancellationToken;
        var database = new DatabaseTester(TestLogs, NullLoggerFactory.Instance);
        await database.MigrateAsync();
        var factory = new WalletDbContextFactory(Options.Create(new DatabaseOptions { ConnectionString = database.ConnectionString }));
        try
        {
            var repository = new WalletRepository(factory);
            await repository.InitializeAsync(token);
            var created = new DateTimeOffset(2026, 10, 13, 12, 0, 0, TimeSpan.Zero);
            // Most rows share a timestamp, including page boundaries. IDs must break ties in PostgreSQL.
            var rows = Enumerable.Range(0, 225).Select(i => new WalletOperation
            {
                Id = Guid.Parse($"00000000-0000-0000-0000-{i:x12}"), StoreId = "history", NodeIdentity = "node",
                PaymentHash = i.ToString("x64"), Direction = i % 2 == 0 ? "Incoming" : "Outgoing",
                State = new[] { "Settled", "Failed", "Pending" }[i % 3], CreatedAt = i < 200 ? created : created.AddDays(1)
            }).ToArray();
            await using (var db = factory.CreateContext())
            {
                db.Operations.AddRange(rows);
                db.Operations.Add(new WalletOperation { StoreId = "other", NodeIdentity = "node", PaymentHash = "other-store", CreatedAt = created.AddDays(2) });
                db.Operations.Add(new WalletOperation { StoreId = "history", NodeIdentity = "other", PaymentHash = "other-node", CreatedAt = created.AddDays(2) });
                await db.SaveChangesAsync(token);
            }
            foreach (var filter in new[] { new WalletHistoryQuery(), new("Incoming"), new("Outgoing"), new(null, "Settled"), new("Incoming", "Failed") })
            {
                var expected = rows.Where(x => (filter.Direction is null || x.Direction == filter.Direction) &&
                    (filter.State is null || x.State == filter.State)).OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).Select(x => x.Id).ToArray();
                var ids = new List<Guid>();
                WalletHistoryPage? previous = null;
                var query = filter;
                while (true)
                {
                    var page = await repository.HistoryAsync("history", "node", query, token);
                    Assert.InRange(page.Operations.Count, 1, WalletHistoryQuery.PageSize);
                    ids.AddRange(page.Operations.Select(x => x.Id));
                    if (previous is not null)
                    {
                        var newer = await repository.HistoryAsync("history", "node", filter with { After = WalletHistoryCursor.Parse(page.NewerCursor) }, token);
                        Assert.Equal(previous.Operations.Select(x => x.Id), newer.Operations.Select(x => x.Id));
                    }
                    if (page.OlderCursor is null) break;
                    previous = page;
                    query = filter with { Before = WalletHistoryCursor.Parse(page.OlderCursor) };
                }
                Assert.Equal(expected, ids);
                Assert.Equal(ids.Count, ids.Distinct().Count());
            }
            var first = await repository.HistoryAsync("history", "node", new(), token);
            Assert.Null(first.NewerCursor);
            await repository.InsertAsync(new WalletOperation { StoreId = "history", NodeIdentity = "node", PaymentHash = "new", CreatedAt = created.AddDays(3) }, token);
            var second = await repository.HistoryAsync("history", "node", new(Before: WalletHistoryCursor.Parse(first.OlderCursor)), token);
            Assert.Equal(rows.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).Skip(50).Take(50).Select(x => x.Id), second.Operations.Select(x => x.Id));
            var pending = await repository.HistoryAsync("history", "node", new(State: "Pending"), token);
            var changed = pending.Operations[0];
            changed.State = "Settled";
            changed.SettledAmountMsat = 1000;
            await repository.UpdateAsync(changed, token);
            var refreshed = await repository.HistoryAsync("history", "node", new(State: "Pending"), token);
            Assert.DoesNotContain(refreshed.Operations, x => x.Id == changed.Id);
            Assert.NotEqual(pending.Snapshot, refreshed.Snapshot);
            Assert.Empty((await repository.HistoryAsync("missing", "node", new(), token)).Operations);
            Assert.Empty((await repository.HistoryAsync("history", "missing", new(), token)).Operations);
            Assert.Empty((await repository.HistoryAsync("history", "node", new(State: "Expired"), token)).Operations);
        }
        finally
        {
            await using var db = factory.CreateContext();
            await db.Database.EnsureDeletedAsync(CancellationToken.None);
        }
    }
}
