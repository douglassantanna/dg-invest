using api.AzureKeyVault;
using api.CoinMarketCap.Service;
using api.Cache;
using api.Cryptos.Models;
using api.Data;
using api.Exchanges.Bybit;
using api.Exchanges.Models;
using api.Exchanges.Services;
using api.Services.Contracts;
using api.Users.Models;
using functions;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace unit_tests.FunctionsTests;

public class SyncBybitOrdersTests
{
    [Fact]
    public async Task Run_AfterTenConsecutiveTransportFailures_PausesOnlyAffectedUserAndNotifiesOnce()
    {
        var options = new DbContextOptionsBuilder<DataContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        using var context = new DataContext(options);
        var failingUser = new User("Failing User", "failing@example.com", "hash", Role.User);
        var healthyUser = new User("Healthy User", "healthy@example.com", "hash", Role.User);
        context.Users.AddRange(failingUser, healthyUser);
        await context.SaveChangesAsync();

        var failingAccount = new Account("Failing Bybit", failingUser.Id, EAccountType.Exchange, "Bybit", "UID-FAIL");
        var healthyAccount = new Account("Healthy Bybit", healthyUser.Id, EAccountType.Exchange, "Bybit", "UID-OK");
        var failingIntegration = new ExchangeIntegration(failingUser.Id, "Bybit");
        var healthyIntegration = new ExchangeIntegration(healthyUser.Id, "Bybit");
        context.AddRange(failingAccount, healthyAccount, failingIntegration, healthyIntegration);
        await context.SaveChangesAsync();

        var failingStatus = new SyncStatus(failingUser.Id, failingAccount.Id, "Bybit");
        var healthyStatus = new SyncStatus(healthyUser.Id, healthyAccount.Id, "Bybit");
        failingStatus.EnableForCredentials();
        healthyStatus.EnableForCredentials();
        context.AddRange(failingStatus, healthyStatus);
        await context.SaveChangesAsync();

        var secrets = new Dictionary<string, string>
        {
            [BybitCredentialKeys.LegacyAccountKey(failingUser.Id, failingAccount.Id, "api-key")] = "failing-key",
            [BybitCredentialKeys.LegacyAccountKey(failingUser.Id, failingAccount.Id, "api-secret")] = "failing-secret",
            [BybitCredentialKeys.LegacyAccountKey(healthyUser.Id, healthyAccount.Id, "api-key")] = "healthy-key",
            [BybitCredentialKeys.LegacyAccountKey(healthyUser.Id, healthyAccount.Id, "api-secret")] = "healthy-secret"
        };
        var keyVault = new Mock<IKeyVaultService>();
        keyVault.Setup(service => service.GetSecretReadResultAsync(It.IsAny<string>()))
            .Returns((string key) => Task.FromResult(secrets.TryGetValue(key, out var secret)
                ? new KeyVaultSecretReadResult(KeyVaultSecretReadStatus.Found, secret)
                : new KeyVaultSecretReadResult(KeyVaultSecretReadStatus.NotFound)));

        var bybitService = new Mock<IBybitService>();
        bybitService.Setup(service => service.GetOrderHistoryAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), It.IsAny<int?>(), It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>()))
            .ReturnsAsync([]);
        bybitService.Setup(service => service.GetDepositHistoryAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), It.IsAny<int?>(), It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>()))
            .Returns((string key, string _, BybitRegion _, int? _, long? _, CancellationToken _, long? _) =>
                key == "failing-key"
                    ? Task.FromException<List<BybitDepositWithdrawalRow>>(
                        new BybitTransportException("/v5/asset/deposit/query-record", new HttpRequestException("connection reset")))
                    : Task.FromResult(new List<BybitDepositWithdrawalRow>()));
        bybitService.Setup(service => service.GetWithdrawalHistoryAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), It.IsAny<int?>(), It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>()))
            .ReturnsAsync([]);
        bybitService.Setup(service => service.GetInternalTransferHistoryAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), It.IsAny<int?>(), It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>()))
            .ReturnsAsync([]);
        var emailService = new Mock<IEmailService>();
        emailService.Setup(service => service.SendBybitIntegrationPausedAlertAsync(It.IsAny<BybitIntegrationPausedAlert>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var function = CreateFunction(
            bybitService.Object,
            Mock.Of<IBybitOrderSyncService>(),
            keyVault.Object,
            context,
            emailService.Object);
        var functionContext = new Mock<FunctionContext>();
        functionContext.SetupGet(item => item.CancellationToken).Returns(CancellationToken.None);

        for (var attempt = 0; attempt < ExchangeIntegration.TransportFailurePauseThreshold; attempt++)
            await function.Run(null!, functionContext.Object);

        var paused = await context.ExchangeIntegrations.SingleAsync(item => item.UserId == failingUser.Id);
        paused.Enabled.Should().BeFalse();
        paused.Status.Should().Be(ExchangeIntegration.AutoPausedStatus);
        paused.ConsecutiveTransportFailures.Should().Be(ExchangeIntegration.TransportFailurePauseThreshold);
        (await context.ExchangeIntegrations.SingleAsync(item => item.UserId == healthyUser.Id)).Enabled.Should().BeTrue();
        bybitService.Verify(service => service.GetDepositHistoryAsync(
            "failing-key", "failing-secret", It.IsAny<BybitRegion>(), 50, It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>()), Times.Exactly(10));
        emailService.Verify(service => service.SendBybitIntegrationPausedAlertAsync(
            It.Is<BybitIntegrationPausedAlert>(alert => alert.UserId == failingUser.Id && alert.UserEmail == failingUser.Email),
            It.IsAny<CancellationToken>()), Times.Once);

        await function.Run(null!, functionContext.Object);

        bybitService.Verify(service => service.GetDepositHistoryAsync(
            "failing-key", "failing-secret", It.IsAny<BybitRegion>(), 50, It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>()), Times.Exactly(10));
        keyVault.Verify(service => service.GetSecretReadResultAsync(
            BybitCredentialKeys.LegacyAccountKey(failingUser.Id, failingAccount.Id, "api-key")), Times.Exactly(10));
        emailService.Verify(service => service.SendBybitIntegrationPausedAlertAsync(It.IsAny<BybitIntegrationPausedAlert>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Run_WithAccountCredentials_UsesCanonicalAccountKeysOverIntegrationKeys()
    {
        var options = new DbContextOptionsBuilder<DataContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var context = new DataContext(options);
        var account = new Account("Futures", 1, EAccountType.Exchange, "Bybit", "UID-001");
        var integration = new ExchangeIntegration(1, "Bybit");
        integration.MarkEnabled();
        context.AddRange(account, integration);
        await context.SaveChangesAsync();

        var status = new SyncStatus(1, account.Id, "Bybit");
        status.EnableForCredentials();
        context.SyncStatuses.Add(status);
        await context.SaveChangesAsync();

        var accountApiKey = BybitCredentialKeys.LegacyAccountKey(1, account.Id, "api-key");
        var accountApiSecret = BybitCredentialKeys.LegacyAccountKey(1, account.Id, "api-secret");
        var integrationApiKey = BybitCredentialKeys.LegacyIntegrationKey(1, "api-key");
        var integrationApiSecret = BybitCredentialKeys.LegacyIntegrationKey(1, "api-secret");
        var secrets = new Dictionary<string, string>
        {
            [accountApiKey] = "account-api-key",
            [accountApiSecret] = "account-api-secret",
            [integrationApiKey] = "integration-api-key",
            [integrationApiSecret] = "integration-api-secret"
        };
        var keyVault = new Mock<IKeyVaultService>();
        keyVault
            .Setup(x => x.GetSecretReadResultAsync(It.IsAny<string>()))
            .Returns((string key) => Task.FromResult(secrets.TryGetValue(key, out var value)
                ? new KeyVaultSecretReadResult(KeyVaultSecretReadStatus.Found, value)
                : throw new InvalidOperationException($"Unexpected vault key: {key}")));
        var bybitService = new Mock<IBybitService>();
         bybitService.Setup(x => x.GetOrderHistoryAsync("account-api-key", "account-api-secret", It.IsAny<BybitRegion>(), 50, It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>())).ReturnsAsync([]);
         bybitService.Setup(x => x.GetDepositHistoryAsync("account-api-key", "account-api-secret", It.IsAny<BybitRegion>(), 50, It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>())).ReturnsAsync([]);
         bybitService.Setup(x => x.GetWithdrawalHistoryAsync("account-api-key", "account-api-secret", It.IsAny<BybitRegion>(), 50, It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>())).ReturnsAsync([]);
         bybitService.Setup(x => x.GetInternalTransferHistoryAsync("account-api-key", "account-api-secret", It.IsAny<BybitRegion>(), 50, It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>())).ReturnsAsync([]);
         bybitService.Setup(x => x.GetUniversalTransferHistoryAsync("account-api-key", "account-api-secret", It.IsAny<BybitRegion>(), 50, It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>())).ReturnsAsync([]);
        var orderSyncService = new Mock<IBybitOrderSyncService>();
        var function = CreateFunction(bybitService.Object, orderSyncService.Object, keyVault.Object, context);
        var functionContext = new Mock<FunctionContext>();
        functionContext.SetupGet(x => x.CancellationToken).Returns(CancellationToken.None);

        await function.Run(null!, functionContext.Object);

         bybitService.Verify(x => x.GetOrderHistoryAsync("account-api-key", "account-api-secret", It.IsAny<BybitRegion>(), 50, It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>()), Times.Once);
         bybitService.Verify(x => x.GetDepositHistoryAsync("account-api-key", "account-api-secret", It.IsAny<BybitRegion>(), 50, It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>()), Times.Once);
         bybitService.Verify(x => x.GetWithdrawalHistoryAsync("account-api-key", "account-api-secret", It.IsAny<BybitRegion>(), 50, It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>()), Times.Once);
        // Universal transfers are fetched per account with the account's own key; integration keys are never used for sync.
         bybitService.Verify(x => x.GetUniversalTransferHistoryAsync("account-api-key", "account-api-secret", It.IsAny<BybitRegion>(), 50, It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>()), Times.Once);
        keyVault.Verify(x => x.GetSecretReadResultAsync(integrationApiKey), Times.Never);
        keyVault.Verify(x => x.GetSecretReadResultAsync(integrationApiSecret), Times.Never);
    }

    [Fact]
    public async Task Run_WhenIntegrationIsDisconnected_ShouldNotReadCredentialsOrCallBybit()
    {
        var options = new DbContextOptionsBuilder<DataContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var context = new DataContext(options);
        var account = new Account("Futures", 1, EAccountType.Exchange, "Bybit", "UID-001");
        var integration = new ExchangeIntegration(1, "Bybit");
        integration.MarkEnabled();
        integration.MarkDisconnected();
        var status = new SyncStatus(1, 1, "Bybit");
        status.EnableForCredentials();
        context.AddRange(account, integration, status);
        await context.SaveChangesAsync();
        var keyVault = new Mock<IKeyVaultService>();
        var bybitService = new Mock<IBybitService>();
        var orderSyncService = new Mock<IBybitOrderSyncService>();
        var function = CreateFunction(bybitService.Object, orderSyncService.Object, keyVault.Object, context);
        var functionContext = new Mock<FunctionContext>();
        functionContext.SetupGet(x => x.CancellationToken).Returns(CancellationToken.None);

        await function.Run(null!, functionContext.Object);

        keyVault.Verify(x => x.GetSecretReadResultAsync(It.IsAny<string>()), Times.Never);
         bybitService.Verify(x => x.GetOrderHistoryAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), It.IsAny<int?>(), It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>()), Times.Never);
    }

    [Fact]
    public async Task Run_WhenExternalIdBelongsToManualOrOtherExchangeAccount_ShouldSkipAccount()
    {
        var options = new DbContextOptionsBuilder<DataContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var context = new DataContext(options);
        var manual = new Account("Manual with external", 1);
        manual.SetExternalId("manual-external");
        var otherExchange = new Account("Other exchange", 1, EAccountType.Exchange, "Binance", "binance-uid");
        var integration = new ExchangeIntegration(1, "Bybit");
        integration.MarkEnabled();
        context.AddRange(manual, otherExchange, integration);
        await context.SaveChangesAsync();
        var keyVault = new Mock<IKeyVaultService>();
        var bybitService = new Mock<IBybitService>();
        var orderSyncService = new Mock<IBybitOrderSyncService>();
        var function = CreateFunction(bybitService.Object, orderSyncService.Object, keyVault.Object, context);
        var functionContext = new Mock<FunctionContext>();
        functionContext.SetupGet(x => x.CancellationToken).Returns(CancellationToken.None);

        await function.Run(null!, functionContext.Object);

        keyVault.Verify(x => x.GetSecretReadResultAsync(It.IsAny<string>()), Times.Never);
         bybitService.Verify(x => x.GetOrderHistoryAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), It.IsAny<int?>(), It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>()), Times.Never);
    }

    [Fact]
    public async Task Run_WhenAccountHasCredentialsButNoIntegrationRow_ShouldStillPollAccount()
    {
        var options = new DbContextOptionsBuilder<DataContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var context = new DataContext(options);
        var account = new Account("Futures", 1, EAccountType.Exchange, "Bybit", "UID-001");
        context.Accounts.Add(account);
        await context.SaveChangesAsync();
        var status = new SyncStatus(1, account.Id, "Bybit");
        status.EnableForCredentials();
        context.SyncStatuses.Add(status);
        await context.SaveChangesAsync();
        var keyVault = new Mock<IKeyVaultService>();
        keyVault.Setup(x => x.GetSecretReadResultAsync(BybitCredentialKeys.LegacyAccountKey(1, account.Id, "api-key")))
            .ReturnsAsync(new KeyVaultSecretReadResult(KeyVaultSecretReadStatus.Found, "api-key"));
        keyVault.Setup(x => x.GetSecretReadResultAsync(BybitCredentialKeys.LegacyAccountKey(1, account.Id, "api-secret")))
            .ReturnsAsync(new KeyVaultSecretReadResult(KeyVaultSecretReadStatus.Found, "api-secret"));
        var bybitService = new Mock<IBybitService>();
         bybitService.Setup(x => x.GetOrderHistoryAsync("api-key", "api-secret", It.IsAny<BybitRegion>(), 50, It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>())).ReturnsAsync([]);
         bybitService.Setup(x => x.GetDepositHistoryAsync("api-key", "api-secret", It.IsAny<BybitRegion>(), 50, It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>())).ReturnsAsync([]);
         bybitService.Setup(x => x.GetWithdrawalHistoryAsync("api-key", "api-secret", It.IsAny<BybitRegion>(), 50, It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>())).ReturnsAsync([]);
        var function = CreateFunction(bybitService.Object, Mock.Of<IBybitOrderSyncService>(), keyVault.Object, context);
        var functionContext = new Mock<FunctionContext>();
        functionContext.SetupGet(x => x.CancellationToken).Returns(CancellationToken.None);

        await function.Run(null!, functionContext.Object);

         bybitService.Verify(x => x.GetOrderHistoryAsync("api-key", "api-secret", It.IsAny<BybitRegion>(), 50, It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>()), Times.Once);
    }

    [Fact]
    public async Task Run_WhenAccountHasStatus_ShouldUseCanonicalCredentials()
    {
        var options = new DbContextOptionsBuilder<DataContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var context = new DataContext(options);
        var account = new Account("Legacy Futures", 1, EAccountType.Exchange, "Bybit", "UID-LEGACY");
        context.Accounts.Add(account);
        await context.SaveChangesAsync();
        var status = new SyncStatus(1, account.Id, "Bybit");
        status.EnableForCredentials();
        context.SyncStatuses.Add(status);
        await context.SaveChangesAsync();
        var legacyApiKey = BybitCredentialKeys.LegacyAccountKey(1, account.Id, "api-key");
        var legacyApiSecret = BybitCredentialKeys.LegacyAccountKey(1, account.Id, "api-secret");
        var keyVault = new Mock<IKeyVaultService>();
        keyVault.Setup(x => x.GetSecretReadResultAsync(legacyApiKey))
            .ReturnsAsync(new KeyVaultSecretReadResult(KeyVaultSecretReadStatus.Found, "legacy-api-key"));
        keyVault.Setup(x => x.GetSecretReadResultAsync(legacyApiSecret))
            .ReturnsAsync(new KeyVaultSecretReadResult(KeyVaultSecretReadStatus.Found, "legacy-api-secret"));
        var bybitService = new Mock<IBybitService>();
         bybitService.Setup(x => x.GetOrderHistoryAsync("legacy-api-key", "legacy-api-secret", It.IsAny<BybitRegion>(), 50, It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>())).ReturnsAsync([]);
         bybitService.Setup(x => x.GetDepositHistoryAsync("legacy-api-key", "legacy-api-secret", It.IsAny<BybitRegion>(), 50, It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>())).ReturnsAsync([]);
         bybitService.Setup(x => x.GetWithdrawalHistoryAsync("legacy-api-key", "legacy-api-secret", It.IsAny<BybitRegion>(), 50, It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>())).ReturnsAsync([]);
        var function = CreateFunction(bybitService.Object, Mock.Of<IBybitOrderSyncService>(), keyVault.Object, context);
        var functionContext = new Mock<FunctionContext>();
        functionContext.SetupGet(x => x.CancellationToken).Returns(CancellationToken.None);

        await function.Run(null!, functionContext.Object);

         bybitService.Verify(x => x.GetOrderHistoryAsync("legacy-api-key", "legacy-api-secret", It.IsAny<BybitRegion>(), 50, It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>()), Times.Once);
    }

    [Fact]
    public async Task Run_WhenAccountBalanceIsZero_ShouldRecordTheWalletCashAsTheOpeningBalance()
    {
        var options = new DbContextOptionsBuilder<DataContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var context = new DataContext(options);
        var account = new Account("Futures", 1, EAccountType.Exchange, "Bybit", "UID-001");
        var integration = new ExchangeIntegration(1, "Bybit");
        integration.MarkEnabled();
        context.AddRange(account, integration);
        await context.SaveChangesAsync();

        var status = new SyncStatus(1, account.Id, "Bybit");
        status.EnableForCredentials();
        context.SyncStatuses.Add(status);
        await context.SaveChangesAsync();

        var keyVault = new Mock<IKeyVaultService>();
        keyVault.Setup(x => x.GetSecretReadResultAsync(BybitCredentialKeys.LegacyAccountKey(1, account.Id, "api-key")))
            .ReturnsAsync(new KeyVaultSecretReadResult(KeyVaultSecretReadStatus.Found, "api-key"));
        keyVault.Setup(x => x.GetSecretReadResultAsync(BybitCredentialKeys.LegacyAccountKey(1, account.Id, "api-secret")))
            .ReturnsAsync(new KeyVaultSecretReadResult(KeyVaultSecretReadStatus.Found, "api-secret"));

        var bybitService = new Mock<IBybitService>();
        bybitService.Setup(x => x.GetAccountCoinBalanceAsync("api-key", "api-secret", It.IsAny<BybitRegion>(), "FUND", "USDT", "UID-001"))
            .ReturnsAsync(AccountCoinBalance("FUND", "USDT", "1000", "UID-001"));
        bybitService.Setup(x => x.GetAccountCoinBalanceAsync("api-key", "api-secret", It.IsAny<BybitRegion>(), "FUND", "USDC", "UID-001"))
            .ReturnsAsync(AccountCoinBalance("FUND", "USDC", "0", "UID-001"));
        bybitService.Setup(x => x.GetAccountCoinBalanceAsync("api-key", "api-secret", It.IsAny<BybitRegion>(), "UNIFIED", "USDT", "UID-001"))
            .ReturnsAsync(AccountCoinBalance("UNIFIED", "USDT", "6000", "UID-001"));
        bybitService.Setup(x => x.GetAccountCoinBalanceAsync("api-key", "api-secret", It.IsAny<BybitRegion>(), "UNIFIED", "USDC", "UID-001"))
            .ReturnsAsync(AccountCoinBalance("UNIFIED", "USDC", "4000", "UID-001"));
         bybitService.Setup(x => x.GetOrderHistoryAsync("api-key", "api-secret", It.IsAny<BybitRegion>(), 50, It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>())).ReturnsAsync([]);
         bybitService.Setup(x => x.GetDepositHistoryAsync("api-key", "api-secret", It.IsAny<BybitRegion>(), 50, It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>())).ReturnsAsync([]);
         bybitService.Setup(x => x.GetWithdrawalHistoryAsync("api-key", "api-secret", It.IsAny<BybitRegion>(), 50, It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>())).ReturnsAsync([]);
        // The wallet is read at the end of the run, so the rest of the run has to succeed first.
        bybitService.Setup(x => x.GetInternalTransferHistoryAsync("api-key", "api-secret", It.IsAny<BybitRegion>(), 50, It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>())).ReturnsAsync([]);
        bybitService.Setup(x => x.GetUniversalTransferHistoryAsync("api-key", "api-secret", It.IsAny<BybitRegion>(), 50, It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>())).ReturnsAsync([]);
        bybitService.Setup(x => x.GetAccountCoinBalancesAsync("api-key", "api-secret", It.IsAny<BybitRegion>(), It.IsAny<string>(), It.IsAny<string?>())).ReturnsAsync(new BybitAccountCoinBalancesResponse());
        var orderSyncService = new Mock<IBybitOrderSyncService>();
        orderSyncService.Setup(x => x.ProcessOpeningBalanceAsync(account, 1, 11000m, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var function = CreateFunction(bybitService.Object, orderSyncService.Object, keyVault.Object, context);
        var functionContext = new Mock<FunctionContext>();
        functionContext.SetupGet(x => x.CancellationToken).Returns(CancellationToken.None);

        await function.Run(null!, functionContext.Object);

        orderSyncService.Verify(x => x.ProcessOpeningBalanceAsync(account, 1, 11000m, It.IsAny<CancellationToken>()), Times.Once);
         bybitService.Verify(x => x.GetOrderHistoryAsync("api-key", "api-secret", It.IsAny<BybitRegion>(), 50, It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>()), Times.Once);
    }

    [Fact]
    public async Task Run_WhenInternalTransfersExist_ShouldProcessTransfersForAccount()
    {
        var options = new DbContextOptionsBuilder<DataContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var context = new DataContext(options);
        var account = new Account("Futures", 1, EAccountType.Exchange, "Bybit", "UID-001");
        var integration = new ExchangeIntegration(1, "Bybit");
        integration.MarkEnabled();
        context.AddRange(account, integration);
        await context.SaveChangesAsync();

        var status = new SyncStatus(1, account.Id, "Bybit");
        status.EnableForCredentials();
        context.SyncStatuses.Add(status);
        await context.SaveChangesAsync();

        var keyVault = new Mock<IKeyVaultService>();
        keyVault.Setup(x => x.GetSecretReadResultAsync(BybitCredentialKeys.LegacyAccountKey(1, account.Id, "api-key")))
            .ReturnsAsync(new KeyVaultSecretReadResult(KeyVaultSecretReadStatus.Found, "api-key"));
        keyVault.Setup(x => x.GetSecretReadResultAsync(BybitCredentialKeys.LegacyAccountKey(1, account.Id, "api-secret")))
            .ReturnsAsync(new KeyVaultSecretReadResult(KeyVaultSecretReadStatus.Found, "api-secret"));

        var transfer = new BybitInternalTransferRow
        {
            TransferId = "transfer-1",
            Coin = "USDT",
            Amount = "250",
            ToAccountType = "UNIFIED",
            ToMemberId = "UID-001",
            Timestamp = "1790000000000"
        };
        var bybitService = new Mock<IBybitService>();
         bybitService.Setup(x => x.GetOrderHistoryAsync("api-key", "api-secret", It.IsAny<BybitRegion>(), 50, It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>())).ReturnsAsync([]);
         bybitService.Setup(x => x.GetDepositHistoryAsync("api-key", "api-secret", It.IsAny<BybitRegion>(), 50, It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>())).ReturnsAsync([]);
         bybitService.Setup(x => x.GetWithdrawalHistoryAsync("api-key", "api-secret", It.IsAny<BybitRegion>(), 50, It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>())).ReturnsAsync([]);
         bybitService.Setup(x => x.GetInternalTransferHistoryAsync("api-key", "api-secret", It.IsAny<BybitRegion>(), 50, It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>())).ReturnsAsync([transfer]);
         bybitService.Setup(x => x.GetUniversalTransferHistoryAsync("api-key", "api-secret", It.IsAny<BybitRegion>(), 50, It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>())).ReturnsAsync([]);
        var orderSyncService = new Mock<IBybitOrderSyncService>();
        orderSyncService.Setup(x => x.ProcessInternalTransferAsync(transfer, account, 1, It.IsAny<CancellationToken>(), false))
            .ReturnsAsync(true);
        var function = CreateFunction(bybitService.Object, orderSyncService.Object, keyVault.Object, context);
        var functionContext = new Mock<FunctionContext>();
        functionContext.SetupGet(x => x.CancellationToken).Returns(CancellationToken.None);

        await function.Run(null!, functionContext.Object);

        orderSyncService.Verify(x => x.ProcessInternalTransferAsync(transfer, account, 1, It.IsAny<CancellationToken>(), false), Times.Once);
    }

    [Fact]
    public async Task Run_WhenBybitRejectsHistoryRequest_ShouldRecordBybitError()
    {
        var options = new DbContextOptionsBuilder<DataContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var context = new DataContext(options);
        var account = new Account("Futures", 1, EAccountType.Exchange, "Bybit", "UID-001");
        var integration = new ExchangeIntegration(1, "Bybit");
        integration.MarkEnabled();
        context.AddRange(account, integration);
        await context.SaveChangesAsync();

        var status = new SyncStatus(1, account.Id, "Bybit");
        status.EnableForCredentials();
        context.SyncStatuses.Add(status);
        await context.SaveChangesAsync();

        var keyVault = new Mock<IKeyVaultService>();
        keyVault.Setup(x => x.GetSecretReadResultAsync(BybitCredentialKeys.LegacyAccountKey(1, account.Id, "api-key")))
            .ReturnsAsync(new KeyVaultSecretReadResult(KeyVaultSecretReadStatus.Found, "api-key"));
        keyVault.Setup(x => x.GetSecretReadResultAsync(BybitCredentialKeys.LegacyAccountKey(1, account.Id, "api-secret")))
            .ReturnsAsync(new KeyVaultSecretReadResult(KeyVaultSecretReadStatus.Found, "api-secret"));
        var bybitService = new Mock<IBybitService>();
         bybitService.Setup(x => x.GetOrderHistoryAsync("api-key", "api-secret", It.IsAny<BybitRegion>(), 50, It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>()))
            .ThrowsAsync(new BybitApiException(10003, "API key is invalid"));
        var orderSyncService = new Mock<IBybitOrderSyncService>();
        var function = CreateFunction(bybitService.Object, orderSyncService.Object, keyVault.Object, context);
        var functionContext = new Mock<FunctionContext>();
        functionContext.SetupGet(x => x.CancellationToken).Returns(CancellationToken.None);

        await function.Run(null!, functionContext.Object);

        orderSyncService.Verify(x => x.MarkSyncStatusErrorAsync(1, account.Id,
            It.Is<string>(message => message.Contains("[Bybit 10003]")), It.IsAny<CancellationToken>()), Times.Once);
        integration.Status.Should().Be(ExchangeIntegration.AutoPausedStatus);
        integration.Enabled.Should().BeFalse();
         bybitService.Verify(x => x.GetDepositHistoryAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), It.IsAny<int?>(), It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>()), Times.Never);
        bybitService.Verify(x => x.GetWithdrawalHistoryAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), It.IsAny<int?>(), It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>()), Times.Never);
    }

    [Fact]
    public async Task Run_WhenAccountKeyLacksWithdrawalHistoryPermission_DoesNotPauseIntegration()
    {
        var options = new DbContextOptionsBuilder<DataContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        using var context = new DataContext(options);
        var user = new User("Bybit User", "bybit@example.com", "hash", Role.User);
        context.Users.Add(user);
        await context.SaveChangesAsync();

        var subaccount = new Account("Bybit subaccount", user.Id, EAccountType.Exchange, "Bybit", "UID-001");
        var healthyAccount = new Account("Healthy Bybit account", user.Id, EAccountType.Exchange, "Bybit", "UID-002");
        var integration = new ExchangeIntegration(user.Id, "Bybit");
        integration.MarkEnabled();
        context.AddRange(subaccount, healthyAccount, integration);
        await context.SaveChangesAsync();

        var subaccountStatus = new SyncStatus(user.Id, subaccount.Id, "Bybit");
        var healthyStatus = new SyncStatus(user.Id, healthyAccount.Id, "Bybit");
        subaccountStatus.EnableForCredentials();
        healthyStatus.EnableForCredentials();
        context.SyncStatuses.AddRange(subaccountStatus, healthyStatus);
        await context.SaveChangesAsync();

        var secrets = new Dictionary<string, string>
        {
            [BybitCredentialKeys.LegacyAccountKey(user.Id, subaccount.Id, "api-key")] = "subaccount-key",
            [BybitCredentialKeys.LegacyAccountKey(user.Id, subaccount.Id, "api-secret")] = "subaccount-secret",
            [BybitCredentialKeys.LegacyAccountKey(user.Id, healthyAccount.Id, "api-key")] = "healthy-key",
            [BybitCredentialKeys.LegacyAccountKey(user.Id, healthyAccount.Id, "api-secret")] = "healthy-secret"
        };
        var keyVault = new Mock<IKeyVaultService>();
        keyVault.Setup(service => service.GetSecretReadResultAsync(It.IsAny<string>()))
            .Returns((string name) => Task.FromResult(secrets.TryGetValue(name, out var secret)
                ? new KeyVaultSecretReadResult(KeyVaultSecretReadStatus.Found, secret)
                : new KeyVaultSecretReadResult(KeyVaultSecretReadStatus.NotFound)));

        var bybitService = new Mock<IBybitService>();
        bybitService.Setup(service => service.GetOrderHistoryAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), 50, It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>()))
            .ReturnsAsync([]);
        bybitService.Setup(service => service.GetDepositHistoryAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), 50, It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>()))
            .ReturnsAsync([]);
        bybitService.Setup(service => service.GetWithdrawalHistoryAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), 50, It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>()))
            .Returns((string apiKey, string _, BybitRegion _, int? _, long? _, CancellationToken _, long? _) =>
                apiKey == "subaccount-key"
                    ? Task.FromException<List<BybitDepositWithdrawalRow>>(
                        new BybitApiException(10005, "Permission denied for this endpoint", "withdrawal history"))
                    : Task.FromResult(new List<BybitDepositWithdrawalRow>()));
        bybitService.Setup(service => service.GetInternalTransferHistoryAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), 50, It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>()))
            .ReturnsAsync([]);
        bybitService.Setup(service => service.GetUniversalTransferHistoryAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), It.IsAny<int?>(), It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>()))
            .ReturnsAsync([]);

        var function = CreateFunction(
            bybitService.Object,
            Mock.Of<IBybitOrderSyncService>(),
            keyVault.Object,
            context);
        var functionContext = new Mock<FunctionContext>();
        functionContext.SetupGet(item => item.CancellationToken).Returns(CancellationToken.None);

        await function.Run(null!, functionContext.Object);

        integration.Enabled.Should().BeTrue();
        integration.Status.Should().NotBe(ExchangeIntegration.AutoPausedStatus);
        bybitService.Verify(service => service.GetOrderHistoryAsync(
            "subaccount-key", "subaccount-secret", It.IsAny<BybitRegion>(), 50,
            It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>()), Times.Once);
        bybitService.Verify(service => service.GetOrderHistoryAsync(
            "healthy-key", "healthy-secret", It.IsAny<BybitRegion>(), 50,
            It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>()), Times.Once);
        bybitService.Verify(service => service.GetWithdrawalHistoryAsync(
            "healthy-key", "healthy-secret", It.IsAny<BybitRegion>(), 50,
            It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>()), Times.Once);
    }

    [Fact]
    public async Task Run_WhenUniversalTransferCredentialsAreRejected_ShouldAutoPauseIntegrationImmediately()
    {
        var options = new DbContextOptionsBuilder<DataContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var context = new DataContext(options);
        var account = new Account("Futures", 1, EAccountType.Exchange, "Bybit", "UID-001");
        var integration = new ExchangeIntegration(1, "Bybit");
        integration.MarkEnabled();
        context.AddRange(account, integration);
        await context.SaveChangesAsync();
        var status = new SyncStatus(1, account.Id, "Bybit");
        status.EnableForCredentials();
        context.SyncStatuses.Add(status);
        await context.SaveChangesAsync();

        var keyVault = new Mock<IKeyVaultService>();
        keyVault.Setup(x => x.GetSecretReadResultAsync(It.IsAny<string>()))
            .ReturnsAsync(new KeyVaultSecretReadResult(KeyVaultSecretReadStatus.Found, "credential"));
        var bybitService = new Mock<IBybitService>();
         bybitService.Setup(x => x.GetOrderHistoryAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), 50, It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>())).ReturnsAsync([]);
         bybitService.Setup(x => x.GetDepositHistoryAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), 50, It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>())).ReturnsAsync([]);
         bybitService.Setup(x => x.GetWithdrawalHistoryAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), 50, It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>())).ReturnsAsync([]);
         bybitService.Setup(x => x.GetInternalTransferHistoryAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), 50, It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>())).ReturnsAsync([]);
         bybitService.Setup(x => x.GetUniversalTransferHistoryAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), 50, It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>()))
            .ThrowsAsync(new BybitApiException(10003, "API key is invalid"));
        var function = CreateFunction(bybitService.Object, Mock.Of<IBybitOrderSyncService>(), keyVault.Object, context);
        var functionContext = new Mock<FunctionContext>();
        functionContext.SetupGet(x => x.CancellationToken).Returns(CancellationToken.None);

        await function.Run(null!, functionContext.Object);

        integration.Status.Should().Be(ExchangeIntegration.AutoPausedStatus);
        integration.Enabled.Should().BeFalse();
    }

    [Fact]
    public async Task Run_WhenCancellationIsRequested_ShouldPropagateCancellation()
    {
        var options = new DbContextOptionsBuilder<DataContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var context = new DataContext(options);
        var account = new Account("Futures", 1, EAccountType.Exchange, "Bybit", "UID-001");
        var integration = new ExchangeIntegration(1, "Bybit");
        integration.MarkEnabled();
        context.AddRange(account, integration);
        await context.SaveChangesAsync();
        var status = new SyncStatus(1, account.Id, "Bybit");
        status.EnableForCredentials();
        context.SyncStatuses.Add(status);
        await context.SaveChangesAsync();

        using var cancellation = new CancellationTokenSource();
        var keyVault = new Mock<IKeyVaultService>();
        keyVault.Setup(x => x.GetSecretReadResultAsync(It.IsAny<string>()))
            .ReturnsAsync(new KeyVaultSecretReadResult(KeyVaultSecretReadStatus.Found, "credential"));
        var bybitService = new Mock<IBybitService>();
         bybitService.Setup(x => x.GetOrderHistoryAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), 50, It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>()))
            .ReturnsAsync([new BybitOrderData { OrderId = "order-1", OrderStatus = "Filled" }]);
         bybitService.Setup(x => x.GetExecutionHistoryAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
         bybitService.Setup(x => x.GetDepositHistoryAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), 50, It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>())).ReturnsAsync([]);
         bybitService.Setup(x => x.GetWithdrawalHistoryAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), 50, It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>())).ReturnsAsync([]);
         bybitService.Setup(x => x.GetInternalTransferHistoryAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), 50, It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>())).ReturnsAsync([]);
         bybitService.Setup(x => x.GetUniversalTransferHistoryAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), 50, It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>())).ReturnsAsync([]);
        var orderSyncService = new Mock<IBybitOrderSyncService>();
        orderSyncService
            .Setup(x => x.ProcessOrderAsync(
                It.IsAny<BybitOrderData>(),
                It.IsAny<Account>(),
                It.IsAny<int>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<IReadOnlyList<BybitExecutionData>?>(),
                false))
            .Returns((BybitOrderData _, Account _, int _, string _, CancellationToken token, IReadOnlyList<BybitExecutionData>? _, bool _) =>
            {
                cancellation.Cancel();
                return Task.FromCanceled<bool>(token);
            });
        var function = CreateFunction(bybitService.Object, orderSyncService.Object, keyVault.Object, context);
        var functionContext = new Mock<FunctionContext>();
        functionContext.SetupGet(x => x.CancellationToken).Returns(cancellation.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => function.Run(null!, functionContext.Object));
    }

    [Fact]
    public async Task Run_WhenBybitRateLimits_StopsTheRunWithoutCountingTowardAutoPause()
    {
        var options = new DbContextOptionsBuilder<DataContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var context = new DataContext(options);
        var first = new Account("First", 1, EAccountType.Exchange, "Bybit", "UID-001");
        var second = new Account("Second", 1, EAccountType.Exchange, "Bybit", "UID-002");
        var integration = new ExchangeIntegration(1, "Bybit");
        integration.MarkEnabled();
        context.AddRange(first, second, integration);
        await context.SaveChangesAsync();
        foreach (var account in new[] { first, second })
        {
            var status = new SyncStatus(1, account.Id, "Bybit");
            status.EnableForCredentials();
            context.SyncStatuses.Add(status);
        }
        await context.SaveChangesAsync();

        var keyVault = new Mock<IKeyVaultService>();
        keyVault.Setup(x => x.GetSecretReadResultAsync(It.IsAny<string>()))
            .ReturnsAsync(new KeyVaultSecretReadResult(KeyVaultSecretReadStatus.Found, "credential"));
        var bybitService = new Mock<IBybitService>();
        bybitService.Setup(x => x.GetOrderHistoryAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), It.IsAny<int?>(), It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>()))
            .ThrowsAsync(new BybitRateLimitException("/v5/order/history", 403, new Exception("forbidden")));
        var orderSyncService = new Mock<IBybitOrderSyncService>();
        var function = CreateFunction(bybitService.Object, orderSyncService.Object, keyVault.Object, context);
        var functionContext = new Mock<FunctionContext>();
        functionContext.SetupGet(x => x.CancellationToken).Returns(CancellationToken.None);

        await function.Run(null!, functionContext.Object);

        // The limit applies to the whole IP, so the run stops after the first account.
        bybitService.Verify(x => x.GetOrderHistoryAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), It.IsAny<int?>(), It.IsAny<long?>(), It.IsAny<CancellationToken>(), It.IsAny<long?>()), Times.Once);
        var stored = await context.ExchangeIntegrations.SingleAsync();
        stored.ConsecutiveTransportFailures.Should().Be(0);
        stored.Enabled.Should().BeTrue();
        stored.Status.Should().NotBe("Error");
        orderSyncService.Verify(x => x.MarkSyncStatusErrorAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Run_DoesNotKeepAccountHistoryLoadedAfterTheRun()
    {
        // Accounts are loaded one at a time and the tracker is cleared after each user, instead of loading every
        // account with every asset and transaction up front and keeping them for the whole run.
        var options = new DbContextOptionsBuilder<DataContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var context = new DataContext(options);
        var account = new Account("Bybit", 1, EAccountType.Exchange, "Bybit", "UID-001");
        var asset = new CryptoAsset("Bitcoin", "Bitcoin", "BTC", 1);
        account.AddCryptoAsset(asset);
        asset.AddHistoricalTransaction(new CryptoTransaction(1, 100, DateTimeOffset.UtcNow.AddDays(-1), "Bybit", ETransactionType.Buy, 0));
        var integration = new ExchangeIntegration(1, "Bybit");
        integration.MarkEnabled();
        context.AddRange(account, integration);
        await context.SaveChangesAsync();
        var status = new SyncStatus(1, account.Id, "Bybit");
        status.EnableForCredentials();
        context.SyncStatuses.Add(status);
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        var keyVault = new Mock<IKeyVaultService>();
        keyVault.Setup(x => x.GetSecretReadResultAsync(It.IsAny<string>()))
            .ReturnsAsync(new KeyVaultSecretReadResult(KeyVaultSecretReadStatus.Found, "credential"));
        var function = CreateFunction(new Mock<IBybitService>().Object, Mock.Of<IBybitOrderSyncService>(), keyVault.Object, context);
        var functionContext = new Mock<FunctionContext>();
        functionContext.SetupGet(x => x.CancellationToken).Returns(CancellationToken.None);

        await function.Run(null!, functionContext.Object);

        context.ChangeTracker.Entries<CryptoTransaction>().Should().BeEmpty();
        context.ChangeTracker.Entries<CryptoAsset>().Should().BeEmpty();
    }

    [Fact]
    public async Task Run_WhenAccountHasQueuedBackfillJob_ProcessesBackfillAndSkipsIncrementalSync()
    {
        var options = new DbContextOptionsBuilder<DataContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var context = new DataContext(options);

        var account = new Account("Bybit Spot", 1, EAccountType.Exchange, "Bybit", "UID-1");
        context.Accounts.Add(account);
        await context.SaveChangesAsync();

        var job = new ExchangeBackfillJob(
            1,
            account.Id,
            "Bybit",
            new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc));
        context.ExchangeBackfillJobs.Add(job);
        await context.SaveChangesAsync();

        var accountSync = new Mock<IBybitAccountSyncService>();
        accountSync.Setup(s => s.ProcessBackfillJobAsync(
                It.Is<Account>(a => a.Id == account.Id),
                It.Is<ExchangeBackfillJob>(j => j.Id == job.Id),
                It.IsAny<CancellationToken>(),
                It.IsAny<int?>()))
            .ReturnsAsync(BybitAccountSyncResult.Succeeded("In progress", windowsProcessed: 1));

        var function = new SyncBybitOrders(
            accountSync.Object,
            Mock.Of<IKeyVaultService>(),
            context,
            Mock.Of<ILogger<SyncBybitOrders>>(),
            EnabledConfiguration(),
            Mock.Of<IEmailService>());
        var functionContext = new Mock<FunctionContext>();
        functionContext.SetupGet(x => x.CancellationToken).Returns(CancellationToken.None);

        await function.Run(null!, functionContext.Object);

        accountSync.Verify(s => s.ProcessBackfillJobAsync(
            It.Is<Account>(a => a.Id == account.Id),
            It.Is<ExchangeBackfillJob>(j => j.Id == job.Id),
            It.IsAny<CancellationToken>(),
            4), Times.Once);
        accountSync.Verify(s => s.SyncAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Run_PhaseOrder_RunsIncrementalSyncBeforeBackfillJobs()
    {
        var options = new DbContextOptionsBuilder<DataContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var context = new DataContext(options);

        var user1Account = new Account("User1 Bybit", 1, EAccountType.Exchange, "Bybit", "UID-1");
        var user2Account = new Account("User2 Bybit", 2, EAccountType.Exchange, "Bybit", "UID-2");
        context.Accounts.AddRange(user1Account, user2Account);
        await context.SaveChangesAsync();

        var job = new ExchangeBackfillJob(
            1,
            user1Account.Id,
            "Bybit",
            new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc));
        context.ExchangeBackfillJobs.Add(job);
        await context.SaveChangesAsync();

        var callOrder = new List<string>();
        var accountSync = new Mock<IBybitAccountSyncService>();
        accountSync.Setup(s => s.SyncAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>()))
            .Callback<Account, CancellationToken>((acc, _) => callOrder.Add($"sync:{acc.Id}"))
            .ReturnsAsync(BybitAccountSyncResult.Succeeded("Synced"));
        accountSync.Setup(s => s.ProcessBackfillJobAsync(
                It.IsAny<Account>(),
                It.IsAny<ExchangeBackfillJob>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<int?>()))
            .Callback<Account, ExchangeBackfillJob, CancellationToken, int?>((acc, _, _, _) => callOrder.Add($"backfill:{acc.Id}"))
            .ReturnsAsync(BybitAccountSyncResult.Succeeded("In progress", windowsProcessed: 1));

        var function = new SyncBybitOrders(
            accountSync.Object,
            Mock.Of<IKeyVaultService>(),
            context,
            Mock.Of<ILogger<SyncBybitOrders>>(),
            EnabledConfiguration(),
            Mock.Of<IEmailService>());
        var functionContext = new Mock<FunctionContext>();
        functionContext.SetupGet(x => x.CancellationToken).Returns(CancellationToken.None);

        await function.Run(null!, functionContext.Object);

        callOrder.Should().Equal($"sync:{user2Account.Id}", $"backfill:{user1Account.Id}");
    }

    [Fact]
    public async Task Run_BackfillRoundRobin_RespectsGlobalBudgetAndRotatesByOldestUpdatedAt()
    {
        var options = new DbContextOptionsBuilder<DataContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var context = new DataContext(options);

        var acc1 = new Account("U1", 1, EAccountType.Exchange, "Bybit", "UID-1");
        var acc2 = new Account("U2", 2, EAccountType.Exchange, "Bybit", "UID-2");
        var acc3 = new Account("U3", 3, EAccountType.Exchange, "Bybit", "UID-3");
        context.Accounts.AddRange(acc1, acc2, acc3);
        await context.SaveChangesAsync();

        var baseTime = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        var job1 = new ExchangeBackfillJob(1, acc1.Id, "Bybit", baseTime.AddDays(-28), baseTime, baseTime);
        var job2 = new ExchangeBackfillJob(2, acc2.Id, "Bybit", baseTime.AddDays(-28), baseTime, baseTime.AddMinutes(1));
        var job3 = new ExchangeBackfillJob(3, acc3.Id, "Bybit", baseTime.AddDays(-28), baseTime, baseTime.AddMinutes(2));
        context.ExchangeBackfillJobs.AddRange(job1, job2, job3);
        await context.SaveChangesAsync();

        var processedSequence = new List<(int JobId, int? MaxWindows)>();
        var tickNow = baseTime.AddMinutes(10);
        var accountSync = new Mock<IBybitAccountSyncService>();
        accountSync.Setup(s => s.ProcessBackfillJobAsync(
                It.IsAny<Account>(),
                It.IsAny<ExchangeBackfillJob>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<int?>()))
            .Returns(async (Account _, ExchangeBackfillJob job, CancellationToken ct, int? maxWindows) =>
            {
                processedSequence.Add((job.Id, maxWindows));
                tickNow = tickNow.AddSeconds(1);
                job.MarkRunning(tickNow);
                await context.SaveChangesAsync(ct);
                return BybitAccountSyncResult.Succeeded("In progress", windowsProcessed: 1);
            });

        var function = new SyncBybitOrders(
            accountSync.Object,
            Mock.Of<IKeyVaultService>(),
            context,
            Mock.Of<ILogger<SyncBybitOrders>>(),
            EnabledConfiguration(),
            Mock.Of<IEmailService>(),
            Microsoft.Extensions.Options.Options.Create(new BybitSettings { BackfillWindowsPerCycle = 2 }));
        var functionContext = new Mock<FunctionContext>();
        functionContext.SetupGet(x => x.CancellationToken).Returns(CancellationToken.None);

        // Tick 1 (budget = 2): job1 and job2 run (1 window each); job3 waits.
        await function.Run(null!, functionContext.Object);
        processedSequence.Should().Equal((job1.Id, 1), (job2.Id, 1));

        // Tick 2 (budget = 2): job3 now has the oldest UpdatedAtUtc and runs first, followed by job1.
        processedSequence.Clear();
        await function.Run(null!, functionContext.Object);
        processedSequence.Should().Equal((job3.Id, 1), (job1.Id, 1));
    }

    [Fact]
    public async Task Run_WhenIncrementalSyncHitsRateLimit_SkipsBackfillPhase()
    {
        var options = new DbContextOptionsBuilder<DataContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var context = new DataContext(options);

        var acc1 = new Account("U1", 1, EAccountType.Exchange, "Bybit", "UID-1");
        var acc2 = new Account("U2", 2, EAccountType.Exchange, "Bybit", "UID-2");
        context.Accounts.AddRange(acc1, acc2);
        await context.SaveChangesAsync();

        var job = new ExchangeBackfillJob(2, acc2.Id, "Bybit", new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc));
        context.ExchangeBackfillJobs.Add(job);
        await context.SaveChangesAsync();

        var accountSync = new Mock<IBybitAccountSyncService>();
        accountSync.Setup(s => s.SyncAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(BybitAccountSyncResult.Failed("Rate limited", 429, BybitApiFailureKind.RateLimited));

        var function = new SyncBybitOrders(
            accountSync.Object,
            Mock.Of<IKeyVaultService>(),
            context,
            Mock.Of<ILogger<SyncBybitOrders>>(),
            EnabledConfiguration(),
            Mock.Of<IEmailService>());
        var functionContext = new Mock<FunctionContext>();
        functionContext.SetupGet(x => x.CancellationToken).Returns(CancellationToken.None);

        await function.Run(null!, functionContext.Object);

        accountSync.Verify(s => s.ProcessBackfillJobAsync(
            It.IsAny<Account>(),
            It.IsAny<ExchangeBackfillJob>(),
            It.IsAny<CancellationToken>(),
            It.IsAny<int?>()), Times.Never);
    }

    [Fact]
    public async Task Run_WhenIncrementalAccountFailsTransportAndBackfillSucceeds_PreservesTransportFailure()
    {
        var options = new DbContextOptionsBuilder<DataContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var context = new DataContext(options);

        var incrementalAccount = new Account("Main Bybit", 1, EAccountType.Exchange, "Bybit", "UID-1");
        var backfillAccount = new Account("Sub Bybit", 1, EAccountType.Exchange, "Bybit", "UID-2");
        var integration = new ExchangeIntegration(1, "Bybit");
        context.Accounts.AddRange(incrementalAccount, backfillAccount);
        context.ExchangeIntegrations.Add(integration);
        await context.SaveChangesAsync();

        var job = new ExchangeBackfillJob(
            1,
            backfillAccount.Id,
            "Bybit",
            new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc));
        context.ExchangeBackfillJobs.Add(job);
        await context.SaveChangesAsync();

        var accountSync = new Mock<IBybitAccountSyncService>();
        accountSync.Setup(s => s.SyncAsync(It.Is<Account>(a => a.Id == incrementalAccount.Id), It.IsAny<CancellationToken>()))
            .ReturnsAsync(BybitAccountSyncResult.Failed("Bybit unreachable", 503, BybitApiFailureKind.Transport, "transport", "GET /v5/order/history"));
        accountSync.Setup(s => s.ProcessBackfillJobAsync(
                It.Is<Account>(a => a.Id == backfillAccount.Id),
                It.Is<ExchangeBackfillJob>(j => j.Id == job.Id),
                It.IsAny<CancellationToken>(),
                It.IsAny<int?>()))
            .ReturnsAsync(BybitAccountSyncResult.Succeeded("In progress", windowsProcessed: 1));

        var function = new SyncBybitOrders(
            accountSync.Object,
            Mock.Of<IKeyVaultService>(),
            context,
            Mock.Of<ILogger<SyncBybitOrders>>(),
            EnabledConfiguration(),
            Mock.Of<IEmailService>());
        var functionContext = new Mock<FunctionContext>();
        functionContext.SetupGet(x => x.CancellationToken).Returns(CancellationToken.None);

        await function.Run(null!, functionContext.Object);

        var updatedIntegration = await context.ExchangeIntegrations.AsNoTracking().SingleAsync();
        updatedIntegration.ConsecutiveTransportFailures.Should().Be(1);
        updatedIntegration.LastErrorCode.Should().Be("transport");
    }

    [Fact]
    public void Run_IsScheduledEveryMinute()
    {
        var trigger = typeof(SyncBybitOrders).GetMethod(nameof(SyncBybitOrders.Run))!
            .GetParameters()[0]
            .GetCustomAttributes(typeof(TimerTriggerAttribute), false)
            .Cast<TimerTriggerAttribute>()
            .Single();

        trigger.Schedule.Should().Be("0 */1 * * * *");
    }

    private static IConfiguration EnabledConfiguration() => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["BybitSync:Enabled"] = "true" })
        .Build();

    private static SyncBybitOrders CreateFunction(
        IBybitService bybitService,
        IBybitOrderSyncService orderSyncService,
        IKeyVaultService keyVaultService,
        DataContext context,
        IEmailService? emailService = null)
    {
        // Every run also lists fills to catch late-filled limit orders; default to none.
        Mock.Get(bybitService).Setup(service => service.GetExecutionsAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<BybitRegion>(), It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        Mock.Get(bybitService).Setup(service => service.GetWalletBalanceAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<BybitRegion>(),
                It.IsAny<string>(),
                It.IsAny<string?>()))
            .ReturnsAsync(new BybitWalletBalanceResponse());

        return new(
            new BybitAccountSyncService(
                bybitService,
                orderSyncService,
                keyVaultService,
                 context,
                 Mock.Of<ICoinMarketCapService>(),
                 NullLogger<BybitAccountSyncService>.Instance),
            keyVaultService,
            context,
            Mock.Of<ILogger<SyncBybitOrders>>(),
            EnabledConfiguration(),
            emailService ?? Mock.Of<IEmailService>());
    }

    private static BybitAccountCoinBalanceResponse AccountCoinBalance(string accountType, string coin, string balance, string memberId = "") => new()
    {
        RetCode = 0,
        RetMsg = "success",
        Result = new BybitAccountCoinBalanceResult
        {
            AccountType = accountType,
            MemberId = memberId,
            Balance = new BybitAccountCoinBalance
            {
                Coin = coin,
                WalletBalance = balance,
                TransferBalance = balance
            }
        }
    };
}
