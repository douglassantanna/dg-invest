using api.AzureStorage;
using api.AzureStorage.Blob;
using api.CoinMarketCap.Service;
using api.CoinMarketCap;
using api.Exchanges.Bybit;
using api.Exchanges.Models;
using api.Exchanges.Services;
using Microsoft.Extensions.Options;

namespace unit_tests.ExchangesTests.Services;

public class BybitOrderSyncServiceTests
{
    [Fact]
    public async Task ProcessOpeningBalanceAsync_WhenCalledTwice_ShouldCreateOneDepositLedgerTransaction()
    {
        using var context = CreateContext();
        var account = new Account("Bybit", 1, EAccountType.Exchange, "Bybit", "UID-001");
        context.Accounts.Add(account);
        await context.SaveChangesAsync();
        var sut = CreateService(context);

        var first = await sut.ProcessOpeningBalanceAsync(account, 1, 1_000m, CancellationToken.None);
        var second = await sut.ProcessOpeningBalanceAsync(account, 1, 1_000m, CancellationToken.None);

        first.Should().BeTrue();
        second.Should().BeTrue();
        account.Balance.Should().Be(1_000m);
        account.TotalDeposited().Should().Be(0m);
        var transaction = await context.AccountTransactions.SingleAsync();
        transaction.TransactionType.Should().Be(EAccountTransactionType.DepositFiat);
        transaction.Amount.Should().Be(1_000m);
        transaction.ExchangeName.Should().Be("Bybit");
        transaction.ExchangeTransactionId.Should().Be($"bybit-opening-balance-{account.Id}");
    }

    [Fact]
    public async Task ProcessOpeningBalanceAsync_WhenOnlyOpeningBalanceExists_ShouldReconcileWalletAggregation()
    {
        using var context = CreateContext();
        var account = new Account("Bybit", 1, EAccountType.Exchange, "Bybit", "UID-001");
        context.Accounts.Add(account);
        await context.SaveChangesAsync();
        var sut = CreateService(context);

        await sut.ProcessOpeningBalanceAsync(account, 1, 1_000m, CancellationToken.None);
        var result = await sut.ProcessOpeningBalanceAsync(account, 1, 11_000m, CancellationToken.None);

        result.Should().BeTrue();
        account.Balance.Should().Be(11_000m);
        (await context.AccountTransactions.CountAsync()).Should().Be(1);
        (await context.AccountTransactions.SingleAsync()).Amount.Should().Be(11_000m);
    }

    [Fact]
    public async Task ProcessOrderAsync_WhenOrderExistsOnAnotherAccount_ShouldImportForCurrentAccount()
    {
        using var context = CreateContext();
        const string orderId = "order-shared-between-accounts";
        var otherAccount = new Account("Other", 1, EAccountType.Exchange, "Bybit", "UID-OTHER");
        var currentAccount = new Account("Current", 1, EAccountType.Exchange, "Bybit", "UID-CURRENT");
        var otherAsset = new CryptoAsset("Bitcoin", "Bitcoin", "BTC", 1);
        var currentAsset = new CryptoAsset("Bitcoin", "Bitcoin", "BTC", 1);
        otherAsset.AddTransaction(new CryptoTransaction(1m, 1m, DateTimeOffset.UtcNow, "Bybit", ETransactionType.Buy, 0, orderId));
        otherAccount.AddCryptoAsset(otherAsset).IsSuccess.Should().BeTrue();
        currentAccount.AddCryptoAsset(currentAsset).IsSuccess.Should().BeTrue();
        context.Accounts.AddRange(otherAccount, currentAccount);
        await context.SaveChangesAsync();
        var sut = CreateService(context);
        await sut.ProcessOpeningBalanceAsync(currentAccount, 1, 100_000m, CancellationToken.None);

        var result = await sut.ProcessOrderAsync(new BybitOrderData
        {
            OrderId = orderId,
            Symbol = "BTCUSDT",
            Side = "Buy",
            OrderStatus = "Filled",
            AvgPrice = "50000",
            CumExecQty = "0.00004",
            CumExecFee = "0",
            CreatedTime = "1790000000000"
        }, currentAccount, 1, "REST", CancellationToken.None,
        [new BybitExecutionData
        {
            OrderId = orderId,
            ExecId = "execution-1",
            ExecFee = "0.000000025",
            FeeCurrency = "BTC",
            ExecPrice = "50000",
            ExecQty = "0.00004"
        }]);

        result.Should().BeTrue();
        var transaction = await context.AccountTransactions
            .SingleAsync(t => t.ExchangeTransactionId == orderId);
        (await context.AccountTransactions
            .Where(t => t.ExchangeTransactionId == orderId)
            .Select(t => EF.Property<int?>(t, "AccountId"))
            .SingleAsync()).Should().Be(currentAccount.Id);
        transaction.Amount.Should().Be(0.00004m);
        transaction.Fee.Should().Be(0.000000025m);
        transaction.FeeCurrency.Should().Be("BTC");
        transaction.FeeQuoteValue.Should().Be(0.00125m);
        currentAccount.Balance.Should().Be(99_997.99875m);
    }

