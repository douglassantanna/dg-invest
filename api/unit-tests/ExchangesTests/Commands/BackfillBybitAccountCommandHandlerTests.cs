using api.Cryptos.Models;
using api.Data;
using api.Exchanges.Commands;
using api.Exchanges.Models;
using api.Exchanges.Queries;
using Microsoft.EntityFrameworkCore;

namespace unit_tests.ExchangesTests.Commands;

public class BackfillBybitAccountCommandHandlerTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Handle_WhenValid_QueuesJobAndReturnsJobDto()
    {
        await using var context = CreateContext();
        var account = await SeedBybitAccountAsync(context);
        var handler = new BackfillBybitAccountCommandHandler(context, new FixedClock(FixedNow));

        var result = await handler.Handle(
            new BackfillBybitAccountCommand(account.UserId, account.Id, new DateOnly(2026, 11, 1)),
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue(result.Message);
        var dto = result.Data.Should().BeOfType<ExchangeBackfillJobDto>().Subject;
        dto.AccountId.Should().Be(account.Id);
        dto.AccountName.Should().Be(account.Name);
        dto.Status.Should().Be(ExchangeBackfillJob.QueuedStatus);
        dto.FromDateUtc.Should().Be(new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc));
        dto.ToDateUtc.Should().Be(FixedNow.UtcDateTime);
        dto.CursorUtc.Should().Be(dto.FromDateUtc);
        dto.ProgressPercent.Should().Be(0);

        var persisted = await context.ExchangeBackfillJobs.SingleAsync();
        persisted.Id.Should().Be(dto.Id);
        persisted.Status.Should().Be(ExchangeBackfillJob.QueuedStatus);
    }

    [Fact]
    public async Task Handle_WhenActiveJobAlreadyExistsForAccount_Returns409Conflict()
    {
        await using var context = CreateContext();
        var account = await SeedBybitAccountAsync(context);
        context.ExchangeBackfillJobs.Add(new ExchangeBackfillJob(
            account.UserId,
            account.Id,
            "Bybit",
            new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc),
            FixedNow.UtcDateTime,
            FixedNow.UtcDateTime));
        await context.SaveChangesAsync();

        var handler = new BackfillBybitAccountCommandHandler(context, new FixedClock(FixedNow));

        var result = await handler.Handle(
            new BackfillBybitAccountCommand(account.UserId, account.Id, new DateOnly(2026, 11, 1)),
            CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.Data.Should().Be(409);
        (await context.ExchangeBackfillJobs.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Handle_WhenPreviousJobCompleted_AllowsEnqueuingNewJob()
    {
        await using var context = CreateContext();
        var account = await SeedBybitAccountAsync(context);
        var completed = new ExchangeBackfillJob(
            account.UserId,
            account.Id,
            "Bybit",
            new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc),
            FixedNow.AddDays(-1).UtcDateTime,
            FixedNow.AddDays(-1).UtcDateTime);
        completed.MarkCompleted(FixedNow.AddHours(-12).UtcDateTime);
        context.ExchangeBackfillJobs.Add(completed);
        await context.SaveChangesAsync();

        var handler = new BackfillBybitAccountCommandHandler(context, new FixedClock(FixedNow));

        var result = await handler.Handle(
            new BackfillBybitAccountCommand(account.UserId, account.Id, new DateOnly(2026, 11, 1)),
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        (await context.ExchangeBackfillJobs.CountAsync()).Should().Be(2);
    }

    [Theory]
    [InlineData(2026, 12, 25)]
    [InlineData(2024, 12, 23)]
    public async Task Handle_WhenDateIsFutureOrOlderThanTwoYears_Returns400(int year, int month, int day)
    {
        await using var context = CreateContext();
        var account = await SeedBybitAccountAsync(context);
        var handler = new BackfillBybitAccountCommandHandler(context, new FixedClock(FixedNow));

        var result = await handler.Handle(
            new BackfillBybitAccountCommand(account.UserId, account.Id, new DateOnly(year, month, day)),
            CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.Data.Should().Be(400);
        (await context.ExchangeBackfillJobs.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Handle_WhenSyncDisabledOrNotConfigured_Returns400()
    {
        await using var context = CreateContext();
        var account = new Account("Bybit Spot", 1, EAccountType.Exchange, "Bybit", "UID-1");
        context.Accounts.Add(account);
        await context.SaveChangesAsync();

        var handler = new BackfillBybitAccountCommandHandler(context, new FixedClock(FixedNow));

        var result = await handler.Handle(
            new BackfillBybitAccountCommand(account.UserId, account.Id, new DateOnly(2026, 11, 1)),
            CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.Data.Should().Be(400);
    }

    [Fact]
    public async Task Handle_WhenAccountHasNoExternalId_Returns400()
    {
        await using var context = CreateContext();
        var account = new Account("Bybit Unmapped", 1, EAccountType.Exchange, "Bybit", null);
        context.Accounts.Add(account);
        await context.SaveChangesAsync();
        var syncStatus = new SyncStatus(account.UserId, account.Id, "Bybit");
        syncStatus.EnableForCredentials();
        context.SyncStatuses.Add(syncStatus);
        await context.SaveChangesAsync();

        var handler = new BackfillBybitAccountCommandHandler(context, new FixedClock(FixedNow));

        var result = await handler.Handle(
            new BackfillBybitAccountCommand(account.UserId, account.Id, new DateOnly(2026, 11, 1)),
            CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.Data.Should().Be(400);
    }

    [Fact]
    public async Task SyncBybitAccountCommandHandler_WhenBackfillJobIsActive_Returns409WithoutCallingSync()
    {
        await using var context = CreateContext();
        var account = await SeedBybitAccountAsync(context);
        context.ExchangeBackfillJobs.Add(new ExchangeBackfillJob(
            account.UserId,
            account.Id,
            "Bybit",
            new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc),
            FixedNow.UtcDateTime,
            FixedNow.UtcDateTime));
        await context.SaveChangesAsync();

        var accountSync = new Mock<api.Exchanges.Services.IBybitAccountSyncService>();
        var handler = new SyncBybitAccountCommandHandler(context, accountSync.Object);

        var result = await handler.Handle(new SyncBybitAccountCommand(account.UserId, account.Id), CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.Data.Should().Be(409);
        accountSync.Verify(s => s.SyncAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static DataContext CreateContext() => new(
        new DbContextOptionsBuilder<DataContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    private static async Task<Account> SeedBybitAccountAsync(DataContext context)
    {
        var account = new Account("Bybit Spot", 1, EAccountType.Exchange, "Bybit", "UID-1");
        context.Accounts.Add(account);
        await context.SaveChangesAsync();

        var syncStatus = new SyncStatus(account.UserId, account.Id, "Bybit");
        syncStatus.EnableForCredentials();
        context.SyncStatuses.Add(syncStatus);
        await context.SaveChangesAsync();
        return account;
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
