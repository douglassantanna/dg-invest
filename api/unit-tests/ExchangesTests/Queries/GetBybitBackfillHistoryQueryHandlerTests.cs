using api.Cryptos.Models;
using api.Data;
using api.Exchanges.Models;
using api.Exchanges.Queries;
using Microsoft.EntityFrameworkCore;

namespace unit_tests.ExchangesTests.Queries;

public class GetBybitBackfillHistoryQueryHandlerTests
{
    [Fact]
    public async Task Handle_ReturnsActiveJobAndOrderedHistoryScopedToUserAndOptionalAccount()
    {
        await using var context = new DataContext(new DbContextOptionsBuilder<DataContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

        var accountA = new Account("Main Bybit", 1, EAccountType.Exchange, "Bybit", "UID-A");
        var accountB = new Account("Sub Bybit", 1, EAccountType.Exchange, "Bybit", "UID-B");
        var otherUserAccount = new Account("Other User", 2, EAccountType.Exchange, "Bybit", "UID-C");
        context.Accounts.AddRange(accountA, accountB, otherUserAccount);
        await context.SaveChangesAsync();

        var olderCompleted = new ExchangeBackfillJob(
            1, accountA.Id, "Bybit",
            new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 6, 1, 10, 0, 0, DateTimeKind.Utc));
        olderCompleted.MarkCompleted(new DateTime(2026, 6, 1, 10, 5, 0, DateTimeKind.Utc));

        var activeOnA = new ExchangeBackfillJob(
            1, accountA.Id, "Bybit",
            new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc));
        activeOnA.MarkRunning(new DateTime(2026, 12, 1, 10, 1, 0, DateTimeKind.Utc));

        var failedOnB = new ExchangeBackfillJob(
            1, accountB.Id, "Bybit",
            new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 10, 1, 10, 0, 0, DateTimeKind.Utc));
        failedOnB.MarkFailed("Invalid API key", new DateTime(2026, 10, 1, 10, 2, 0, DateTimeKind.Utc));

        var otherUserJob = new ExchangeBackfillJob(
            2, otherUserAccount.Id, "Bybit",
            new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc));

        context.ExchangeBackfillJobs.AddRange(olderCompleted, activeOnA, failedOnB, otherUserJob);
        await context.SaveChangesAsync();

        var handler = new GetBybitBackfillHistoryQueryHandler(context);

        var allResult = await handler.Handle(new GetBybitBackfillHistoryQuery(1), CancellationToken.None);
        allResult.IsSuccess.Should().BeTrue();
        var allData = allResult.Data.Should().BeOfType<BybitBackfillHistoryResponse>().Subject;
        allData.ActiveJob!.Id.Should().Be(activeOnA.Id);
        allData.ActiveJobs.Select(j => j.Id).Should().Equal(activeOnA.Id);
        allData.History.Select(j => j.Id).Should().Equal(activeOnA.Id, failedOnB.Id, olderCompleted.Id);
        allData.History.Select(j => j.AccountName).Should().Equal("Main Bybit", "Sub Bybit", "Main Bybit");

        var filteredResult = await handler.Handle(new GetBybitBackfillHistoryQuery(1, accountB.Id), CancellationToken.None);
        var filteredData = filteredResult.Data.Should().BeOfType<BybitBackfillHistoryResponse>().Subject;
        filteredData.ActiveJob.Should().BeNull();
        filteredData.ActiveJobs.Should().BeEmpty();
        filteredData.History.Select(j => j.Id).Should().Equal(failedOnB.Id);
        filteredData.History.Single().ErrorMessage.Should().Be("Invalid API key");
    }
}
