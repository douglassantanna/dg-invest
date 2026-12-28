using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using api.AzureKeyVault;
using api.Cryptos.Models;
using api.CoinMarketCap;
using api.Data;
using api.Exchanges.Bybit;
using api.Exchanges.Commands;
using api.Exchanges.Models;
using api.Exchanges.Services;
using api.Users.Models;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace unit_tests.IntegrationTests;

[Collection(ExchangeApiIntegrationCollection.Name)]
public class ExchangeControllerIntegrationTests
{
    private readonly ExchangeApiIntegrationFixture _fixture;

    public ExchangeControllerIntegrationTests(ExchangeApiIntegrationFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task BybitOrderSync_WithFilledBuy_ShouldPersistAndExposeTransaction()
    {
        var (userId, accountId) = await CreateExchangeSyncAccountAsync();
        _fixture.Factory.Bybit.OrderHistoryApiKey = $"integration-api-key-{userId}";
        _fixture.Factory.CoinMarketCap.CoinsBySymbol["XRP"] = new Coin(
            52,
            "XRP",
            "XRP",
            DateTime.UtcNow,
            new Quote(new USD(0, DateTime.UtcNow, 0)));
        _fixture.Factory.Bybit.WalletBalancesByAccountType["FUND"] = WalletBalance("FUND", ("USDT", "100"));
        _fixture.Factory.Bybit.OrderHistory.Add(new BybitOrderData
        {
            OrderId = "order-xrp-basic-buy-1",
            Symbol = "XRPUSDT",
            Side = "Buy",
            OrderStatus = "Filled",
            AvgPrice = "1.3153",
            CumExecQty = "3.80",
            CumExecFee = "0",
            CreatedTime = DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeMilliseconds().ToString()
        });

        try
        {
            using (var setupScope = _fixture.Factory.Services.CreateScope())
            {
                var setupContext = setupScope.ServiceProvider.GetRequiredService<DataContext>();
                (await setupContext.Accounts.SingleAsync(account => account.Id == accountId)).Enabled.Should().BeTrue();
                (await setupContext.ExchangeIntegrations.SingleAsync(integration => integration.UserId == userId)).Enabled.Should().BeTrue();
                (await setupContext.SyncStatuses.SingleAsync(status => status.AccountId == accountId)).IsEnabled.Should().BeTrue();
            }

            var initialOrderHistoryCallCount = _fixture.Factory.Bybit.OrderHistoryCallCount;
            await _fixture.RunBybitOrderSyncAsync();

            using (var verificationScope = _fixture.Factory.Services.CreateScope())
            {
                var verificationContext = verificationScope.ServiceProvider.GetRequiredService<DataContext>();
                _fixture.Factory.Bybit.OrderHistoryCallCount.Should().BeGreaterThan(initialOrderHistoryCallCount);
                var syncStatus = await verificationContext.SyncStatuses
                    .SingleAsync(status => status.AccountId == accountId && status.ExchangeName == "Bybit");
                syncStatus.LastErrorMessage.Should().BeNull();
                (await verificationContext.Database.GetAppliedMigrationsAsync())
                    .Should().Contain("20260919000000_RepairMissingExchangeOrderId");
                (await verificationContext.CryptoTransactions.CountAsync(transaction =>
                    transaction.ExchangeOrderId == "order-xrp-basic-buy-1")).Should().Be(1);
            }

            using var client = _fixture.Factory.CreateAuthenticatedClient(userId);
            var response = await client.GetAsync($"/api/Exchange/{accountId}/transactions");

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var responseBody = await response.Content.ReadAsStringAsync();
            responseBody.Should().Contain("XRP", "API response was {0}", responseBody);
            using var responseJson = JsonDocument.Parse(responseBody);
            var transactionJson = responseJson.RootElement
                .GetProperty("data")
                .EnumerateArray()
                .Single(transaction => transaction.GetProperty("asset").GetString() == "XRP");
            transactionJson.GetProperty("amount").GetDecimal().Should().Be(3.80m);
            transactionJson.GetProperty("price").GetDecimal().Should().Be(1.3153m);

            using var scope = _fixture.Factory.Services.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<DataContext>();
            var account = await context.Accounts.SingleAsync(candidate => candidate.Id == accountId);
            var cryptoTransaction = await context.CryptoTransactions
                .SingleAsync(transaction => transaction.ExchangeOrderId == "order-xrp-basic-buy-1");
            cryptoTransaction.Amount.Should().Be(3.80m);
            cryptoTransaction.Price.Should().Be(1.3153m);
            // Cash is reconciled to the fake Bybit wallet (100 USDT), not derived from the synced buy.
            account.Balance.Should().Be(100m);
            (await context.AccountTransactions.CountAsync(transaction =>
                EF.Property<int>(transaction, "AccountId") == accountId
                && transaction.ExchangeTransactionId == "order-xrp-basic-buy-1")).Should().Be(1);
        }
        finally
        {
            _fixture.Factory.Bybit.OrderHistory.Clear();
            _fixture.Factory.Bybit.OrderHistoryApiKey = null;
            _fixture.Factory.Bybit.WalletBalancesByAccountType.Clear();
            _fixture.Factory.CoinMarketCap.CoinsBySymbol.Clear();
        }
    }

    [Fact]
    public async Task BybitOrderSync_WithWalletOnlyFundAsset_ShouldCreateAssetFromCurrentBalance()
    {
        var (userId, accountId) = await CreateExchangeSyncAccountAsync();
        _fixture.Factory.CoinMarketCap.CoinsBySymbol["BTC"] = new Coin(
            1,
            "Bitcoin",
            "BTC",
            DateTime.UtcNow,
            new Quote(new USD(60_000, DateTime.UtcNow, 0)));
        _fixture.Factory.Bybit.WalletBalancesByAccountType["FUND"] = WalletBalance("FUND", ("BTC", "1"));
        _fixture.Factory.Bybit.WalletBalancesByAccountType["UNIFIED"] = WalletBalance("UNIFIED");

        try
        {
            await _fixture.RunBybitOrderSyncAsync();

            using var scope = _fixture.Factory.Services.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<DataContext>();
            var asset = await context.CryptoAssets
                .SingleAsync(candidate => EF.Property<int>(candidate, "AccountId") == accountId && candidate.Symbol == "BTC");

            asset.Balance.Should().Be(1m);
            asset.TotalInvested.Should().Be(0m);
        }
        finally
        {
            _fixture.Factory.Bybit.WalletBalancesByAccountType.Clear();
            _fixture.Factory.CoinMarketCap.CoinsBySymbol.Clear();
        }
    }

    [Fact]
    public async Task BybitOrderSync_WhenHistoryReplays_ShouldRecoverMissingOrderWithoutDuplicates()
    {
        var (userId, accountId) = await CreateExchangeSyncAccountAsync();
        _fixture.Factory.Bybit.OrderHistoryApiKey = $"integration-api-key-{userId}";
        _fixture.Factory.CoinMarketCap.CoinsBySymbol["XRP"] = new Coin(
            52,
            "XRP",
            "XRP",
            DateTime.UtcNow,
            new Quote(new USD(0, DateTime.UtcNow, 0)));
        _fixture.Factory.Bybit.WalletBalancesByAccountType["FUND"] = WalletBalance("FUND", ("USDT", "100"));
        var firstOrder = FilledOrder("order-xrp-replay-buy-1", "1.3153", "2026-09-17T14:32:01Z");
        var secondOrder = FilledOrder("order-xrp-replay-buy-2", "1.3140", "2026-09-17T14:33:28Z");
        _fixture.Factory.Bybit.OrderHistory.Add(secondOrder);

        try
        {
            await _fixture.RunBybitOrderSyncAsync();
            _fixture.Factory.Bybit.OrderHistory.Insert(0, firstOrder);

            await _fixture.RunBybitOrderSyncAsync();

            using var scope = _fixture.Factory.Services.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<DataContext>();
            (await context.CryptoTransactions.CountAsync(transaction =>
                transaction.ExchangeOrderId == firstOrder.OrderId
                || transaction.ExchangeOrderId == secondOrder.OrderId)).Should().Be(2);
            (await context.AccountTransactions.CountAsync(transaction =>
                EF.Property<int>(transaction, "AccountId") == accountId
                && (transaction.ExchangeTransactionId == firstOrder.OrderId
                    || transaction.ExchangeTransactionId == secondOrder.OrderId))).Should().Be(2);
            // Cash is reconciled to the fake Bybit wallet (100 USDT), not derived from the synced buy.
            (await context.Accounts.SingleAsync(account => account.Id == accountId)).Balance.Should().Be(100m);

            using var client = _fixture.Factory.CreateAuthenticatedClient(userId);
            var response = await client.GetAsync($"/api/Exchange/{accountId}/transactions");
            var responseBody = await response.Content.ReadAsStringAsync();
            responseBody.Should().Contain("1.3153");
            responseBody.Should().Contain("1.314");
        }
        finally
        {
            _fixture.Factory.Bybit.OrderHistory.Clear();
            _fixture.Factory.Bybit.OrderHistoryApiKey = null;
            _fixture.Factory.Bybit.WalletBalancesByAccountType.Clear();
            _fixture.Factory.CoinMarketCap.CoinsBySymbol.Clear();
        }
    }

    [Fact]
    public async Task BybitOrderSync_WhenOrderCannotBeImported_ShouldSkipItAdvanceCheckpointAndWarn()
    {
        var (userId, accountId) = await CreateExchangeSyncAccountAsync();
        _fixture.Factory.Bybit.OrderHistoryApiKey = $"integration-api-key-{userId}";
        _fixture.Factory.CoinMarketCap.CoinsBySymbol["XRP"] = new Coin(
            52,
            "XRP",
            "XRP",
            DateTime.UtcNow,
            new Quote(new USD(0, DateTime.UtcNow, 0)));
        // An unparseable price can never be imported. It is skipped (logged as Failed) instead of blocking the
        // account forever: the checkpoint advances and the sync status carries a warning.
        _fixture.Factory.Bybit.OrderHistory.Add(FilledOrder(
            "order-xrp-failure-1",
            "not-a-price",
            "2026-09-17T14:34:01Z"));

        try
        {
            await _fixture.RunBybitOrderSyncAsync();

            using var scope = _fixture.Factory.Services.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<DataContext>();
            var syncStatus = await context.SyncStatuses.SingleAsync(status => status.AccountId == accountId && status.ExchangeName == "Bybit");
            syncStatus.LastSyncAt.Should().NotBeNull();
            syncStatus.Status.Should().Be("Connected");
            syncStatus.LastErrorMessage.Should().StartWith("1 Bybit item(s) could not be imported");
            (await context.CryptoTransactions.CountAsync(transaction =>
                transaction.ExchangeOrderId == "order-xrp-failure-1")).Should().Be(0);
        }
        finally
        {
            _fixture.Factory.Bybit.OrderHistory.Clear();
            _fixture.Factory.Bybit.ExecutionsByOrderId.Clear();
            _fixture.Factory.Bybit.OrderHistoryApiKey = null;
            _fixture.Factory.Bybit.WalletBalancesByAccountType.Clear();
            _fixture.Factory.CoinMarketCap.CoinsBySymbol.Clear();
        }
    }

    [Fact]
    public async Task BybitOrderSync_WithExecutionFee_ShouldPersistFeeAndQuoteValue()
    {
        var (userId, accountId) = await CreateExchangeSyncAccountAsync();
        _fixture.Factory.Bybit.OrderHistoryApiKey = $"integration-api-key-{userId}";
        _fixture.Factory.CoinMarketCap.CoinsBySymbol["XRP"] = new Coin(
            52,
            "XRP",
            "XRP",
            DateTime.UtcNow,
            new Quote(new USD(0, DateTime.UtcNow, 0)));
        _fixture.Factory.Bybit.WalletBalancesByAccountType["FUND"] = WalletBalance("FUND", ("USDT", "100"));
        var order = FilledOrder("order-xrp-fee-1", "1.3153", "2026-09-17T14:35:01Z");
        _fixture.Factory.Bybit.OrderHistory.Add(order);
        _fixture.Factory.Bybit.ExecutionsByOrderId[order.OrderId] =
        [
            new BybitExecutionData
            {
                OrderId = order.OrderId,
                ExecId = "execution-xrp-fee-1",
                ExecFee = "0.01",
                FeeCurrency = "USDT"
            }
        ];

        try
        {
            await _fixture.RunBybitOrderSyncAsync();

            using var scope = _fixture.Factory.Services.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<DataContext>();
            var account = await context.Accounts.SingleAsync(candidate => candidate.Id == accountId);
            var cryptoTransaction = await context.CryptoTransactions
                .SingleAsync(transaction => transaction.ExchangeOrderId == order.OrderId);
            var accountTransaction = await context.AccountTransactions
                .SingleAsync(transaction => EF.Property<int>(transaction, "AccountId") == accountId
                    && transaction.ExchangeTransactionId == order.OrderId);

            cryptoTransaction.Fee.Should().Be(0.01m);
            cryptoTransaction.FeeCurrency.Should().Be("USDT");
            cryptoTransaction.FeeQuoteValue.Should().Be(0.01m);
            cryptoTransaction.ExchangeExecutionId.Should().Be("execution-xrp-fee-1");
            accountTransaction.FeeQuoteValue.Should().Be(0.01m);
            // Cash is reconciled to the fake Bybit wallet (100 USDT), not derived from the synced buy.
            account.Balance.Should().Be(100m);
        }
        finally
        {
            _fixture.Factory.Bybit.OrderHistory.Clear();
            _fixture.Factory.Bybit.ExecutionsByOrderId.Clear();
            _fixture.Factory.Bybit.OrderHistoryApiKey = null;
            _fixture.Factory.Bybit.WalletBalancesByAccountType.Clear();
            _fixture.Factory.CoinMarketCap.CoinsBySymbol.Clear();
        }
    }

    [Fact]
    public async Task BybitOrderSync_ShouldRequestFiveMinuteOverlapAndAdvanceCheckpoint()
    {
        var (userId, accountId) = await CreateExchangeSyncAccountAsync();
        _fixture.Factory.Bybit.OrderHistoryApiKey = $"integration-api-key-{userId}";
        _fixture.Factory.CoinMarketCap.CoinsBySymbol["XRP"] = new Coin(
            52,
            "XRP",
            "XRP",
            DateTime.UtcNow,
            new Quote(new USD(0, DateTime.UtcNow, 0)));
        _fixture.Factory.Bybit.WalletBalancesByAccountType["FUND"] = WalletBalance("FUND", ("USDT", "100"));
        var order = FilledOrder("order-xrp-overlap-1", "1.3153", "2026-09-19T21:00:01Z");
        _fixture.Factory.Bybit.OrderHistory.Add(order);

        DateTime previousSyncAt;
        using (var setupScope = _fixture.Factory.Services.CreateScope())
        {
            var setupContext = setupScope.ServiceProvider.GetRequiredService<DataContext>();
            var status = await setupContext.SyncStatuses.SingleAsync(candidate => candidate.AccountId == accountId);
            status.MarkConnected("previous-order");
            previousSyncAt = status.LastSyncAt!.Value;
            await setupContext.SaveChangesAsync();
        }

        try
        {
            await _fixture.RunBybitOrderSyncAsync();

            var expectedStartTime = new DateTimeOffset(previousSyncAt.AddMinutes(-5), TimeSpan.Zero).ToUnixTimeMilliseconds();
            _fixture.Factory.Bybit.LastOrderHistoryStartTime.Should().BeInRange(expectedStartTime - 1000, expectedStartTime + 1000);

            using var scope = _fixture.Factory.Services.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<DataContext>();
            var status = await context.SyncStatuses.SingleAsync(candidate => candidate.AccountId == accountId);
            status.LastOrderId.Should().Be(order.OrderId);
            status.LastSyncAt.Should().BeAfter(previousSyncAt);
            (await context.CryptoTransactions.CountAsync(transaction =>
                transaction.ExchangeOrderId == order.OrderId)).Should().Be(1);
        }
        finally
        {
            _fixture.Factory.Bybit.OrderHistory.Clear();
            _fixture.Factory.Bybit.ExecutionsByOrderId.Clear();
            _fixture.Factory.Bybit.OrderHistoryApiKey = null;
            _fixture.Factory.Bybit.WalletBalancesByAccountType.Clear();
            _fixture.Factory.CoinMarketCap.CoinsBySymbol.Clear();
        }
    }

    [Fact]
    public async Task BybitOrderSync_WhenBybitRejectsHistory_ShouldMarkErrorWithoutAdvancingCheckpoint()
    {
        var (userId, accountId) = await CreateExchangeSyncAccountAsync();
        _fixture.Factory.Bybit.OrderHistoryApiKey = $"integration-api-key-{userId}";
        _fixture.Factory.Bybit.OrderHistoryError = new BybitApiException(10003, "API key is invalid");

        try
        {
            await _fixture.RunBybitOrderSyncAsync();

            using var scope = _fixture.Factory.Services.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<DataContext>();
            var status = await context.SyncStatuses.SingleAsync(candidate => candidate.AccountId == accountId);
            status.Status.Should().Be("Error");
            status.ErrorCount.Should().Be(1);
            status.LastErrorMessage.Should().Contain("[Bybit 10003]");
            status.LastSyncAt.Should().BeNull();
        }
        finally
        {
            _fixture.Factory.Bybit.OrderHistoryError = null;
            _fixture.Factory.Bybit.OrderHistory.Clear();
            _fixture.Factory.Bybit.ExecutionsByOrderId.Clear();
            _fixture.Factory.Bybit.OrderHistoryApiKey = null;
            _fixture.Factory.Bybit.WalletBalancesByAccountType.Clear();
            _fixture.Factory.CoinMarketCap.CoinsBySymbol.Clear();
        }
    }

    [Fact]
    public async Task BybitManualSync_ShouldRunAccountSyncAndReturnSuccess()
    {
        var (userId, accountId) = await CreateExchangeSyncAccountAsync();
        _fixture.Factory.Bybit.OrderHistoryApiKey = $"integration-api-key-{userId}";
        _fixture.Factory.CoinMarketCap.CoinsBySymbol["XRP"] = new Coin(
            52,
            "XRP",
            "XRP",
            DateTime.UtcNow,
            new Quote(new USD(0, DateTime.UtcNow, 0)));
        _fixture.Factory.Bybit.WalletBalancesByAccountType["FUND"] = WalletBalance("FUND", ("USDT", "100"));
        _fixture.Factory.Bybit.OrderHistory.Add(FilledOrder(
            "order-xrp-manual-sync-1",
            "1.3153",
            "2026-09-19T21:10:01Z"));

        try
        {
            using var client = _fixture.Factory.CreateAuthenticatedClient(userId);
            var response = await client.PostAsync($"/api/Exchange/bybit/sync/{accountId}", null);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            (await response.Content.ReadAsStringAsync()).Should().Contain("synchronized");

            using var scope = _fixture.Factory.Services.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<DataContext>();
            (await context.CryptoTransactions.CountAsync(transaction =>
                transaction.ExchangeOrderId == "order-xrp-manual-sync-1")).Should().Be(1);
        }
        finally
        {
            _fixture.Factory.Bybit.OrderHistory.Clear();
            _fixture.Factory.Bybit.ExecutionsByOrderId.Clear();
            _fixture.Factory.Bybit.OrderHistoryApiKey = null;
            _fixture.Factory.Bybit.WalletBalancesByAccountType.Clear();
            _fixture.Factory.CoinMarketCap.CoinsBySymbol.Clear();
        }
    }

    [Fact]
    public async Task BybitManualSync_WhenAccountDoesNotExist_ShouldReturnNotFound()
    {
        var (userId, _) = await _fixture.CreateUserAsync();
        using var client = _fixture.Factory.CreateAuthenticatedClient(userId);

        var response = await client.PostAsync("/api/Exchange/bybit/sync/999999", null);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await response.Content.ReadAsStringAsync()).Should().Contain("Bybit exchange account not found");
    }