    [Fact]
    public async Task ProcessOrderAsync_WritesOnlyFailedSyncEventsToBlob()
    {
        using var context = CreateContext();
        var account = new Account("Current", 1, EAccountType.Exchange, "Bybit", "UID-CURRENT");
        account.AddCryptoAsset(new CryptoAsset("Bitcoin", "Bitcoin", "BTC", 1)).IsSuccess.Should().BeTrue();
        context.Accounts.Add(account);
        await context.SaveChangesAsync();
        var blob = new Mock<IBlobStorageService>();
        blob.Setup(service => service.AppendLogAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<SyncLogEntry>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var service = CreateService(context, blob.Object);
        await service.ProcessOpeningBalanceAsync(account, 1, 1_000m, CancellationToken.None);

        var success = await service.ProcessOrderAsync(Order("success-order", "Buy", "100", "1", "2026-07-01T00:00:00Z"), account, 1,
            "RestPoll", CancellationToken.None);
        var failure = await service.ProcessOrderAsync(Order("bad-order", "Buy", "not-a-price", "1", "2026-07-02T00:00:00Z"), account, 1,
            "RestPoll", CancellationToken.None);

        success.Should().BeTrue();
        failure.Should().BeFalse();
        blob.Verify(service => service.AppendLogAsync(It.IsAny<string>(), It.IsAny<string>(),
            It.Is<SyncLogEntry>(entry => entry.Status == "Failed"), It.IsAny<CancellationToken>()), Times.Once);
        blob.Verify(service => service.AppendLogAsync(It.IsAny<string>(), It.IsAny<string>(),
            It.Is<SyncLogEntry>(entry => entry.Status == "Success" || entry.Status == "Duplicate" || entry.Status == "Skipped"), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ProcessOrderAsync_WhenHistoricalImportSkipsCashBalance_ShouldRebuildCryptoBalanceAndAveragePrice()
    {
        using var context = CreateContext();
        var account = new Account("Current", 1, EAccountType.Exchange, "Bybit", "UID-CURRENT");
        var asset = new CryptoAsset("Bitcoin", "Bitcoin", "BTC", 1);
        account.AddCryptoAsset(asset).IsSuccess.Should().BeTrue();
        context.Accounts.Add(account);
        await context.SaveChangesAsync();
        var sut = CreateService(context);

        await sut.ProcessOrderAsync(Order("buy-1", "Buy", "100", "1", "2026-07-01T00:00:00Z"), account, 1,
            "BybitBackfill", CancellationToken.None, applyCashBalance: false);
        await sut.ProcessOrderAsync(Order("sell-1", "Sell", "120", "0.1", "2026-07-10T00:00:00Z"), account, 1,
            "BybitBackfill", CancellationToken.None, applyCashBalance: false);
        await sut.ProcessOrderAsync(Order("sell-2", "Sell", "130", "0.1", "2026-07-20T00:00:00Z"), account, 1,
            "BybitBackfill", CancellationToken.None, applyCashBalance: false);
        await sut.ProcessOrderAsync(Order("buy-2", "Buy", "110", "0.1", "2026-07-30T00:00:00Z"), account, 1,
            "BybitBackfill", CancellationToken.None, applyCashBalance: false);

        account.Balance.Should().Be(0m);
        asset.Balance.Should().Be(0.9m);
        asset.TotalInvested.Should().Be(91m);
        asset.AveragePrice.Should().Be(91m / 0.9m);
        (await context.AccountTransactions.CountAsync()).Should().Be(4);
        asset.Transactions.Should().HaveCount(4);
    }

    [Fact]
    public async Task ProcessOrderAsync_WhenHistoricalImportFindsExistingOrder_ShouldNotApplyFeeDeltaToCashBalance()
    {
        using var context = CreateContext();
        var account = new Account("Current", 1, EAccountType.Exchange, "Bybit", "UID-CURRENT");
        var asset = new CryptoAsset("Bitcoin", "Bitcoin", "BTC", 1);
        account.AddCryptoAsset(asset).IsSuccess.Should().BeTrue();
        context.Accounts.Add(account);
        await context.SaveChangesAsync();
        var sut = CreateService(context);
        var order = Order("duplicate-historical-order", "Buy", "100", "1", "2026-07-01T00:00:00Z");

        await sut.ProcessOrderAsync(order, account, 1, "REST", CancellationToken.None);
        var cashAfterInitialImport = account.Balance;

        await sut.ProcessOrderAsync(order, account, 1, "BybitBackfill", CancellationToken.None,
            [new BybitExecutionData { OrderId = order.OrderId, ExecId = "historical-fee", ExecFee = "0.01", FeeCurrency = "USDT" }],
            applyCashBalance: false);

        account.Balance.Should().Be(cashAfterInitialImport);
        (await context.AccountTransactions.CountAsync()).Should().Be(1);
        asset.Transactions.Should().HaveCount(1);
    }

    [Fact]
    public async Task ProcessOrderAsync_WhenHistoricalSellIsTemporarilyUnfunded_ShouldReplayAfterEarlierBuy()
    {
        using var context = CreateContext();
        var account = new Account("Current", 1, EAccountType.Exchange, "Bybit", "UID-CURRENT");
        var asset = new CryptoAsset("Bitcoin", "Bitcoin", "BTC", 1);
        account.AddCryptoAsset(asset).IsSuccess.Should().BeTrue();
        context.Accounts.Add(account);
        await context.SaveChangesAsync();
        var sut = CreateService(context);

        await sut.ProcessOrderAsync(Order("future-buy", "Buy", "100", "1", "2026-08-01T00:00:00Z"), account, 1,
            "REST", CancellationToken.None, applyCashBalance: false);
        await sut.ProcessOrderAsync(Order("historical-sell", "Sell", "120", "1", "2026-07-02T00:00:00Z"), account, 1,
            "BybitBackfill", CancellationToken.None, applyCashBalance: false);
        await sut.ProcessOrderAsync(Order("historical-buy", "Buy", "100", "1", "2026-07-01T00:00:00Z"), account, 1,
            "BybitBackfill", CancellationToken.None, applyCashBalance: false);

        account.Balance.Should().Be(0m);
        asset.Balance.Should().Be(1m);
        asset.Transactions.Should().HaveCount(3);
    }

    [Fact]
    public async Task ProcessOrderAsync_WhenDuplicateHasMoreAccurateExecutionFee_ShouldReconcileExistingTransaction()
    {
        using var context = CreateContext();
        var account = new Account("Current", 1, EAccountType.Exchange, "Bybit", "UID-CURRENT");
        var asset = new CryptoAsset("Bitcoin", "Bitcoin", "BTC", 1);
        account.AddCryptoAsset(asset).IsSuccess.Should().BeTrue();
        context.Accounts.Add(account);
        await context.SaveChangesAsync();
        var sut = CreateService(context);
        await sut.ProcessOpeningBalanceAsync(account, 1, 100_000m, CancellationToken.None);
        var order = new BybitOrderData
        {
            OrderId = "order-fee-repair",
            Symbol = "BTCUSDT",
            Side = "Buy",
            OrderStatus = "Filled",
            AvgPrice = "50000",
            CumExecQty = "0.00004",
            CumExecFee = "0",
            CumFeeDetail = new Dictionary<string, string> { ["BTC"] = "0.00000003" },
            CreatedTime = "1790000000000"
        };

        await sut.ProcessOrderAsync(order, account, 1, "REST", CancellationToken.None);
        await sut.ProcessOrderAsync(order, account, 1, "REST", CancellationToken.None,
            [new BybitExecutionData { OrderId = order.OrderId, ExecId = "execution-repair", ExecFee = "0.000000025", FeeCurrency = "BTC" }]);

        var transaction = await context.AccountTransactions.SingleAsync(t => t.ExchangeTransactionId == order.OrderId);
        transaction.Fee.Should().Be(0.000000025m);
        transaction.FeeQuoteValue.Should().Be(0.00125m);
        transaction.ExchangeExecutionId.Should().Be("execution-repair");
        account.Balance.Should().Be(99_997.99875m);
    }

    [Fact]
    public async Task ProcessOrderAsync_WhenOrderHasManyExecutions_ShouldStoreOneExecutionId()
    {
        using var context = CreateContext();
        var account = new Account("Current", 1, EAccountType.Exchange, "Bybit", "UID-CURRENT");
        var asset = new CryptoAsset("Bitcoin", "Bitcoin", "BTC", 1);
        account.AddCryptoAsset(asset).IsSuccess.Should().BeTrue();
        context.Accounts.Add(account);
        await context.SaveChangesAsync();
        var sut = CreateService(context);
        var order = Order("many-executions", "Buy", "50000", "0.1", "2026-07-01T00:00:00Z");
        var executions = Enumerable.Range(1, 20)
            .Select(index => new BybitExecutionData
            {
                OrderId = order.OrderId,
                ExecId = $"execution-{index}",
                ExecFee = "0.0001",
                FeeCurrency = "BTC"
            })
            .ToList();

        var result = await sut.ProcessOrderAsync(order, account, 1, "BybitBackfill", CancellationToken.None, executions,
            applyCashBalance: false);

        result.Should().BeTrue();
        (await context.AccountTransactions.SingleAsync()).ExchangeExecutionId.Should().Be("execution-1");
        asset.Transactions.Single().ExchangeExecutionId.Should().Be("execution-1");
    }

    [Fact]
    public async Task ProcessDepositAsync_WhenDepositIsStablecoin_ShouldCreateFiatDepositLedgerTransaction()
    {
        using var context = CreateContext();
        var account = new Account("Bybit", 1, EAccountType.Exchange, "Bybit", "UID-001");
        context.Accounts.Add(account);
        await context.SaveChangesAsync();
        var sut = CreateService(context);
        var deposit = new BybitDepositWithdrawalRow
        {
            Coin = "USDT",
            Amount = "500.25",
            Status = "3",
            TxId = "deposit-1",
            SuccessAt = "2026-09-08T12:00:00Z"
        };

        var result = await sut.ProcessDepositAsync(deposit, account, 1, CancellationToken.None);

        result.Should().BeTrue();
        account.Balance.Should().Be(500.25m);
        account.TotalDeposited().Should().Be(500.25m);
        account.CryptoAssets.Should().BeEmpty();
        var transaction = await context.AccountTransactions.SingleAsync();
        transaction.TransactionType.Should().Be(EAccountTransactionType.DepositFiat);
        transaction.Amount.Should().Be(500.25m);
        transaction.ExchangeTransactionId.Should().Be("deposit-1");
    }

    [Fact]
    public async Task ProcessWithdrawalAsync_WhenWithdrawalIsStablecoin_ShouldCreateCashWithdrawalLedgerTransaction()
    {
        using var context = CreateContext();
        var account = new Account("Bybit", 1, EAccountType.Exchange, "Bybit", "UID-001");
        context.Accounts.Add(account);
        await context.SaveChangesAsync();
        var sut = CreateService(context);
        await sut.ProcessOpeningBalanceAsync(account, 1, 1_000m, CancellationToken.None);
        var withdrawal = new BybitDepositWithdrawalRow
        {
            Coin = "USDC",
            Amount = "125.50",
            Status = "success",
            TxId = "withdrawal-1",
            WithdrawFee = "1",
            SuccessAt = "2026-09-08T12:00:00Z",
            CreateTime = "1790000000000"
        };

        var result = await sut.ProcessWithdrawalAsync(withdrawal, account, 1, CancellationToken.None);

        result.Should().BeTrue();
        account.Balance.Should().Be(874.50m);
        account.TotalDeposited().Should().Be(-125.50m);
        account.CryptoAssets.Should().BeEmpty();
        var transaction = await context.AccountTransactions.SingleAsync(t => t.ExchangeTransactionId == "withdrawal-1");
        transaction.TransactionType.Should().Be(EAccountTransactionType.WithdrawToBank);
        transaction.Amount.Should().Be(125.50m);
    }

    [Fact]
    public async Task ProcessDepositAsync_WhenSameTxIdExistsOnAnotherAccount_ShouldStillImportIt()
    {
        // An on-chain transfer between two users (or two of a user's accounts) shares one txID: a withdrawal on one
        // account and a deposit on the other. Each account must record its own side.
        using var context = CreateContext();
        var sender = new Account("Sender", 1, EAccountType.Exchange, "Bybit", "UID-001");
        var receiver = new Account("Receiver", 2, EAccountType.Exchange, "Bybit", "UID-002");
        context.Accounts.AddRange(sender, receiver);
        await context.SaveChangesAsync();
        var sut = CreateService(context);
        await sut.ProcessWithdrawalAsync(new BybitDepositWithdrawalRow
        {
            Coin = "USDT", Amount = "100", Status = "success", TxId = "shared-tx", WithdrawId = "w-1", WithdrawFee = "0", CreateTime = "1790000000000"
        }, sender, 1, CancellationToken.None, applyCashBalance: false);

        var result = await sut.ProcessDepositAsync(new BybitDepositWithdrawalRow
        {
            Coin = "USDT", Amount = "100", Status = "3", TxId = "shared-tx", Id = "d-1", SuccessAt = "1790000060000"
        }, receiver, 2, CancellationToken.None, applyCashBalance: false);

        result.Should().BeTrue();
        (await context.AccountTransactions.CountAsync(t => t.ExchangeTransactionId == "shared-tx")).Should().Be(2);
        receiver.TotalDeposited().Should().Be(100m);
    }

    [Fact]
    public async Task ProcessWithdrawalAsync_WhenTxIdIsEmpty_ShouldUseBybitWithdrawIdAsKey()
    {
        // Bybit returns an empty txID for some withdrawals; before, all of them collided on "".
        using var context = CreateContext();
        var account = new Account("Bybit", 1, EAccountType.Exchange, "Bybit", "UID-001");
        context.Accounts.Add(account);
        await context.SaveChangesAsync();
        var sut = CreateService(context);

        foreach (var id in new[] { "w-1", "w-2" })
        {
            (await sut.ProcessWithdrawalAsync(new BybitDepositWithdrawalRow
            {
                Coin = "USDT", Amount = "10", Status = "success", TxId = "", WithdrawId = id, WithdrawFee = "0", CreateTime = "1790000000000"
            }, account, 1, CancellationToken.None, applyCashBalance: false)).Should().BeTrue();
        }

        var keys = await context.AccountTransactions.Select(t => t.ExchangeTransactionId).ToListAsync();
        keys.Should().BeEquivalentTo(["bybit-withdraw-w-1", "bybit-withdraw-w-2"]);
    }

    [Fact]
    public async Task ProcessDepositAsync_WhenCalledTwiceForTheSameRecord_ShouldNotDuplicate()
    {
        using var context = CreateContext();
        var account = new Account("Bybit", 1, EAccountType.Exchange, "Bybit", "UID-001");
        context.Accounts.Add(account);
        await context.SaveChangesAsync();
        var sut = CreateService(context);
        var deposit = new BybitDepositWithdrawalRow { Coin = "USDT", Amount = "50", Status = "3", TxId = "", Id = "d-9", SuccessAt = "1790000000000" };

        await sut.ProcessDepositAsync(deposit, account, 1, CancellationToken.None, applyCashBalance: false);
        await sut.ProcessDepositAsync(deposit, account, 1, CancellationToken.None, applyCashBalance: false);

        (await context.AccountTransactions.CountAsync()).Should().Be(1);
        (await context.AccountTransactions.SingleAsync()).ExchangeTransactionId.Should().Be("bybit-deposit-d-9");
    }

    [Fact]
    public async Task ProcessOrderAsync_WhenCoinMarketCapFails_ShouldThrowSoTheSyncRetries()
    {
        // A CoinMarketCap outage is temporary: the order must not be reported as an unknown coin and skipped.
        using var context = CreateContext();
        var account = new Account("Bybit", 1, EAccountType.Exchange, "Bybit", "UID-001");
        context.Accounts.Add(account);
        await context.SaveChangesAsync();
        var coinMarketCap = new Mock<ICoinMarketCapService>();
        coinMarketCap.Setup(c => c.GetQuoteBySymbol(It.IsAny<string>())).ThrowsAsync(new HttpRequestException("CoinMarketCap unavailable"));
        var sut = CreateService(context, coinMarketCap: coinMarketCap.Object);

        var act = () => sut.ProcessOrderAsync(NewOrder("order-1", "NEWCOINUSDT"), account, 1, "RestPoll", CancellationToken.None, null, applyCashBalance: false);

        await act.Should().ThrowAsync<HttpRequestException>();
    }

    [Fact]
    public async Task ProcessOrderAsync_WhenCoinMarketCapDoesNotKnowTheCoin_ShouldReturnFalse()
    {
        using var context = CreateContext();
        var account = new Account("Bybit", 1, EAccountType.Exchange, "Bybit", "UID-001");
        context.Accounts.Add(account);
        await context.SaveChangesAsync();
        var coinMarketCap = new Mock<ICoinMarketCapService>();
        coinMarketCap.Setup(c => c.GetQuoteBySymbol(It.IsAny<string>()))
            .ReturnsAsync(new GetQuoteResponse(new Status(0, null), new Dictionary<string, Coin>()));
        var sut = CreateService(context, coinMarketCap: coinMarketCap.Object);

        var result = await sut.ProcessOrderAsync(NewOrder("order-1", "NEWCOINUSDT"), account, 1, "RestPoll", CancellationToken.None, null, applyCashBalance: false);

        result.Should().BeFalse();
    }

    [Fact]
    public async Task ProcessOrderAsync_WhenSymbolExistsInCryptosCatalog_ShouldCreateAssetWithoutCallingCoinMarketCap()
    {
        using var context = CreateContext();
        context.Cryptos.Add(new Crypto("BNB", "BNB", "", 1839));
        var account = new Account("Bybit", 1, EAccountType.Exchange, "Bybit", "UID-001");
        context.Accounts.Add(account);
        await context.SaveChangesAsync();
        var coinMarketCap = new Mock<ICoinMarketCapService>();
        var sut = CreateService(context, coinMarketCap: coinMarketCap.Object);

        var result = await sut.ProcessOrderAsync(NewOrder("order-bnb-1", "BNBUSDT"), account, 1, "RestPoll", CancellationToken.None, null, applyCashBalance: false);

        result.Should().BeTrue();
        account.CryptoAssets.Should().ContainSingle(asset => asset.Symbol == "BNB" && asset.CoinMarketCapId == 1839);
        coinMarketCap.Verify(c => c.GetQuoteBySymbol(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task ProcessOrderAsync_WhenSymbolOnlyExistsOnAnotherAccount_ShouldNotReuseUnverifiedMetadata()
    {
        using var context = CreateContext();
        var otherAccount = new Account("Manual", 2, EAccountType.Manual);
        otherAccount.AddCryptoAsset(new CryptoAsset("USD", "BNB", "BNB", 999999)).IsSuccess.Should().BeTrue();
        var account = new Account("Bybit", 1, EAccountType.Exchange, "Bybit", "UID-001");
        context.Accounts.AddRange(otherAccount, account);
        await context.SaveChangesAsync();
        var coinMarketCap = new Mock<ICoinMarketCapService>();
        coinMarketCap.Setup(c => c.GetQuoteBySymbol("BNB"))
            .ReturnsAsync(new GetQuoteResponse(
                new Status(0, null),
                new Dictionary<string, Coin>
                {
                    ["BNB"] = new Coin(1839, "BNB", "BNB", DateTime.UtcNow, new Quote(new USD(650m, DateTime.UtcNow, 0)))
                }));
        var sut = CreateService(context, coinMarketCap: coinMarketCap.Object);

        var result = await sut.ProcessOrderAsync(NewOrder("order-bnb-2", "BNBUSDT"), account, 1, "RestPoll", CancellationToken.None, null, applyCashBalance: false);

        result.Should().BeTrue();
        var created = account.CryptoAssets.Should().ContainSingle(asset => asset.Symbol == "BNB").Subject;
        created.CoinMarketCapId.Should().Be(1839);
        created.CryptoCurrency.Should().Be("BNB");
        coinMarketCap.Verify(c => c.GetQuoteBySymbol("BNB"), Times.Once);
    }

    [Fact]
    public async Task ProcessDepositAsync_WhenCoinIsFiatLikeBrl_ShouldSkipWithoutCallingCoinMarketCap()
    {
        using var context = CreateContext();
        var account = new Account("Bybit", 1, EAccountType.Exchange, "Bybit", "UID-001");
        context.Accounts.Add(account);
        await context.SaveChangesAsync();
        var coinMarketCap = new Mock<ICoinMarketCapService>();
        var sut = CreateService(context, coinMarketCap: coinMarketCap.Object);
        var deposit = new BybitDepositWithdrawalRow { Coin = "BRL", Amount = "100", Status = "3", TxId = "pix-1", SuccessAt = "1790000000000" };

        var result = await sut.ProcessDepositAsync(deposit, account, 1, CancellationToken.None, applyCashBalance: false);

        result.Should().BeFalse();
        account.CryptoAssets.Should().BeEmpty();
        coinMarketCap.Verify(c => c.GetQuoteBySymbol(It.IsAny<string>()), Times.Never);
    }

    [Theory]
    [InlineData("BTCBRL")]
    [InlineData("ETHBTC")]
    public async Task ProcessOrderAsync_WhenPairIsNotQuotedInUsd_ShouldNotImportIt(string symbol)
    {
        // Prices of non-USD pairs are in the quote currency (BRL, BTC); storing them as USD distorts cost and gains.
        using var context = CreateContext();
        var account = new Account("Bybit", 1, EAccountType.Exchange, "Bybit", "UID-001");
        account.AddCryptoAsset(new CryptoAsset("Ethereum", "Ethereum", "ETH", 1027)).IsSuccess.Should().BeTrue();
        account.AddCryptoAsset(new CryptoAsset("Bitcoin", "Bitcoin", "BTC", 1)).IsSuccess.Should().BeTrue();
        context.Accounts.Add(account);
        await context.SaveChangesAsync();
        var sut = CreateService(context);

        var result = await sut.ProcessOrderAsync(NewOrder("order-1", symbol), account, 1, "RestPoll", CancellationToken.None, null, applyCashBalance: false);

        result.Should().BeFalse();
        (await context.CryptoTransactions.CountAsync()).Should().Be(0);
    }

    [Theory]
    [InlineData("BTCUSDT")]
    [InlineData("BTCUSDC")]
    public async Task ProcessOrderAsync_WhenPairIsQuotedInUsd_ShouldImportIt(string symbol)
    {
        using var context = CreateContext();
        var account = new Account("Bybit", 1, EAccountType.Exchange, "Bybit", "UID-001");
        account.AddCryptoAsset(new CryptoAsset("Bitcoin", "Bitcoin", "BTC", 1)).IsSuccess.Should().BeTrue();
        context.Accounts.Add(account);
        await context.SaveChangesAsync();
        var sut = CreateService(context);

        var result = await sut.ProcessOrderAsync(NewOrder("order-1", symbol), account, 1, "RestPoll", CancellationToken.None, null, applyCashBalance: false);

        result.Should().BeTrue();
        (await context.CryptoTransactions.CountAsync()).Should().Be(1);
    }

    private static BybitOrderData NewOrder(string orderId, string symbol) => new()
    {
        OrderId = orderId,
        Symbol = symbol,
        Side = "Buy",
        OrderStatus = "Filled",
        AvgPrice = "1",
        CumExecQty = "1",
        CumExecFee = "0",
        CreatedTime = "1790000000000"
    };

    [Fact]
    public async Task ProcessInternalTransferAsync_WhenAmountCannotBeParsed_ShouldLogTheFailureByTransferId()
    {
        // A skipped transfer advances the checkpoint, so it must be identifiable in the sync logs.
        using var context = CreateContext();
        var account = new Account("Sub", 1, EAccountType.Exchange, "Bybit", "UID-001");
        context.Accounts.Add(account);
        await context.SaveChangesAsync();
        var blob = new Mock<IBlobStorageService>();
        blob.Setup(service => service.AppendLogAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<SyncLogEntry>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var sut = CreateService(context, blob.Object);

        var result = await sut.ProcessInternalTransferAsync(BadTransfer(toMemberId: "UID-001"), account, 1, CancellationToken.None, applyCashBalance: false);

        result.Should().BeFalse();
        blob.Verify(service => service.AppendLogAsync(It.IsAny<string>(), It.IsAny<string>(),
            It.Is<SyncLogEntry>(entry => entry.Status == "Failed" && entry.OrderId == "transfer-bad" && entry.AccountId == account.Id),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ProcessInternalTransferAsync_WhenTransferDoesNotInvolveTheAccount_ShouldIgnoreItEvenIfMalformed()
    {
        // A malformed transfer between two other accounts must not be reported as a skipped item here.
        using var context = CreateContext();
        var account = new Account("Sub", 1, EAccountType.Exchange, "Bybit", "UID-001");
        context.Accounts.Add(account);
        await context.SaveChangesAsync();
        var blob = new Mock<IBlobStorageService>();
        var sut = CreateService(context, blob.Object);

        var result = await sut.ProcessInternalTransferAsync(BadTransfer(toMemberId: "UID-OTHER"), account, 1, CancellationToken.None, applyCashBalance: false);

        result.Should().BeTrue();
        blob.Verify(service => service.AppendLogAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<SyncLogEntry>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static BybitInternalTransferRow BadTransfer(string toMemberId) => new()
    {
        TransferId = "transfer-bad",
        Coin = "USDT",
        Amount = "not-a-number",
        FromAccountType = "UNIFIED",
        FromMemberId = "UID-MASTER",
        ToAccountType = "UNIFIED",
        ToMemberId = toMemberId,
        Timestamp = "1790000000000"
    };

    [Fact]
    public async Task ProcessInternalTransferAsync_WhenAccountReceivesStablecoin_ShouldCreateTransferInLedgerTransaction()
    {
        using var context = CreateContext();
        var account = new Account("Sub", 1, EAccountType.Exchange, "Bybit", "UID-001");
        context.Accounts.Add(account);
        await context.SaveChangesAsync();
        var sut = CreateService(context);
        var transfer = new BybitInternalTransferRow
        {
            TransferId = "transfer-1",
            Coin = "USDT",
            Amount = "250.50",
            FromAccountType = "FUND",
            ToAccountType = "UNIFIED",
            ToMemberId = "UID-001",
            Timestamp = "1790000000000"
        };

        var result = await sut.ProcessInternalTransferAsync(transfer, account, 1, CancellationToken.None);

        result.Should().BeTrue();
        account.Balance.Should().Be(250.50m);
        account.TotalDeposited().Should().Be(250.50m);
        var transaction = await context.AccountTransactions.SingleAsync();
        transaction.TransactionType.Should().Be(EAccountTransactionType.TransferIn);
        transaction.ExchangeTransactionId.Should().Be($"bybit-internal-transfer-{transfer.TransferId}-in-{account.Id}");
    }

    [Fact]
    public async Task ProcessInternalTransferAsync_WhenAccountSendsStablecoin_ShouldCreateTransferOutLedgerTransaction()
    {
        using var context = CreateContext();
        var account = new Account("Sub", 1, EAccountType.Exchange, "Bybit", "UID-001");
        context.Accounts.Add(account);
        await context.SaveChangesAsync();
        var sut = CreateService(context);
        await sut.ProcessOpeningBalanceAsync(account, 1, 1_000m, CancellationToken.None);
        var transfer = new BybitInternalTransferRow
        {
            TransferId = "transfer-2",
            Coin = "USDC",
            Amount = "125.50",
            FromAccountType = "UNIFIED",
            ToAccountType = "FUND",
            FromMemberId = "UID-001",
            Timestamp = "1790000000000"
        };

        var result = await sut.ProcessInternalTransferAsync(transfer, account, 1, CancellationToken.None);

        result.Should().BeTrue();
        account.Balance.Should().Be(874.50m);
        account.TotalDeposited().Should().Be(-125.50m);
        var transaction = await context.AccountTransactions.SingleAsync(t => t.ExchangeTransactionId == $"bybit-internal-transfer-{transfer.TransferId}-out-{account.Id}");
        transaction.TransactionType.Should().Be(EAccountTransactionType.TransferOut);
        transaction.Amount.Should().Be(125.50m);
    }

    [Fact]
    public async Task ProcessInternalTransferAsync_WhenFundTransferTargetsSubaccount_ShouldCreateTransferInLedgerTransaction()
    {
        using var context = CreateContext();
        var account = new Account("Sub", 1, EAccountType.Exchange, "Bybit", "UID-001");
        context.Accounts.Add(account);
        await context.SaveChangesAsync();
        var sut = CreateService(context);
        var transfer = new BybitInternalTransferRow
        {
            TransferId = "transfer-fund-1",
            Coin = "USDC",
            Amount = "10",
            FromAccountType = "FUND",
            ToAccountType = "FUND",
            ToMemberId = "UID-001",
            Timestamp = "1790000000000"
        };

        var result = await sut.ProcessInternalTransferAsync(transfer, account, 1, CancellationToken.None);

        result.Should().BeTrue();
        account.Balance.Should().Be(10m);
        var transaction = await context.AccountTransactions.SingleAsync();
        transaction.TransactionType.Should().Be(EAccountTransactionType.TransferIn);
        transaction.ExchangeTransactionId.Should().Be($"bybit-internal-transfer-{transfer.TransferId}-in-{account.Id}");
    }

    [Fact]
    public async Task ProcessInternalTransferAsync_WhenCalledTwice_ShouldNotDuplicateTransaction()
    {
        using var context = CreateContext();
        var account = new Account("Sub", 1, EAccountType.Exchange, "Bybit", "UID-001");
        context.Accounts.Add(account);
        await context.SaveChangesAsync();
        var sut = CreateService(context);
        var transfer = new BybitInternalTransferRow
        {
            TransferId = "transfer-3",
            Coin = "USDT",
            Amount = "50",
            ToAccountType = "UNIFIED",
            ToMemberId = "UID-001",
            Timestamp = "1790000000000"
        };

        var first = await sut.ProcessInternalTransferAsync(transfer, account, 1, CancellationToken.None);
        var second = await sut.ProcessInternalTransferAsync(transfer, account, 1, CancellationToken.None);

        first.Should().BeTrue();
        second.Should().BeTrue();
        account.Balance.Should().Be(50m);
        (await context.AccountTransactions.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task ProcessInternalTransferAsync_WhenTransferOnlyMovesBetweenWallets_ShouldNotChangeAccountBalance()
    {
        using var context = CreateContext();
        var account = new Account("Sub", 1, EAccountType.Exchange, "Bybit", "UID-001");
        context.Accounts.Add(account);
        await context.SaveChangesAsync();
        var sut = CreateService(context);
        await sut.ProcessOpeningBalanceAsync(account, 1, 100m, CancellationToken.None);
        var transfer = new BybitInternalTransferRow
        {
            TransferId = "wallet-move-1",
            Coin = "USDT",
            Amount = "25",
            FromAccountType = "FUND",
            FromMemberId = "UID-001",
            ToAccountType = "UNIFIED",
            ToMemberId = "UID-001",
            Timestamp = "1790000000000"
        };

        var result = await sut.ProcessInternalTransferAsync(transfer, account, 1, CancellationToken.None);

        result.Should().BeTrue();
        account.Balance.Should().Be(100m);
        (await context.AccountTransactions.CountAsync()).Should().Be(1);
    }

    [Fact]
    public void ExtractBaseSymbol_WhenBrazilianRealIsQuoteCurrency_ShouldReturnUsdt()
    {
        BybitOrderSyncService.ExtractBaseSymbol("USDTBRL", ["USDT", "USDC", "BRL"])
            .Should().Be("USDT");
    }

    private static DataContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<DataContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new DataContext(options);
    }

    private static BybitOrderData Order(string orderId, string side, string price, string quantity, string createdTime)
        => new()
        {
            OrderId = orderId,
            Symbol = "BTCUSDT",
            Side = side,
            OrderStatus = "Filled",
            AvgPrice = price,
            CumExecQty = quantity,
            CumExecFee = "0",
            CreatedTime = DateTimeOffset.Parse(createdTime).ToUnixTimeMilliseconds().ToString()
        };

    private static BybitOrderSyncService CreateService(DataContext context, IBlobStorageService? blobStorageOverride = null, ICoinMarketCapService? coinMarketCap = null)
    {
        var transactionService = new TransactionService([
            new FiatDepositTransaction(Mock.Of<ILogger<FiatDepositTransaction>>()),
            new WithdrawDepositTransaction(Mock.Of<ILogger<WithdrawDepositTransaction>>()),
            new TransferInTransaction(Mock.Of<ILogger<TransferInTransaction>>()),
            new TransferOutTransaction(Mock.Of<ILogger<TransferOutTransaction>>()),
            new BuyTransaction(Mock.Of<ILogger<BuyTransaction>>()),
            new SellTransaction(Mock.Of<ILogger<SellTransaction>>())
        ]);
        var blobStorage = blobStorageOverride;
        if (blobStorage is null)
        {
            var blobStorageMock = new Mock<IBlobStorageService>();
            blobStorageMock.Setup(x => x.AppendLogAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            blobStorage = blobStorageMock.Object;
        }

        return new BybitOrderSyncService(
            coinMarketCap ?? Mock.Of<ICoinMarketCapService>(),
            transactionService,
            blobStorage,
            Options.Create(new AzureStorageSettings()),
            context,
            Mock.Of<ILogger<BybitOrderSyncService>>());
    }
}
