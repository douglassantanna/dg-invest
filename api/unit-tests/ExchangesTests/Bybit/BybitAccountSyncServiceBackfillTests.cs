using api.AzureKeyVault;
using api.Cache;
using api.CoinMarketCap.Service;
using api.Cryptos.Models;
using api.Data;
using api.Exchanges.Bybit;
using api.Exchanges.Models;
using api.Exchanges.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace unit_tests.ExchangesTests.Bybit;

public class BybitAccountSyncServiceBackfillTests
{
    [Fact]
    public async Task BackfillAsync_PersistsTheCapturedEndAsSyncCheckpoint()
    {
        var options = new DbContextOptionsBuilder<DataContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var context = new DataContext(options);
        var account = new Account("Bybit account", 1, EAccountType.Exchange, "Bybit", "UID-001");
        context.Accounts.Add(account);
        await context.SaveChangesAsync();

        var syncStatus = new SyncStatus(1, account.Id, "Bybit");
        syncStatus.EnableForCredentials();
        context.SyncStatuses.Add(syncStatus);
        await context.SaveChangesAsync();

        var keyVault = new Mock<IKeyVaultService>();
        keyVault.Setup(vault => vault.GetSecretReadResultAsync(It.IsAny<string>()))
            .ReturnsAsync(new KeyVaultSecretReadResult(KeyVaultSecretReadStatus.Found, "test-credential"));

        long? requestedEndTime = null;
        var bybitService = new Mock<IBybitService>();
        bybitService.Setup(service => service.GetExecutionsAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        bybitService.Setup(service => service.GetOrderHistoryAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), It.IsAny<int?>(),
                It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>()))
            .Returns(async (string _, string _, BybitRegion _, int? _, long? _, CancellationToken token, long? endTime) =>
            {
                requestedEndTime = endTime;
                await Task.Delay(TimeSpan.FromMilliseconds(50), token);
                return [];
            });
        bybitService.Setup(service => service.GetDepositHistoryAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), It.IsAny<int?>(),
                It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>()))
            .ReturnsAsync([]);
        bybitService.Setup(service => service.GetWithdrawalHistoryAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), It.IsAny<int?>(),
                It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>()))
            .ReturnsAsync([]);
        bybitService.Setup(service => service.GetInternalTransferHistoryAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), It.IsAny<int?>(),
                It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>()))
            .ReturnsAsync([]);
        bybitService.Setup(service => service.GetUniversalTransferHistoryAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), It.IsAny<int?>(),
                It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>()))
            .ReturnsAsync([]);
        bybitService.Setup(service => service.GetWalletBalanceAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), It.IsAny<string>(), It.IsAny<string?>()))
            .ReturnsAsync(new BybitWalletBalanceResponse());
        bybitService.Setup(service => service.GetAccountCoinBalancesAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), It.IsAny<string>(), It.IsAny<string?>()))
            .ReturnsAsync(new BybitAccountCoinBalancesResponse());

        DateTime? persistedCheckpoint = null;
        var orderSyncService = new Mock<IBybitOrderSyncService>();
        orderSyncService.Setup(service => service.UpsertSyncStatusAsync(
                account.UserId,
                account.Id,
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<DateTime?>()))
            .Callback<int, int, string?, CancellationToken, DateTime?>((_, _, _, _, checkpoint) => persistedCheckpoint = checkpoint)
            .Returns(Task.CompletedTask);

        var service = new BybitAccountSyncService(
            bybitService.Object,
            orderSyncService.Object,
            keyVault.Object,
            context,
            Mock.Of<ICoinMarketCapService>(),
            NullLogger<BybitAccountSyncService>.Instance);

        var result = await service.BackfillAsync(account, DateTime.UtcNow.AddMinutes(-1), CancellationToken.None);

        result.IsSuccess.Should().BeTrue(result.Message);
        requestedEndTime.Should().NotBeNull();
        persistedCheckpoint.Should().NotBeNull();
        persistedCheckpoint!.Value.Should().BeCloseTo(
            DateTimeOffset.FromUnixTimeMilliseconds(requestedEndTime!.Value).UtcDateTime,
            TimeSpan.FromMilliseconds(2));
    }

    [Fact]
    public async Task ProcessBackfillJobAsync_ProcessesAtMostFourWindowsPerCycleAndReconcilesOnlyOnCompletion()
    {
        await using var context = CreateContext();
        var account = await SeedAccountAsync(context);
        var from = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);
        var to = from.AddDays(35); // 5 windows of 7 days -> 2 timer ticks with batch size 4
        var job = new ExchangeBackfillJob(account.UserId, account.Id, "Bybit", from, to, to);
        context.ExchangeBackfillJobs.Add(job);
        await context.SaveChangesAsync();

        var bybit = CreateEmptyBybitMock();
        var orderSync = new Mock<IBybitOrderSyncService>();
        orderSync.Setup(s => s.UpsertSyncStatusAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>(), It.IsAny<DateTime?>()))
            .Returns(Task.CompletedTask);

        var service = CreateService(context, bybit.Object, orderSync.Object, windowsPerCycle: 4);

        var firstTick = await service.ProcessBackfillJobAsync(account, job, CancellationToken.None);

        firstTick.IsSuccess.Should().BeTrue(firstTick.Message);
        job.Status.Should().Be(ExchangeBackfillJob.RunningStatus);
        job.CursorUtc.Should().Be(from.AddDays(28));
        job.CompletedAtUtc.Should().BeNull();
        bybit.Verify(s => s.GetWalletBalanceAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), It.IsAny<string>(), It.IsAny<string?>()), Times.Never);
        orderSync.Verify(s => s.UpsertSyncStatusAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>(), It.IsAny<DateTime?>()), Times.Never);

        var secondTick = await service.ProcessBackfillJobAsync(account, job, CancellationToken.None);

        secondTick.IsSuccess.Should().BeTrue(secondTick.Message);
        job.Status.Should().Be(ExchangeBackfillJob.CompletedStatus);
        job.CursorUtc.Should().Be(to);
        job.CompletedAtUtc.Should().NotBeNull();
        job.CalculateProgressPercent().Should().Be(100);
        bybit.Verify(s => s.GetWalletBalanceAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), "UNIFIED", account.ExternalId), Times.Once);
        orderSync.Verify(s => s.UpsertSyncStatusAsync(account.UserId, account.Id, null, It.IsAny<CancellationToken>(), to), Times.Once);
    }

    [Fact]
    public async Task ProcessBackfillJobAsync_WhenRateLimitedMidBatch_PersistsCompletedWindowsAndResumesWithoutCountingFailure()
    {
        await using var context = CreateContext();
        var account = await SeedAccountAsync(context);
        var from = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
        var to = from.AddDays(21);
        var job = new ExchangeBackfillJob(account.UserId, account.Id, "Bybit", from, to, to);
        context.ExchangeBackfillJobs.Add(job);
        await context.SaveChangesAsync();

        var orderCalls = 0;
        var bybit = CreateEmptyBybitMock();
        bybit.Setup(s => s.GetOrderHistoryAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), It.IsAny<int?>(),
                It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>()))
            .ReturnsAsync(() =>
            {
                orderCalls++;
                if (orderCalls == 2)
                    throw new BybitRateLimitException("GET /v5/order/history", 429, new HttpRequestException("Rate limited"));
                return [];
            });

        var service = CreateService(context, bybit.Object, Mock.Of<IBybitOrderSyncService>(), windowsPerCycle: 4);

        var result = await service.ProcessBackfillJobAsync(account, job, CancellationToken.None);

        result.FailureKind.Should().Be(BybitApiFailureKind.RateLimited);
        job.Status.Should().Be(ExchangeBackfillJob.RunningStatus);
        job.CursorUtc.Should().Be(from.AddDays(7));
        job.ConsecutiveFailures.Should().Be(0);
    }

    [Fact]
    public async Task ProcessBackfillJobAsync_WhenTransientErrorRepeatsFiveTimes_MarksJobFailed()
    {
        await using var context = CreateContext();
        var account = await SeedAccountAsync(context);
        var from = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
        var to = from.AddDays(7);
        var job = new ExchangeBackfillJob(account.UserId, account.Id, "Bybit", from, to, to);
        context.ExchangeBackfillJobs.Add(job);
        await context.SaveChangesAsync();

        var bybit = CreateEmptyBybitMock();
        bybit.Setup(s => s.GetOrderHistoryAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), It.IsAny<int?>(),
                It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>()))
            .ThrowsAsync(new BybitTransportException("GET /v5/order/history", new HttpRequestException("timeout")));

        var service = CreateService(context, bybit.Object, Mock.Of<IBybitOrderSyncService>(), windowsPerCycle: 4);

        for (var attempt = 1; attempt < ExchangeBackfillJob.MaxConsecutiveTransientFailures; attempt++)
        {
            var result = await service.ProcessBackfillJobAsync(account, job, CancellationToken.None);
            result.FailureKind.Should().Be(BybitApiFailureKind.Transport);
            job.Status.Should().Be(ExchangeBackfillJob.RunningStatus);
            job.ConsecutiveFailures.Should().Be(attempt);
        }

        await service.ProcessBackfillJobAsync(account, job, CancellationToken.None);

        job.Status.Should().Be(ExchangeBackfillJob.FailedStatus);
        job.ConsecutiveFailures.Should().Be(ExchangeBackfillJob.MaxConsecutiveTransientFailures);
        job.CompletedAtUtc.Should().NotBeNull();
        job.ErrorMessage.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task ProcessBackfillJobAsync_WhenPermanentCredentialError_MarksJobFailedImmediately()
    {
        await using var context = CreateContext();
        var account = await SeedAccountAsync(context);
        var from = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
        var to = from.AddDays(7);
        var job = new ExchangeBackfillJob(account.UserId, account.Id, "Bybit", from, to, to);
        context.ExchangeBackfillJobs.Add(job);
        await context.SaveChangesAsync();

        var bybit = CreateEmptyBybitMock();
        bybit.Setup(s => s.GetOrderHistoryAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), It.IsAny<int?>(),
                It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>()))
            .ThrowsAsync(new BybitApiException(10003, "API key is invalid", "GET /v5/order/history"));

        var service = CreateService(context, bybit.Object, Mock.Of<IBybitOrderSyncService>(), windowsPerCycle: 4);

        var result = await service.ProcessBackfillJobAsync(account, job, CancellationToken.None);

        result.FailureKind.Should().Be(BybitApiFailureKind.PermanentCredential);
        job.Status.Should().Be(ExchangeBackfillJob.FailedStatus);
        job.CompletedAtUtc.Should().NotBeNull();
    }

    private static DataContext CreateContext() => new(
        new DbContextOptionsBuilder<DataContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    private static async Task<Account> SeedAccountAsync(DataContext context)
    {
        var account = new Account("Bybit account", 1, EAccountType.Exchange, "Bybit", "UID-001");
        context.Accounts.Add(account);
        await context.SaveChangesAsync();

        var syncStatus = new SyncStatus(1, account.Id, "Bybit");
        syncStatus.EnableForCredentials();
        context.SyncStatuses.Add(syncStatus);
        await context.SaveChangesAsync();
        return account;
    }

    private static Mock<IBybitService> CreateEmptyBybitMock()
    {
        var bybitService = new Mock<IBybitService>();
        bybitService.Setup(service => service.GetExecutionsAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        bybitService.Setup(service => service.GetOrderHistoryAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), It.IsAny<int?>(),
                It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>()))
            .ReturnsAsync([]);
        bybitService.Setup(service => service.GetDepositHistoryAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), It.IsAny<int?>(),
                It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>()))
            .ReturnsAsync([]);
        bybitService.Setup(service => service.GetWithdrawalHistoryAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), It.IsAny<int?>(),
                It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>()))
            .ReturnsAsync([]);
        bybitService.Setup(service => service.GetInternalTransferHistoryAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), It.IsAny<int?>(),
                It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>()))
            .ReturnsAsync([]);
        bybitService.Setup(service => service.GetUniversalTransferHistoryAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), It.IsAny<int?>(),
                It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>()))
            .ReturnsAsync([]);
        bybitService.Setup(service => service.GetWalletBalanceAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), It.IsAny<string>(), It.IsAny<string?>()))
            .ReturnsAsync(new BybitWalletBalanceResponse());
        bybitService.Setup(service => service.GetAccountCoinBalancesAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), It.IsAny<string>(), It.IsAny<string?>()))
            .ReturnsAsync(new BybitAccountCoinBalancesResponse());
        return bybitService;
    }

    private static BybitAccountSyncService CreateService(
        DataContext context,
        IBybitService bybitService,
        IBybitOrderSyncService orderSyncService,
        int windowsPerCycle)
    {
        var keyVault = new Mock<IKeyVaultService>();
        keyVault.Setup(vault => vault.GetSecretReadResultAsync(It.IsAny<string>()))
            .ReturnsAsync(new KeyVaultSecretReadResult(KeyVaultSecretReadStatus.Found, "test-credential"));

        return new BybitAccountSyncService(
            bybitService,
            orderSyncService,
            keyVault.Object,
            context,
            Mock.Of<ICoinMarketCapService>(),
            NullLogger<BybitAccountSyncService>.Instance,
            bybitSettings: Options.Create(new BybitSettings { BackfillWindowsPerCycle = windowsPerCycle }));
    }
}