    [Fact]
    public async Task BybitManualSync_WhenAccountIsDisabled_ShouldReturnNotFoundWithoutCallingBybit()
    {
        var (userId, accountId) = await CreateExchangeSyncAccountAsync();
        using (var scope = _fixture.Factory.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<DataContext>();
            var account = await context.Accounts.SingleAsync(candidate => candidate.Id == accountId);
            account.Disable();
            await context.SaveChangesAsync();
        }

        var initialOrderHistoryCallCount = _fixture.Factory.Bybit.OrderHistoryCallCount;
        using var client = _fixture.Factory.CreateAuthenticatedClient(userId);
        var response = await client.PostAsync($"/api/Exchange/bybit/sync/{accountId}", null);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        _fixture.Factory.Bybit.OrderHistoryCallCount.Should().Be(initialOrderHistoryCallCount);
    }

    [Fact]
    public async Task ExchangeAccounts_WhenSyncStatusIsMissing_ShouldReturnAccountExchangeName()
    {
        var (userId, _) = await _fixture.CreateUserAsync();
        using (var scope = _fixture.Factory.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<DataContext>();
            context.Accounts.Add(new Account("Unconfigured Bybit", userId, EAccountType.Exchange, "Bybit", "unconfigured-uid"));
            await context.SaveChangesAsync();
        }

        using var client = _fixture.Factory.CreateAuthenticatedClient(userId);
        var response = await client.GetAsync("/api/Exchange/accounts");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Contain("\"exchangeName\":\"Bybit\"");
    }

    [Fact]
    public async Task AccountSelectorOptions_IncludesAllNonDeletedAccountsWithHealthAndPersistedSelection()
    {
        var (userId, manualAccountId) = await _fixture.CreateUserAsync();
        int connectedAccountId;
        int pausedAccountId;
        int errorAccountId;
        int unconfiguredAccountId;
        int disconnectedAccountId;
        int disabledIntegrationAccountId;
        int awaitingFirstSyncAccountId;
        int withoutKeyAccountId;
        using (var scope = _fixture.Factory.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<DataContext>();
            var bybitIntegration = new ExchangeIntegration(userId, "Bybit");
            bybitIntegration.MarkConfigured();
            bybitIntegration.MarkEnabled();
            // A sync cycle has succeeded, as in STAGE: the integration is Healthy.
            bybitIntegration.MarkSyncCycleSucceeded(DateTime.UtcNow);
            var disabledGeminiIntegration = new ExchangeIntegration(userId, "Gemini");
            disabledGeminiIntegration.MarkConfigured();
            disabledGeminiIntegration.MarkDisabled();

            var connected = new Account("Bybit active", userId, EAccountType.Exchange, "Bybit", "active-uid");
            var paused = new Account("Bybit paused", userId, EAccountType.Exchange, "Bybit", "paused-uid");
            var needsAttention = new Account("Bybit needs attention", userId, EAccountType.Exchange, "Bybit", "error-uid");
            var unconfigured = new Account("Kraken setup", userId, EAccountType.Exchange, "Kraken", "kraken-uid");
            var disconnected = new Account("Bybit disconnected", userId, EAccountType.Exchange, "Bybit", "disconnected-uid");
            var disabledIntegrationAccount = new Account("Gemini disabled", userId, EAccountType.Exchange, "Gemini", "disabled-uid");
            var awaitingFirstSync = new Account("Bybit awaiting first sync", userId, EAccountType.Exchange, "Bybit", "first-sync-uid");
            var withoutKey = new Account("Bybit without key", userId, EAccountType.Exchange, "Bybit", "no-key-uid");
            disconnected.Disable();
            context.AddRange(bybitIntegration, disabledGeminiIntegration, connected, paused, needsAttention, unconfigured, disconnected, disabledIntegrationAccount, awaitingFirstSync, withoutKey);
            await context.SaveChangesAsync();
            connectedAccountId = connected.Id;
            pausedAccountId = paused.Id;
            errorAccountId = needsAttention.Id;
            unconfiguredAccountId = unconfigured.Id;
            disconnectedAccountId = disconnected.Id;
            disabledIntegrationAccountId = disabledIntegrationAccount.Id;
            awaitingFirstSyncAccountId = awaitingFirstSync.Id;
            withoutKeyAccountId = withoutKey.Id;

            var connectedStatus = new SyncStatus(userId, connected.Id, "Bybit");
            connectedStatus.EnableForCredentials();
            connectedStatus.MarkConnected("latest-order");
            var pausedStatus = new SyncStatus(userId, paused.Id, "Bybit");
            pausedStatus.EnableForCredentials();
            pausedStatus.Disable();
            var errorStatus = new SyncStatus(userId, needsAttention.Id, "Bybit");
            errorStatus.EnableForCredentials();
            errorStatus.MarkError("Temporary connection error");
            var firstSyncStatus = new SyncStatus(userId, awaitingFirstSync.Id, "Bybit");
            firstSyncStatus.EnableForCredentials();
            // Discovered sub-account whose key was never saved: the sync marks it NotConfigured.
            var withoutKeyStatus = new SyncStatus(userId, withoutKey.Id, "Bybit");
            withoutKeyStatus.MarkNotConfigured();
            context.SyncStatuses.AddRange(connectedStatus, pausedStatus, errorStatus, firstSyncStatus, withoutKeyStatus);
            await context.SaveChangesAsync();
        }

        using var client = _fixture.Factory.CreateAuthenticatedClient(userId);
        var response = await client.GetAsync("/api/Account/selector-options");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var accounts = document.RootElement.EnumerateArray()
            .ToDictionary(account => account.GetProperty("accountId").GetInt32());
        accounts[manualAccountId].GetProperty("accountType").GetString().Should().Be("Manual");
        accounts[connectedAccountId].GetProperty("accountType").GetString().Should().Be("Exchange");
        accounts[connectedAccountId].GetProperty("exchangeName").GetString().Should().Be("Bybit");
        accounts[connectedAccountId].GetProperty("healthStatus").GetString().Should().Be("Connected");
        accounts[pausedAccountId].GetProperty("healthStatus").GetString().Should().Be("Paused");
        accounts[errorAccountId].GetProperty("healthStatus").GetString().Should().Be("NeedsAttention");
        accounts[errorAccountId].GetProperty("lastErrorMessage").GetString().Should().Be("Temporary connection error");
        accounts[unconfiguredAccountId].GetProperty("exchangeName").GetString().Should().Be("Kraken");
        accounts[unconfiguredAccountId].GetProperty("healthStatus").GetString().Should().Be("NotConfigured");
        accounts.Should().ContainKey(disconnectedAccountId);
        accounts[disconnectedAccountId].GetProperty("accountName").GetString().Should().Be("Bybit disconnected");
        accounts[disabledIntegrationAccountId].GetProperty("healthStatus").GetString().Should().Be("Paused");
        accounts[awaitingFirstSyncAccountId].GetProperty("healthStatus").GetString().Should().Be("Disconnected");
        // A healthy integration must not make an account without a key look connected.
        accounts[withoutKeyAccountId].GetProperty("healthStatus").GetString().Should().Be("NotConfigured");

        var selectExchangeAccount = await client.PostAsJsonAsync("/api/Account/select-account", new { accountId = connectedAccountId });
        selectExchangeAccount.StatusCode.Should().Be(HttpStatusCode.OK);
        var selectedOptionsResponse = await client.GetAsync("/api/Account/selector-options");
        using var selectedOptionsDocument = JsonDocument.Parse(await selectedOptionsResponse.Content.ReadAsStringAsync());
        var selectedOption = selectedOptionsDocument.RootElement.EnumerateArray()
            .Single(account => account.GetProperty("accountId").GetInt32() == connectedAccountId);
        selectedOption.GetProperty("isSelected").GetBoolean().Should().BeTrue();
        using var selectedScope = _fixture.Factory.Services.CreateScope();
        (await selectedScope.ServiceProvider.GetRequiredService<DataContext>().Accounts
            .SingleAsync(account => account.Id == connectedAccountId)).IsSelected.Should().BeTrue();
    }

    [Fact]
    public async Task CreateAccount_WithNameProperty_ShouldPersistManualAccount()
    {
        var (userId, _) = await _fixture.CreateUserAsync();
        using var client = _fixture.Factory.CreateAuthenticatedClient(userId);

        var response = await client.PostAsJsonAsync("/api/Account/create", new { name = "Name contract portfolio" });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var scope = _fixture.Factory.Services.CreateScope();
        var account = await scope.ServiceProvider.GetRequiredService<DataContext>().Accounts.SingleAsync(
            candidate => candidate.UserId == userId && candidate.Name == "Name contract portfolio");
        account.AccountType.Should().Be(EAccountType.Manual);
        account.Exchange.Should().BeNull();
        account.ExternalId.Should().BeNull();
    }

    [Fact]
    public async Task CreateAccount_WhenNameMatchesAnExchangeAccount_ShouldReturnConflictDetails()
    {
        var (userId, _) = await _fixture.CreateUserAsync();
        using (var scope = _fixture.Factory.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<DataContext>();
            context.Accounts.Add(new Account("Shared account", userId, EAccountType.Exchange, "Bybit", "shared-uid"));
            await context.SaveChangesAsync();
        }

        using var client = _fixture.Factory.CreateAuthenticatedClient(userId);
        var response = await client.PostAsJsonAsync("/api/Account/create", new { name = "shared account" });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("isSuccess").GetBoolean().Should().BeFalse();
        document.RootElement.GetProperty("message").GetString().Should().Contain("already exists");
    }

    [Fact]
    public async Task CreateAccount_WithoutNameOrLegacyAlias_ShouldRejectRequest()
    {
        var (userId, _) = await _fixture.CreateUserAsync();
        using var client = _fixture.Factory.CreateAuthenticatedClient(userId);

        var response = await client.PostAsJsonAsync("/api/Account/create", new { });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("Account name is required");
    }

    [Fact]
    public async Task AccountAndBybitEndpoints_CompleteManagedSubaccountFlow()
    {
        var (userId, mainAccountId) = await _fixture.CreateUserAsync();
        using var client = _fixture.Factory.CreateAuthenticatedClient(userId);

        var createManual = await client.PostAsJsonAsync("/api/Account/create", new { subaccountTag = "Manual portfolio" });
        createManual.StatusCode.Should().Be(HttpStatusCode.OK);

        var accounts = await client.GetAsync("/api/Account");
        accounts.StatusCode.Should().Be(HttpStatusCode.OK);
        (await accounts.Content.ReadAsStringAsync()).Should().Contain("Manual portfolio");

        var saveIntegrationCredentials = await client.PostAsJsonAsync("/api/Exchange/bybit/integration-credentials", new
        {
            apiKey = "integration-api-key",
            apiSecret = "integration-api-secret",
        });
        saveIntegrationCredentials.StatusCode.Should().Be(HttpStatusCode.OK);
        (await saveIntegrationCredentials.Content.ReadAsStringAsync()).Should().NotContain("integration-api-secret");

        await AssertIntegrationCredentialsAsync(userId);

        var syncAccounts = await client.PostAsync("/api/Exchange/bybit/sync-accounts", null);
        syncAccounts.StatusCode.Should().Be(HttpStatusCode.OK);

        var exchangeAccountId = await GetAccountIdAsync(userId, "Integration subaccount", EAccountType.Exchange);
        var saveSubaccountCredentials = await client.PostAsJsonAsync("/api/Exchange/bybit/credentials", new
        {
            accountId = exchangeAccountId,
            apiKey = "sub-api-key",
            apiSecret = "sub-api-secret",
        });
        saveSubaccountCredentials.StatusCode.Should().Be(HttpStatusCode.OK);

        (await client.GetAsync("/api/Exchange/bybit/sub-members")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/api/Exchange/bybit/connection-groups")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/api/Exchange/bybit/credentials-status")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/api/Exchange/bybit/sync-status")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync($"/api/Exchange/accounts")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync($"/api/Exchange/{exchangeAccountId}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync($"/api/Exchange/{exchangeAccountId}/transactions")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync($"/api/Exchange/bybit/sync-logs/{exchangeAccountId}")).StatusCode.Should().Be(HttpStatusCode.OK);

        var testConnection = await client.PostAsync($"/api/Exchange/bybit/test-connection/{exchangeAccountId}", null);
        testConnection.StatusCode.Should().Be(HttpStatusCode.OK);
        var toggle = await client.PostAsync($"/api/Exchange/bybit/toggle/{exchangeAccountId}", null);
        toggle.StatusCode.Should().Be(HttpStatusCode.OK);

        var delete = await client.DeleteAsync($"/api/Exchange/bybit/credentials/{exchangeAccountId}");
        delete.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task BybitDiscovery_ShouldPopulateMainFundingAndSubaccountUnifiedCashBalances()
    {
        var originalSubAccounts = _fixture.Factory.Bybit.SubAccounts.ToList();
        try
        {
            _fixture.Factory.Bybit.SubAccounts.Clear();
            _fixture.Factory.Bybit.SubAccounts.Add(new BybitSubMember { Uid = "sub-uid-1", Username = "Sub", Remark = "Trading subaccount" });
            _fixture.Factory.Bybit.WalletBalancesByAccountType.Clear();
            _fixture.Factory.Bybit.WalletBalancesByAccountType["FUND"] = WalletBalance("FUND", ("USDT", "3000"), ("USDC", "2000"), ("BTC", "1"));
            _fixture.Factory.Bybit.WalletBalancesByAccountType["UNIFIED"] = WalletBalance("UNIFIED", ("USDT", "6000"), ("USDC", "4000"), ("ETH", "2"));

            var (userId, mainAccountId) = await _fixture.CreateUserAsync();
            using var client = _fixture.Factory.CreateAuthenticatedClient(userId);

            (await client.PostAsJsonAsync("/api/Exchange/bybit/integration-credentials", new { apiKey = "integration-api-key", apiSecret = "integration-api-secret" }))
                .StatusCode.Should().Be(HttpStatusCode.OK);
            var syncAccounts = await client.PostAsync("/api/Exchange/bybit/sync-accounts", null);

            syncAccounts.StatusCode.Should().Be(HttpStatusCode.OK);
            using var scope = _fixture.Factory.Services.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<DataContext>();
            var main = await context.Accounts.SingleAsync(account => account.Id == mainAccountId);
            var sub = await context.Accounts.SingleAsync(account => account.UserId == userId && account.ExternalId == "sub-uid-1");
            main.Balance.Should().Be(15000m);
            sub.Balance.Should().Be(15000m);

            var accountIds = new[] { mainAccountId, sub.Id };
            var openingTransactions = await context.AccountTransactions
                .Where(transaction => accountIds.Contains(EF.Property<int>(transaction, "AccountId"))
                    && transaction.ExchangeTransactionId != null
                    && transaction.ExchangeTransactionId.StartsWith("bybit-opening-balance-"))
                .ToListAsync();
            openingTransactions.Should().HaveCount(2);
            openingTransactions.Should().Contain(transaction => transaction.Amount == 15000m && transaction.TransactionType == EAccountTransactionType.DepositFiat);
            openingTransactions.Should().Contain(transaction => transaction.Amount == 15000m && transaction.TransactionType == EAccountTransactionType.DepositFiat);
        }
        finally
        {
            _fixture.Factory.Bybit.SubAccounts.Clear();
            _fixture.Factory.Bybit.SubAccounts.AddRange(originalSubAccounts);
            _fixture.Factory.Bybit.WalletBalancesByAccountType.Clear();
        }
    }

    [Fact]
    public async Task DisconnectBybitIntegration_DisablesIntegrationAndSyncWithoutDeletingAccounts()
    {
        var (userId, _) = await _fixture.CreateUserAsync();
        using var client = _fixture.Factory.CreateAuthenticatedClient(userId);
        (await client.PostAsJsonAsync("/api/Exchange/bybit/integration-credentials", new { apiKey = "integration-api-key", apiSecret = "integration-api-secret" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var firstSync = await client.PostAsync("/api/Exchange/bybit/sync-accounts", null);
        firstSync.StatusCode.Should().Be(HttpStatusCode.OK);
        (await firstSync.Content.ReadAsStringAsync()).Should().Contain("0 matched, 1 created");
        var secondSync = await client.PostAsync("/api/Exchange/bybit/sync-accounts", null);
        secondSync.StatusCode.Should().Be(HttpStatusCode.OK);
        (await secondSync.Content.ReadAsStringAsync()).Should().Contain("1 matched, 0 created");
        var accountId = await GetAccountIdAsync(userId, "Integration subaccount", EAccountType.Exchange);
        var saveAccountCredentials = await client.PostAsJsonAsync("/api/Exchange/bybit/credentials", new
        {
            accountId,
            apiKey = "account-api-key",
            apiSecret = "account-api-secret",
        });
        saveAccountCredentials.StatusCode.Should().Be(HttpStatusCode.OK);
        (await saveAccountCredentials.Content.ReadAsStringAsync()).Should().NotContain("account-api-secret");

        var disconnect = await client.PostAsync("/api/Exchange/bybit/disconnect", null);
        var repeatDisconnect = await client.PostAsync("/api/Exchange/bybit/disconnect", null);

        disconnect.StatusCode.Should().Be(HttpStatusCode.OK);
        repeatDisconnect.StatusCode.Should().Be(HttpStatusCode.OK);
        using var scope = _fixture.Factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<DataContext>();
        var integration = await context.ExchangeIntegrations.SingleAsync(candidate => candidate.UserId == userId && candidate.Exchange == "Bybit");
        integration.Enabled.Should().BeFalse();
        integration.Status.Should().Be("Disconnected");
        var account = await context.Accounts.SingleAsync(candidate => candidate.Id == accountId);
        account.IsDeleted.Should().BeFalse();
        account.Enabled.Should().BeFalse();
        var status = await context.SyncStatuses.SingleAsync(candidate => candidate.UserId == userId && candidate.AccountId == accountId && candidate.ExchangeName == "Bybit");
        status.IsEnabled.Should().BeFalse();
        status.Status.Should().Be("Disconnected");
        var connectionGroupsAfterDisconnect = await client.GetAsync("/api/Exchange/bybit/connection-groups");
        connectionGroupsAfterDisconnect.StatusCode.Should().Be(HttpStatusCode.OK);
        var connectionGroupsPayload = await connectionGroupsAfterDisconnect.Content.ReadAsStringAsync();
        connectionGroupsPayload.Should().Contain("\"subaccountCount\":0");
        connectionGroupsPayload.Should().Contain("\"subaccounts\":[]");
        connectionGroupsPayload.Should().NotContain("Integration subaccount");
        (await _fixture.Factory.KeyVault.GetSecretAsync(BybitCredentialKeys.LegacyIntegrationKey(userId, "api-key"))).Should().Be(string.Empty);
    }

    [Fact]
    public async Task BybitReconnect_WithSameMasterUid_ReEnablesMasterOnlyAfterSuccessfulDiscovery()
    {
        var (userId, _) = await _fixture.CreateUserAsync();
        using var client = _fixture.Factory.CreateAuthenticatedClient(userId);
        var firstSave = await client.PostAsJsonAsync("/api/Exchange/bybit/integration-credentials", new
        {
            apiKey = "first-master-key",
            apiSecret = "first-master-secret",
            masterUid = "900001",
        });
        firstSave.StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsync("/api/Exchange/bybit/sync-accounts", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        var masterAccountId = await GetAccountIdAsync(userId, "Bybit master account", EAccountType.Exchange);

        (await client.PostAsync("/api/Exchange/bybit/disconnect", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        using (var scope = _fixture.Factory.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<DataContext>();
            (await context.Accounts.SingleAsync(account => account.Id == masterAccountId)).Enabled.Should().BeFalse();
        }

        var reconnect = await client.PostAsJsonAsync("/api/Exchange/bybit/integration-credentials", new
        {
            apiKey = "reconnected-master-key",
            apiSecret = "reconnected-master-secret",
            masterUid = "900001",
        });
        reconnect.StatusCode.Should().Be(HttpStatusCode.OK);

        _fixture.Factory.Bybit.SubAccountsError = new BybitApiException(10003, "API key is invalid");
        try
        {
            var rejectedDiscovery = await client.PostAsync("/api/Exchange/bybit/sync-accounts", null);
            rejectedDiscovery.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            using (var scope = _fixture.Factory.Services.CreateScope())
            {
                var context = scope.ServiceProvider.GetRequiredService<DataContext>();
                (await context.Accounts.SingleAsync(account => account.Id == masterAccountId)).Enabled.Should().BeFalse();
            }
        }
        finally
        {
            _fixture.Factory.Bybit.SubAccountsError = null;
        }

        var successfulDiscovery = await client.PostAsync("/api/Exchange/bybit/sync-accounts", null);
        successfulDiscovery.StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsync("/api/Exchange/bybit/sync-accounts", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        using (var scope = _fixture.Factory.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<DataContext>();
            var masterAccount = await context.Accounts.SingleAsync(account => account.Id == masterAccountId);
            masterAccount.Enabled.Should().BeTrue();
            masterAccount.IsDeleted.Should().BeFalse();
            (await context.Accounts.CountAsync(account => account.UserId == userId
                && account.Exchange == "Bybit"
                && account.ExternalId == "900001")).Should().Be(1);
        }

        (await client.GetAsync("/api/Exchange/accounts")).StatusCode.Should().Be(HttpStatusCode.OK);
        var groups = await client.GetAsync("/api/Exchange/bybit/connection-groups");
        (await groups.Content.ReadAsStringAsync()).Should().Contain("Bybit master account");

        (await client.PostAsync("/api/Exchange/bybit/disconnect", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        var differentMasterReconnect = await client.PostAsJsonAsync("/api/Exchange/bybit/integration-credentials", new
        {
            apiKey = "different-master-key",
            apiSecret = "different-master-secret",
            masterUid = "900002",
        });
        differentMasterReconnect.StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsync("/api/Exchange/bybit/sync-accounts", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        using (var scope = _fixture.Factory.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<DataContext>();
            var oldMaster = await context.Accounts.SingleAsync(account => account.Id == masterAccountId);
            oldMaster.Enabled.Should().BeFalse();
            var newMaster = await context.Accounts.SingleAsync(account => account.UserId == userId
                && account.Exchange == "Bybit"
                && account.ExternalId == "900002");
            newMaster.Enabled.Should().BeTrue();
        }
    }

    [Fact]
    public async Task BybitReconnect_WithDifferentCredentials_HidesStaleAccounts()
    {
        var originalSubAccounts = _fixture.Factory.Bybit.SubAccounts.ToList();
        try
        {
            _fixture.Factory.Bybit.SubAccounts.Clear();
            _fixture.Factory.Bybit.SubAccounts.Add(new BybitSubMember { Uid = "first-uid", Username = "First", Remark = "First subaccount" });

            var (userId, _) = await _fixture.CreateUserAsync();
            using var client = _fixture.Factory.CreateAuthenticatedClient(userId);

            (await client.PostAsJsonAsync("/api/Exchange/bybit/integration-credentials", new { apiKey = "first-api-key", apiSecret = "first-api-secret" }))
                .StatusCode.Should().Be(HttpStatusCode.OK);

            var firstSync = await client.PostAsync("/api/Exchange/bybit/sync-accounts", null);
            firstSync.StatusCode.Should().Be(HttpStatusCode.OK);
            (await firstSync.Content.ReadAsStringAsync()).Should().Contain("1 created");

            var firstGroups = await client.GetAsync("/api/Exchange/bybit/connection-groups");
            var firstGroupsPayload = await firstGroups.Content.ReadAsStringAsync();
            firstGroupsPayload.Should().Contain("\"subaccountCount\":1");
            firstGroupsPayload.Should().Contain("First subaccount");

            var disconnect = await client.PostAsync("/api/Exchange/bybit/disconnect", null);
            disconnect.StatusCode.Should().Be(HttpStatusCode.OK);

            using (var scope = _fixture.Factory.Services.CreateScope())
            {
                var context = scope.ServiceProvider.GetRequiredService<DataContext>();
                var stale = await context.Accounts.SingleAsync(candidate => candidate.UserId == userId && candidate.ExternalId == "first-uid");
                stale.Enabled.Should().BeFalse();
                stale.IsDeleted.Should().BeFalse();
            }

            // Reconnect with a different Bybit API key that returns a different UID set.
            _fixture.Factory.Bybit.SubAccounts.Clear();
            _fixture.Factory.Bybit.SubAccounts.Add(new BybitSubMember { Uid = "second-uid", Username = "Second", Remark = "Second subaccount" });

            (await client.PostAsJsonAsync("/api/Exchange/bybit/integration-credentials", new { apiKey = "second-api-key", apiSecret = "second-api-secret" }))
                .StatusCode.Should().Be(HttpStatusCode.OK);

            var secondSync = await client.PostAsync("/api/Exchange/bybit/sync-accounts", null);
            secondSync.StatusCode.Should().Be(HttpStatusCode.OK);
            (await secondSync.Content.ReadAsStringAsync()).Should().Contain("1 created");

            using (var scope = _fixture.Factory.Services.CreateScope())
            {
                var context = scope.ServiceProvider.GetRequiredService<DataContext>();
                var stale = await context.Accounts.SingleAsync(candidate => candidate.UserId == userId && candidate.ExternalId == "first-uid");
                stale.Enabled.Should().BeFalse();
                stale.IsDeleted.Should().BeFalse();
                var fresh = await context.Accounts.SingleAsync(candidate => candidate.UserId == userId && candidate.ExternalId == "second-uid");
                fresh.Enabled.Should().BeTrue();
                fresh.IsDeleted.Should().BeFalse();
            }

            var reconnectGroups = await client.GetAsync("/api/Exchange/bybit/connection-groups");
            var reconnectPayload = await reconnectGroups.Content.ReadAsStringAsync();
            reconnectPayload.Should().Contain("\"subaccountCount\":1");
            reconnectPayload.Should().Contain("Second subaccount");
            reconnectPayload.Should().NotContain("First subaccount");

            var exchangeAccounts = await client.GetAsync("/api/Exchange/accounts");
            var exchangeAccountsPayload = await exchangeAccounts.Content.ReadAsStringAsync();
            exchangeAccountsPayload.Should().Contain("Second subaccount");
            exchangeAccountsPayload.Should().NotContain("First subaccount");
        }
        finally
        {
            _fixture.Factory.Bybit.SubAccounts.Clear();
            _fixture.Factory.Bybit.SubAccounts.AddRange(originalSubAccounts);
        }
    }

    [Fact]
    public async Task BybitIntegrationCredentials_ReconnectUsesNewKey()
    {
        var (userId, _) = await _fixture.CreateUserAsync();
        using var client = _fixture.Factory.CreateAuthenticatedClient(userId);

        (await client.PostAsJsonAsync("/api/Exchange/bybit/integration-credentials", new { apiKey = "first-api-key", apiSecret = "first-api-secret" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        using (var scope = _fixture.Factory.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<DataContext>();
            var integration = await context.ExchangeIntegrations.SingleAsync(x => x.UserId == userId && x.Exchange == "Bybit");
            integration.Enabled.Should().BeTrue();
            (await _fixture.Factory.KeyVault.GetSecretAsync(BybitCredentialKeys.LegacyIntegrationKey(userId, "api-key"))).Should().Be("first-api-key");
        }

        _fixture.Factory.Bybit.LastApiKey = null;
        (await client.PostAsync("/api/Exchange/bybit/sync-accounts", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        _fixture.Factory.Bybit.LastApiKey.Should().Be("first-api-key");

        (await client.PostAsync("/api/Exchange/bybit/disconnect", null)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await client.PostAsJsonAsync("/api/Exchange/bybit/integration-credentials", new { apiKey = "second-api-key", apiSecret = "second-api-secret" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        using (var scope = _fixture.Factory.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<DataContext>();
            var integration = await context.ExchangeIntegrations.SingleAsync(x => x.UserId == userId && x.Exchange == "Bybit");
            (await _fixture.Factory.KeyVault.GetSecretAsync(BybitCredentialKeys.LegacyIntegrationKey(userId, "api-key"))).Should().Be("second-api-key");
            (await _fixture.Factory.KeyVault.GetSecretAsync(BybitCredentialKeys.LegacyIntegrationKey(userId, "api-secret"))).Should().Be("second-api-secret");
        }

        _fixture.Factory.Bybit.LastApiKey = null;
        (await client.PostAsync("/api/Exchange/bybit/sync-accounts", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        _fixture.Factory.Bybit.LastApiKey.Should().Be("second-api-key");
    }

    [Fact]
    public async Task BybitIntegrationCredentials_WithEuRegion_UsesEuHostForSync()
    {
        var (userId, _) = await _fixture.CreateUserAsync();
        using var client = _fixture.Factory.CreateAuthenticatedClient(userId);

        (await client.PostAsJsonAsync("/api/Exchange/bybit/integration-credentials",
            new { apiKey = "eu-api-key", apiSecret = "eu-api-secret", Region = "Eu" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        _fixture.Factory.Bybit.LastRegion = null;
        (await client.PostAsync("/api/Exchange/bybit/sync-accounts", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        _fixture.Factory.Bybit.LastRegion.Should().Be(BybitRegion.Eu);
    }

    [Fact]
    public async Task BybitIntegrationCredentials_ResaveWithoutDisconnect_UsesNewKey()
    {
        var (userId, _) = await _fixture.CreateUserAsync();
        using var client = _fixture.Factory.CreateAuthenticatedClient(userId);

        (await client.PostAsJsonAsync("/api/Exchange/bybit/integration-credentials", new { apiKey = "first-api-key", apiSecret = "first-api-secret" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsync("/api/Exchange/bybit/sync-accounts", null)).StatusCode.Should().Be(HttpStatusCode.OK);

        _fixture.Factory.Bybit.LastApiKey = null;
        (await client.PostAsJsonAsync("/api/Exchange/bybit/integration-credentials", new { apiKey = "second-api-key", apiSecret = "second-api-secret" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        _fixture.Factory.Bybit.LastApiKey = null;
        (await client.PostAsync("/api/Exchange/bybit/sync-accounts", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        _fixture.Factory.Bybit.LastApiKey.Should().Be("second-api-key");
    }

    [Fact]
    public async Task BybitReconnect_FromMultiSubaccountToDifferentAccount_HidesAllStaleAccounts()
    {
        var originalSubAccounts = _fixture.Factory.Bybit.SubAccounts.ToList();
        try
        {
            _fixture.Factory.Bybit.SubAccounts.Clear();
            _fixture.Factory.Bybit.SubAccounts.AddRange(new[]
            {
                new BybitSubMember { Uid = "old-main", Username = "Old", Remark = "Old main account" },
                new BybitSubMember { Uid = "old-sub-1", Username = "OldSub1", Remark = "Old sub 1" },
                new BybitSubMember { Uid = "old-sub-2", Username = "OldSub2", Remark = "Old sub 2" },
            });

            var (userId, _) = await _fixture.CreateUserAsync();
            using var client = _fixture.Factory.CreateAuthenticatedClient(userId);

            (await client.PostAsJsonAsync("/api/Exchange/bybit/integration-credentials", new { apiKey = "old-api-key", apiSecret = "old-api-secret" }))
                .StatusCode.Should().Be(HttpStatusCode.OK);
            (await client.PostAsync("/api/Exchange/bybit/sync-accounts", null)).StatusCode.Should().Be(HttpStatusCode.OK);

            using (var scope = _fixture.Factory.Services.CreateScope())
            {
                var context = scope.ServiceProvider.GetRequiredService<DataContext>();
                (await context.Accounts.CountAsync(a => a.UserId == userId && a.Exchange == "Bybit" && !a.IsDeleted)).Should().Be(3);
            }

            (await client.PostAsync("/api/Exchange/bybit/disconnect", null)).StatusCode.Should().Be(HttpStatusCode.OK);

            // Brand-new Bybit account (main only, different UIDs).
            _fixture.Factory.Bybit.SubAccounts.Clear();
            _fixture.Factory.Bybit.SubAccounts.Add(new BybitSubMember { Uid = "new-main", Username = "New", Remark = "New main account" });

            (await client.PostAsJsonAsync("/api/Exchange/bybit/integration-credentials", new { apiKey = "new-api-key", apiSecret = "new-api-secret" }))
                .StatusCode.Should().Be(HttpStatusCode.OK);
            (await client.PostAsync("/api/Exchange/bybit/sync-accounts", null)).StatusCode.Should().Be(HttpStatusCode.OK);

            using (var scope = _fixture.Factory.Services.CreateScope())
            {
                var context = scope.ServiceProvider.GetRequiredService<DataContext>();
                var stale = await context.Accounts
                    .Where(a => a.UserId == userId && a.Exchange == "Bybit" && !a.IsDeleted && a.ExternalId!.StartsWith("old-"))
                    .ToListAsync();
                stale.Should().HaveCount(3);
                stale.Should().OnlyContain(a => a.Enabled == false);
                var fresh = await context.Accounts.SingleAsync(a => a.UserId == userId && a.ExternalId == "new-main");
                fresh.Enabled.Should().BeTrue();
            }

            var groups = await client.GetAsync("/api/Exchange/bybit/connection-groups");
            var payload = await groups.Content.ReadAsStringAsync();
            payload.Should().Contain("\"subaccountCount\":1");
            payload.Should().Contain("New main account");
            payload.Should().NotContain("Old main account");
            payload.Should().NotContain("Old sub 1");
            payload.Should().NotContain("Old sub 2");
        }
        finally
        {
            _fixture.Factory.Bybit.SubAccounts.Clear();
            _fixture.Factory.Bybit.SubAccounts.AddRange(originalSubAccounts);
        }
    }

    [Fact]
    public async Task BybitSync_DisablesStaleAccountsWhenApiKeyChanges()
    {
        var originalSubAccounts = _fixture.Factory.Bybit.SubAccounts.ToList();
        try
        {
            _fixture.Factory.Bybit.SubAccounts.Clear();
            _fixture.Factory.Bybit.SubAccounts.Add(new BybitSubMember { Uid = "stale-uid", Username = "Stale", Remark = "Stale subaccount" });

            var (userId, _) = await _fixture.CreateUserAsync();
            using var client = _fixture.Factory.CreateAuthenticatedClient(userId);

            (await client.PostAsJsonAsync("/api/Exchange/bybit/integration-credentials", new { apiKey = "stale-api-key", apiSecret = "stale-api-secret" }))
                .StatusCode.Should().Be(HttpStatusCode.OK);

            var firstSync = await client.PostAsync("/api/Exchange/bybit/sync-accounts", null);
            firstSync.StatusCode.Should().Be(HttpStatusCode.OK);
            (await firstSync.Content.ReadAsStringAsync()).Should().Contain("1 created");

            // Swap integration credentials to a different Bybit account without disconnecting.
            _fixture.Factory.Bybit.SubAccounts.Clear();
            _fixture.Factory.Bybit.SubAccounts.Add(new BybitSubMember { Uid = "fresh-uid", Username = "Fresh", Remark = "Fresh subaccount" });

            (await client.PostAsJsonAsync("/api/Exchange/bybit/integration-credentials", new { apiKey = "fresh-api-key", apiSecret = "fresh-api-secret" }))
                .StatusCode.Should().Be(HttpStatusCode.OK);

            var secondSync = await client.PostAsync("/api/Exchange/bybit/sync-accounts", null);
            secondSync.StatusCode.Should().Be(HttpStatusCode.OK);
            var secondSyncPayload = await secondSync.Content.ReadAsStringAsync();
            secondSyncPayload.Should().Contain("1 created");
            secondSyncPayload.Should().Contain("1 disabled");

            using (var scope = _fixture.Factory.Services.CreateScope())
            {
                var context = scope.ServiceProvider.GetRequiredService<DataContext>();
                var stale = await context.Accounts.SingleAsync(candidate => candidate.UserId == userId && candidate.ExternalId == "stale-uid");
                stale.Enabled.Should().BeFalse();
                stale.IsDeleted.Should().BeFalse();
                var fresh = await context.Accounts.SingleAsync(candidate => candidate.UserId == userId && candidate.ExternalId == "fresh-uid");
                fresh.Enabled.Should().BeTrue();
            }

            var groups = await client.GetAsync("/api/Exchange/bybit/connection-groups");
            var groupsPayload = await groups.Content.ReadAsStringAsync();
            groupsPayload.Should().Contain("\"subaccountCount\":1");
            groupsPayload.Should().Contain("Fresh subaccount");
            groupsPayload.Should().NotContain("Stale subaccount");
        }
        finally
        {
            _fixture.Factory.Bybit.SubAccounts.Clear();
            _fixture.Factory.Bybit.SubAccounts.AddRange(originalSubAccounts);
        }
    }

    [Fact]
    public async Task BybitDiscovery_PreservesSameNamedManualAccountAndMatchesOnlyUid()
    {
        var (userId, _) = await _fixture.CreateUserAsync();
        using var client = _fixture.Factory.CreateAuthenticatedClient(userId);
        var createManual = await client.PostAsJsonAsync("/api/Account/create", new { name = "Integration subaccount" });
        createManual.StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsJsonAsync("/api/Exchange/bybit/integration-credentials", new { apiKey = "key", apiSecret = "secret" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        (await client.PostAsync("/api/Exchange/bybit/sync-accounts", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsync("/api/Exchange/bybit/sync-accounts", null)).StatusCode.Should().Be(HttpStatusCode.OK);

        using var scope = _fixture.Factory.Services.CreateScope();
        var accounts = await scope.ServiceProvider.GetRequiredService<DataContext>().Accounts
            .Where(x => x.UserId == userId && x.Name == "Integration subaccount")
            .ToListAsync();
        accounts.Should().ContainSingle(x => x.AccountType == EAccountType.Manual && x.ExternalId == null && x.Exchange == null);
        accounts.Should().ContainSingle(x => x.AccountType == EAccountType.Exchange && x.Exchange == "Bybit" && x.ExternalId == "integration-uid-1");
    }

    [Fact]
    public async Task BybitIntegrationConnectionTest_UsesSavedIntegrationCredentialsAndRegion()
    {
        var (userId, _) = await _fixture.CreateUserAsync();
        using var client = _fixture.Factory.CreateAuthenticatedClient(userId);
        var save = await client.PostAsJsonAsync("/api/Exchange/bybit/integration-credentials", new
        {
            apiKey = "integration-api-key",
            apiSecret = "integration-api-secret",
            region = "Eu",
            masterUid = "900003",
        });
        save.StatusCode.Should().Be(HttpStatusCode.OK);

        var response = await client.PostAsync("/api/Exchange/bybit/test-integration-connection", null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Contain("Bybit integration connection successful");
        _fixture.Factory.Bybit.LastTestConnectionApiKey.Should().Be("integration-api-key");
        _fixture.Factory.Bybit.LastTestConnectionRegion.Should().Be(BybitRegion.Eu);
        var groups = await client.GetAsync("/api/Exchange/bybit/connection-groups");
        groups.StatusCode.Should().Be(HttpStatusCode.OK);
        (await groups.Content.ReadAsStringAsync()).Should().Contain("\"lastVerifiedAt\":\"");
    }

    [Fact]
    public async Task BybitDiscovery_RequiresIntegrationCredentials()
    {
        var (userId, _) = await _fixture.CreateUserAsync();
        using var client = _fixture.Factory.CreateAuthenticatedClient(userId);

        var response = await client.PostAsync("/api/Exchange/bybit/sync-accounts", null);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("integration credentials");
    }

    [Fact]
    public async Task BybitDiscovery_WhenBybitRejectsCredentials_ShouldReturnErrorWithoutCreatingAccounts()
    {
        var (userId, _) = await _fixture.CreateUserAsync();
        using var client = _fixture.Factory.CreateAuthenticatedClient(userId);
        (await client.PostAsJsonAsync("/api/Exchange/bybit/integration-credentials", new { apiKey = "invalid-key", apiSecret = "invalid-secret" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        _fixture.Factory.Bybit.SubAccountsError = new BybitApiException(10003, "API key is invalid");
        try
        {
            var response = await client.PostAsync("/api/Exchange/bybit/sync-accounts", null);

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            var payload = await response.Content.ReadAsStringAsync();
            payload.Should().Contain("Bybit rejected the integration credentials: 10003 - API key is invalid");
            using var scope = _fixture.Factory.Services.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<DataContext>();
            (await context.Accounts.CountAsync(account => account.UserId == userId
                && account.AccountType == EAccountType.Exchange
                && account.Exchange == "Bybit")).Should().Be(0);
        }
        finally
        {
            _fixture.Factory.Bybit.SubAccountsError = null;
        }
    }

    [Fact]
    public async Task BybitSubMembers_WhenBybitRejectsCredentials_ShouldReturnBybitError()
    {
        var (userId, _) = await _fixture.CreateUserAsync();
        using var client = _fixture.Factory.CreateAuthenticatedClient(userId);
        (await client.PostAsJsonAsync("/api/Exchange/bybit/integration-credentials", new { apiKey = "invalid-key", apiSecret = "invalid-secret" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        _fixture.Factory.Bybit.SubAccountsError = new BybitApiException(10003, "API key is invalid");
        try
        {
            var response = await client.GetAsync("/api/Exchange/bybit/sub-members");

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await response.Content.ReadAsStringAsync()).Should()
                .Contain("Bybit rejected the integration credentials: 10003 - API key is invalid");
        }
        finally
        {
            _fixture.Factory.Bybit.SubAccountsError = null;
        }
    }

    [Fact]
    public async Task BybitDiscovery_DistinguishesMissingCredentialsFromUnavailableKeyVault()
    {
        var (userId, _) = await _fixture.CreateUserAsync();
        using var client = _fixture.Factory.CreateAuthenticatedClient(userId);
        using (var scope = _fixture.Factory.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<DataContext>();
            context.ExchangeIntegrations.Add(new ExchangeIntegration(userId, "Bybit"));
            await context.SaveChangesAsync();
        }
        await _fixture.Factory.KeyVault.SetSecretAsync(
            SaveBybitIntegrationCredentialsCommandHandler.BuildIntegrationKey(userId, "api-key"), "integration-api-key");
        await _fixture.Factory.KeyVault.SetSecretAsync(
            SaveBybitIntegrationCredentialsCommandHandler.BuildIntegrationKey(userId, "api-secret"), "integration-api-secret");
        await _fixture.Factory.KeyVault.DeleteSecretAsync(
            SaveBybitIntegrationCredentialsCommandHandler.BuildIntegrationKey(userId, "api-secret"));

        var missingSecret = await client.PostAsync("/api/Exchange/bybit/sync-accounts", null);

        missingSecret.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await missingSecret.Content.ReadAsStringAsync()).Should().Contain("Bybit credentials not found");

        _fixture.Factory.KeyVault.IsAvailable = false;
        try
        {
            var unavailable = await client.PostAsync("/api/Exchange/bybit/sync-accounts", null);

            unavailable.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            (await unavailable.Content.ReadAsStringAsync()).Should().Contain(KeyVaultSecretReadResult.UnavailableMessage);
        }
        finally
        {
            _fixture.Factory.KeyVault.IsAvailable = true;
        }
    }

    [Fact]
    public async Task BybitCredentialEndpoints_DistinguishUnavailableVaultFromMissingSecrets()
    {
        var (userId, _) = await _fixture.CreateUserAsync();
        using var client = _fixture.Factory.CreateAuthenticatedClient(userId);
        var save = await client.PostAsJsonAsync("/api/Exchange/bybit/credentials", new
        {
            accountId = 0,
            name = "Credential status account",
            apiKey = "api-key",
            apiSecret = "api-secret",
        });
        save.StatusCode.Should().Be(HttpStatusCode.OK);

        var accountId = await GetAccountIdAsync(userId, "Credential status account", EAccountType.Exchange);
        var endpoints = new[]
        {
            "/api/Exchange/bybit/connection-groups",
            "/api/Exchange/bybit/credentials-status",
            $"/api/Exchange/{accountId}",
        };

        _fixture.Factory.KeyVault.IsAvailable = false;
        try
        {
            foreach (var endpoint in endpoints)
                (await client.GetAsync(endpoint)).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        }
        finally
        {
            _fixture.Factory.KeyVault.IsAvailable = true;
        }

        await _fixture.Factory.KeyVault.DeleteSecretAsync(SaveBybitCredentialsCommandHandler.BuildKey(userId, accountId, "api-key"));
        await _fixture.Factory.KeyVault.DeleteSecretAsync(SaveBybitCredentialsCommandHandler.BuildKey(userId, accountId, "api-secret"));

        foreach (var endpoint in endpoints)
            (await client.GetAsync(endpoint)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await (await client.GetAsync("/api/Exchange/bybit/connection-groups")).Content.ReadAsStringAsync()).Should().Contain("pending");
        (await (await client.GetAsync("/api/Exchange/bybit/credentials-status")).Content.ReadAsStringAsync()).Should().Contain("\"hasApiKey\":false");
        (await (await client.GetAsync($"/api/Exchange/{accountId}")).Content.ReadAsStringAsync()).Should().Contain("\"hasApiKey\":false");
    }

    [Fact]
    public async Task BybitCredentialEndpoints_AcceptLegacyAccountAliasesAndReturnSuccess()
    {
        var (userId, _) = await _fixture.CreateUserAsync();
        using var client = _fixture.Factory.CreateAuthenticatedClient(userId);

        var integration = await client.PostAsJsonAsync("/api/Exchange/bybit/integration-credentials", new
        {
            apiKey = "integration-api-key",
            apiSecret = "integration-api-secret",
        });
        var account = await client.PostAsJsonAsync("/api/Exchange/bybit/credentials", new
        {
            accountId = 0,
            subaccountTag = "Legacy aliases account",
            bybitUid = "legacy-uid-001",
            apiKey = "account-api-key",
            apiSecret = "account-api-secret",
        });

        integration.StatusCode.Should().Be(HttpStatusCode.OK);
        account.StatusCode.Should().Be(HttpStatusCode.OK);
        using var scope = _fixture.Factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<DataContext>();
        var exchangeAccount = await context.Accounts.SingleAsync(candidate => candidate.UserId == userId && candidate.Name == "Legacy aliases account");
        exchangeAccount.ExternalId.Should().Be("legacy-uid-001");
        (await context.ExchangeIntegrations.SingleAsync(candidate => candidate.UserId == userId && candidate.Exchange == "Bybit")).Enabled.Should().BeTrue();
    }

    [Theory]
    [InlineData("/api/Exchange/bybit/integration-credentials")]
    [InlineData("/api/Exchange/bybit/credentials")]
    public async Task BybitCredentialEndpoints_Return503AndRecordRecoveryWhenKeyVaultIsUnavailable(string endpoint)
    {
        var (userId, _) = await _fixture.CreateUserAsync();
        using var client = _fixture.Factory.CreateAuthenticatedClient(userId);
        _fixture.Factory.KeyVault.IsAvailable = false;
        try
        {
            var response = endpoint.EndsWith("integration-credentials", StringComparison.Ordinal)
                ? await client.PostAsJsonAsync(endpoint, new { apiKey = "api-key", apiSecret = "api-secret" })
                : await client.PostAsJsonAsync(endpoint, new { accountId = 0, subaccountTag = "Unavailable account", bybitUid = "unavailable-uid", apiKey = "api-key", apiSecret = "api-secret" });

            response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            var payload = await response.Content.ReadAsStringAsync();
            payload.Should().Contain(KeyVaultSecretReadResult.UnavailableMessage);
            payload.Should().Contain("\"data\":503");
        }
        finally
        {
            _fixture.Factory.KeyVault.IsAvailable = true;
        }
    }

    [Theory]
    [InlineData("/api/Exchange/bybit/integration-credentials")]
    [InlineData("/api/Exchange/bybit/credentials")]
    public async Task BybitCredentialEndpoints_ReturnErrorAndLeavePendingStatusWhenVaultWriteFails(string endpoint)
    {
        var (userId, _) = await _fixture.CreateUserAsync();
        using var client = _fixture.Factory.CreateAuthenticatedClient(userId);
        _fixture.Factory.KeyVault.FailWrites = true;
        try
        {
            var response = endpoint.EndsWith("integration-credentials", StringComparison.Ordinal)
                ? await client.PostAsJsonAsync(endpoint, new { apiKey = "api-key", apiSecret = "api-secret" })
                : await client.PostAsJsonAsync(endpoint, new { accountId = 0, subaccountTag = "Pending account", bybitUid = "pending-uid", apiKey = "api-key", apiSecret = "api-secret" });

            var body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
            body.Should().Contain("recovery may be required");
        }
        finally
        {
            _fixture.Factory.KeyVault.FailWrites = false;
        }

        if (!endpoint.EndsWith("integration-credentials", StringComparison.Ordinal))
        {
            var groups = await client.GetAsync("/api/Exchange/bybit/connection-groups");
            groups.StatusCode.Should().Be(HttpStatusCode.OK);
            (await groups.Content.ReadAsStringAsync()).Should().Contain("\"status\":\"pending\"");
        }
    }

    [Fact]
    public async Task BybitDiscovery_WithOnlyMainAccountCredentials_ShouldRequireIntegrationCredentials()
    {
        var (userId, mainAccountId) = await _fixture.CreateUserAsync();
        await _fixture.Factory.KeyVault.SetSecretAsync(SaveBybitCredentialsCommandHandler.BuildKey(userId, mainAccountId, "api-key"), "legacy-key");
        await _fixture.Factory.KeyVault.SetSecretAsync(SaveBybitCredentialsCommandHandler.BuildKey(userId, mainAccountId, "api-secret"), "legacy-secret");
        using var client = _fixture.Factory.CreateAuthenticatedClient(userId);

        var response = await client.PostAsync("/api/Exchange/bybit/sync-accounts", null);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("integration credentials");
    }

    [Fact]
    public async Task ExchangeEndpoints_ShouldExcludeManualAccounts()
    {
        var (userId, mainAccountId) = await _fixture.CreateUserAsync();
        using var client = _fixture.Factory.CreateAuthenticatedClient(userId);

        var accounts = await client.GetAsync("/api/Exchange/accounts");
        accounts.StatusCode.Should().Be(HttpStatusCode.OK);
        (await accounts.Content.ReadAsStringAsync()).Should().NotContain("\"accountName\":\"main\"");

        (await client.GetAsync($"/api/Exchange/{mainAccountId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var transactions = await client.GetAsync($"/api/Exchange/{mainAccountId}/transactions");
        transactions.StatusCode.Should().Be(HttpStatusCode.OK);
        (await transactions.Content.ReadAsStringAsync()).Should().Contain("Account not found");
    }

    [Fact]
    public async Task BybitAccountActions_RejectManualAccounts()
    {
        var (userId, mainAccountId) = await _fixture.CreateUserAsync();
        using var client = _fixture.Factory.CreateAuthenticatedClient(userId);

        (await client.PostAsJsonAsync("/api/Exchange/bybit/credentials", new { accountId = mainAccountId, apiKey = "key", apiSecret = "secret" }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsync($"/api/Exchange/bybit/test-connection/{mainAccountId}", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.PostAsync($"/api/Exchange/bybit/toggle/{mainAccountId}", null)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync("/api/Exchange/bybit/map-account", new { accountId = mainAccountId, externalId = "manual-uid" }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task BybitMapAccount_PersistsTheExchangeUidForTheOwnedAccount()
    {
        var (userId, _) = await _fixture.CreateUserAsync();
        int accountId;
        using (var scope = _fixture.Factory.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<DataContext>();
            var account = new Account("Unmapped Bybit account", userId, EAccountType.Exchange, "Bybit");
            context.Accounts.Add(account);
            await context.SaveChangesAsync();
            accountId = account.Id;
        }

        using var client = _fixture.Factory.CreateAuthenticatedClient(userId);
        var response = await client.PostAsJsonAsync("/api/Exchange/bybit/map-account", new
        {
            accountId,
            externalId = "mapped-bybit-uid",
        });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Contain("mapped-bybit-uid");
        using var verificationScope = _fixture.Factory.Services.CreateScope();
        var persistedAccount = await verificationScope.ServiceProvider.GetRequiredService<DataContext>().Accounts
            .AsNoTracking()
            .SingleAsync(candidate => candidate.Id == accountId && candidate.UserId == userId);
        persistedAccount.ExternalId.Should().Be("mapped-bybit-uid");
    }

    [Fact]
    public async Task RunMigrations_RequiresAdmin()
    {
        var (userId, _) = await _fixture.CreateUserAsync();

        (await _fixture.Factory.CreateClient().PostAsync("/api/Migrations/run", null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using var user = _fixture.Factory.CreateAuthenticatedClient(userId);
        (await user.PostAsync("/api/Migrations/run", null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using var admin = _fixture.Factory.CreateAuthenticatedClient(userId, Role.Admin);
        (await admin.PostAsync("/api/Migrations/run", null)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task RunMigrations_AcceptsConfiguredMigrationToken()
    {
        using var client = _fixture.Factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Migration-Token", ExchangeApiFactory.MigrationToken);

        (await client.PostAsync("/api/Migrations/run", null)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task RunMigrations_RejectsInvalidMigrationToken()
    {
        using var client = _fixture.Factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Migration-Token", "invalid-token");

        (await client.PostAsync("/api/Migrations/run", null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task RunMigrations_RejectsUnresolvedKeyVaultReferenceAsToken()
    {
        const string unresolvedKeyVaultReference = "@Microsoft.KeyVault(SecretUri=https://example.vault.azure.net/secrets/MigrationToken)";
        using var factory = _fixture.Factory.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Migrations:RemoteTriggerEnabled"] = "true",
                ["Migrations:RemoteTriggerToken"] = unresolvedKeyVaultReference
            })));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Migration-Token", unresolvedKeyVaultReference);

        (await client.PostAsync("/api/Migrations/run", null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    private async Task<(int UserId, int AccountId)> CreateExchangeSyncAccountAsync()
    {
        var (userId, _) = await _fixture.CreateUserAsync();
        using var scope = _fixture.Factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<DataContext>();
        var account = new Account("Bybit integration", userId, EAccountType.Exchange, "Bybit", "integration-account");
        var integration = new ExchangeIntegration(userId, "Bybit");

        integration.MarkEnabled();
        context.AddRange(account, integration);
        await context.SaveChangesAsync();

        var status = new SyncStatus(userId, account.Id, "Bybit");
        status.EnableForCredentials();
        context.SyncStatuses.Add(status);
        await context.SaveChangesAsync();

        await _fixture.Factory.KeyVault.SetSecretAsync(
            BybitCredentialKeys.LegacyAccountKey(userId, account.Id, "api-key"),
            $"integration-api-key-{userId}");
        await _fixture.Factory.KeyVault.SetSecretAsync(
            BybitCredentialKeys.LegacyAccountKey(userId, account.Id, "api-secret"),
            $"integration-api-secret-{userId}");

        return (userId, account.Id);
    }

    private async Task<int> GetAccountIdAsync(int userId, string name, EAccountType? accountType = null)
    {
        using var scope = _fixture.Factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<DataContext>().Accounts
            .Where(account => account.UserId == userId && account.Name == name && (accountType == null || account.AccountType == accountType))
            .Select(account => account.Id)
            .SingleAsync();
    }

    private static BybitOrderData FilledOrder(string orderId, string price, string createdTime) => new()
    {
        OrderId = orderId,
        Symbol = "XRPUSDT",
        Side = "Buy",
        OrderStatus = "Filled",
        AvgPrice = price,
        CumExecQty = "3.80",
        CumExecFee = "0",
        CreatedTime = DateTimeOffset.Parse(createdTime).ToUnixTimeMilliseconds().ToString()
    };

    [Fact]
    public async Task BybitBackfill_QueuesAsyncJobRejectsDuplicateAndCompletesViaTimerWithHistory()
    {
        var (userId, accountId) = await CreateExchangeSyncAccountAsync();
        using var client = _fixture.Factory.CreateAuthenticatedClient(userId);
        var fromDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-5));

        var enqueueResponse = await client.PostAsJsonAsync(
            $"/api/Exchange/bybit/backfill/{accountId}",
            new { fromDate = fromDate.ToString("yyyy-MM-dd") });

        enqueueResponse.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var enqueueJson = JsonDocument.Parse(await enqueueResponse.Content.ReadAsStringAsync());
        var jobId = enqueueJson.RootElement.GetProperty("data").GetProperty("id").GetInt32();
        enqueueJson.RootElement.GetProperty("data").GetProperty("status").GetString().Should().Be(ExchangeBackfillJob.QueuedStatus);

        var duplicateResponse = await client.PostAsJsonAsync(
            $"/api/Exchange/bybit/backfill/{accountId}",
            new { fromDate = fromDate.ToString("yyyy-MM-dd") });
        duplicateResponse.StatusCode.Should().Be(HttpStatusCode.Conflict);

        var activeHistoryResponse = await client.GetAsync($"/api/Exchange/bybit/backfill/history?accountId={accountId}");
        activeHistoryResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var activeHistoryJson = JsonDocument.Parse(await activeHistoryResponse.Content.ReadAsStringAsync());
        activeHistoryJson.RootElement.GetProperty("data").GetProperty("activeJob").GetProperty("id").GetInt32().Should().Be(jobId);

        await _fixture.RunBybitOrderSyncAsync();

        var completedHistoryResponse = await client.GetAsync($"/api/Exchange/bybit/backfill/history?accountId={accountId}");
        completedHistoryResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var completedHistoryJson = JsonDocument.Parse(await completedHistoryResponse.Content.ReadAsStringAsync());
        var data = completedHistoryJson.RootElement.GetProperty("data");
        data.TryGetProperty("activeJob", out _).Should().BeFalse();
        var historyItem = data.GetProperty("history").EnumerateArray().Single();
        historyItem.GetProperty("id").GetInt32().Should().Be(jobId);
        historyItem.GetProperty("status").GetString().Should().Be(ExchangeBackfillJob.CompletedStatus);
        historyItem.GetProperty("progressPercent").GetInt32().Should().Be(100);
    }

    [Fact]
    public async Task BybitDcaBotImport_ImportsRawBybitJsonIntoManualAccountIdempotentlyAndRejectsExchangeAccount()
    {
        var (userId, exchangeAccountId) = await CreateExchangeSyncAccountAsync();
        int manualAccountId;
        using (var scope = _fixture.Factory.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<DataContext>();
            var manualAccount = new Account("Bybit DCA Bot", userId, EAccountType.Manual);
            context.Accounts.Add(manualAccount);
            if (!await context.Cryptos.AnyAsync(c => c.Symbol == "BTC"))
                context.Cryptos.Add(new Crypto("Bitcoin", "BTC", string.Empty, 1));
            await context.SaveChangesAsync();
            manualAccountId = manualAccount.Id;
        }

        const string rawBybitPayload = """
        {
          "ret_code": 0,
          "ret_msg": "",
          "result": {
            "status_code": 200,
            "orders": [
              {
                "investment_id": "115",
                "side": "BUY",
                "execution_time": "1792879807",
                "symbol": "BTCUSDT",
                "avg_price": "80459.5",
                "executed_quantity": "0.001242",
                "executed_amount": "99.930699",
                "quote_coin": "USDT",
                "base_coin": "BTC"
              },
              {
                "investment_id": "114",
                "side": "BUY",
                "execution_time": "1792793407",
                "symbol": "BTCUSDT",
                "avg_price": "81336.5",
                "executed_quantity": "0.001229",
                "executed_amount": "99.9625585",
                "quote_coin": "USDT",
                "base_coin": "BTC"
              }
            ],
            "total": 2
          }
        }
        """;

        using var client = _fixture.Factory.CreateAuthenticatedClient(userId);

        // Must reject Exchange-synced accounts
        using var exchangeRequest = new StringContent(rawBybitPayload, System.Text.Encoding.UTF8, "application/json");
        var exchangeResponse = await client.PostAsync($"/api/Exchange/bybit/dca-bot/import/{exchangeAccountId}", exchangeRequest);
        exchangeResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // First import into manual account creates auto-deposit at earliest buy date + both BTC buys
        using var firstRequest = new StringContent(rawBybitPayload, System.Text.Encoding.UTF8, "application/json");
        var firstResponse = await client.PostAsync($"/api/Exchange/bybit/dca-bot/import/{manualAccountId}", firstRequest);
        firstResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var firstJson = JsonDocument.Parse(await firstResponse.Content.ReadAsStringAsync());
        var firstData = firstJson.RootElement.GetProperty("data");
        firstData.GetProperty("importedCount").GetInt32().Should().Be(2);
        firstData.GetProperty("duplicateCount").GetInt32().Should().Be(0);
        firstData.GetProperty("autoDepositedAmount").GetDecimal().Should().Be(199.8932575m);
        firstData.GetProperty("accountBalanceAfter").GetDecimal().Should().Be(0m);

        // Second import of identical payload is idempotent (0 imported, 2 duplicates, 0 auto-deposit)
        using var secondRequest = new StringContent(rawBybitPayload, System.Text.Encoding.UTF8, "application/json");
        var secondResponse = await client.PostAsync($"/api/Exchange/bybit/dca-bot/import/{manualAccountId}", secondRequest);
        secondResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var secondJson = JsonDocument.Parse(await secondResponse.Content.ReadAsStringAsync());
        var secondData = secondJson.RootElement.GetProperty("data");
        secondData.GetProperty("importedCount").GetInt32().Should().Be(0);
        secondData.GetProperty("duplicateCount").GetInt32().Should().Be(2);
        secondData.GetProperty("autoDepositedAmount").GetDecimal().Should().Be(0m);

        using (var verifyScope = _fixture.Factory.Services.CreateScope())
        {
            var context = verifyScope.ServiceProvider.GetRequiredService<DataContext>();
            var manualAccount = await context.Accounts
                .Include(a => a.CryptoAssets).ThenInclude(c => c.Transactions)
                .Include(a => a.AccountTransactions)
                .SingleAsync(a => a.Id == manualAccountId);

            manualAccount.Balance.Should().Be(0m);
            manualAccount.AccountTransactions.Should().HaveCount(3); // 1 auto-deposit + 2 buys
            var btc = manualAccount.CryptoAssets.Single(c => c.Symbol == "BTC");
            btc.Balance.Should().Be(0.002471m);
            btc.TotalInvested.Should().Be(199.8932575m);
            btc.Transactions.Should().HaveCount(2);
            manualAccount.AccountTransactions
                .Where(t => t.TransactionType == EAccountTransactionType.Out)
                .Should().OnlyContain(t => t.CryptoAssetId == btc.Id);
        }
    }

    private async Task AssertIntegrationCredentialsAsync(int userId)
    {
        using var scope = _fixture.Factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<DataContext>();
        var integration = await context.ExchangeIntegrations.SingleAsync(x => x.UserId == userId && x.Exchange == "Bybit");
        integration.Enabled.Should().BeTrue();
        (await _fixture.Factory.KeyVault.GetSecretAsync(BybitCredentialKeys.LegacyIntegrationKey(userId, "api-key"))).Should().Be("integration-api-key");
        (await _fixture.Factory.KeyVault.GetSecretAsync(BybitCredentialKeys.LegacyIntegrationKey(userId, "api-secret"))).Should().Be("integration-api-secret");
    }

    private async Task AssertAccountIsExchangeAsync(int accountId, string externalId)
    {
        using var scope = _fixture.Factory.Services.CreateScope();
        var account = await scope.ServiceProvider.GetRequiredService<DataContext>().Accounts.SingleAsync(account => account.Id == accountId);
        account.AccountType.Should().Be(EAccountType.Exchange);
        account.Exchange.Should().Be("Bybit");
        account.ExternalId.Should().Be(externalId);
    }

    private async Task AssertAccountIsDeletedAsync(int accountId)
    {
        using var scope = _fixture.Factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<DataContext>();
        var account = await context.Accounts.SingleAsync(account => account.Id == accountId);
        account.IsDeleted.Should().BeTrue();
        (await context.Accounts.CountAsync(candidate => candidate.ExternalId == account.ExternalId && !candidate.IsDeleted)).Should().Be(0);
    }

    private static BybitWalletBalanceResponse WalletBalance(string accountType, params (string Coin, string Balance)[] coins) => new()
    {
        RetCode = 0,
        RetMsg = "OK",
        Result = new BybitWalletBalanceResult
        {
            List =
            [
                new BybitWalletBalanceAccount
                {
                    AccountType = accountType,
                    Coin = coins.Select(coin => new BybitWalletBalanceCoin
                    {
                        Coin = coin.Coin,
                        WalletBalance = coin.Balance,
                        AvailableBalance = coin.Balance,
                        UsdValue = coin.Balance
                    }).ToList()
                }
            ]
        }
    };
}
