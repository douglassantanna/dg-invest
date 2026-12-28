using System.Text.Json;
using api.CoinMarketCap;
using api.CoinMarketCap.Service;
using api.Controllers;
using api.Cryptos.Models;
using api.Cryptos.TransactionStrategies;
using api.Cryptos.TransactionStrategies.Contracts;
using api.Cryptos.TransactionStrategies.Transactions;
using api.Data;
using api.Exchanges.Commands;
using api.Models.Cryptos;
using api.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;

namespace unit_tests.ExchangesTests.Commands;

public class ImportBybitDcaBotOrdersCommandHandlerTests
{
    [Fact]
    public async Task Handle_WithAutoDepositEnabled_DepositsSumAtEarliestBuyDateAndImportsChronologically()
    {
        await using var context = CreateContext();
        var account = await SeedManualAccountAsync(context);
        context.Cryptos.Add(new Crypto("Bitcoin", "BTC", string.Empty, 1));
        await context.SaveChangesAsync();

        var handler = CreateHandler(context);
        var orders = new[]
        {
            // Intentionally reverse chronological (as Bybit returns them)
            Order("115", "BUY", 1792879807, "BTCUSDT", "80459.5", "0.001242", "99.930699", "USDT", "BTC"),
            Order("114", "BUY", 1792793407, "BTCUSDT", "81336.5", "0.001229", "99.9625585", "USDT", "BTC"),
        };

        var result = await handler.Handle(
            new ImportBybitDcaBotOrdersCommand(account.UserId, account.Id, orders, AutoDeposit: true),
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue(result.Message);
        var data = result.Data.Should().BeOfType<ImportBybitDcaBotOrdersResult>().Subject;
        var expectedTotal = (0.001242m * 80459.5m) + (0.001229m * 81336.5m);
        var expectedFirstDate = DateTimeOffset.FromUnixTimeSeconds(1792793407).UtcDateTime;

        data.ImportedCount.Should().Be(2);
        data.DuplicateCount.Should().Be(0);
        data.SkippedCount.Should().Be(0);
        data.AutoDepositedAmount.Should().Be(expectedTotal);
        data.AutoDepositDate.Should().Be(expectedFirstDate);
        data.TotalInvestedImported.Should().Be(expectedTotal);
        data.AccountBalanceAfter.Should().Be(0m);

        var reloaded = await context.Accounts
            .Include(a => a.CryptoAssets).ThenInclude(c => c.Transactions)
            .Include(a => a.AccountTransactions)
            .SingleAsync(a => a.Id == account.Id);

        reloaded.Balance.Should().Be(0m);
        reloaded.TotalDeposited().Should().Be(expectedTotal);

        var depositTx = reloaded.AccountTransactions.Single(t => t.TransactionType == EAccountTransactionType.DepositFiat);
        depositTx.Amount.Should().Be(expectedTotal);
        depositTx.Date.Should().Be(expectedFirstDate);

        var btc = reloaded.CryptoAssets.Single(c => c.Symbol == "BTC");
        btc.Balance.Should().Be(0.002471m);
        btc.TotalInvested.Should().Be(expectedTotal);
        btc.Transactions.Should().HaveCount(2);
    }

    [Fact]
    public async Task Handle_WithAutoDepositAndPartialExistingBalance_DepositsOnlyShortfall()
    {
        await using var context = CreateContext();
        var account = await SeedManualAccountAsync(context, initialBalance: 50m);
        context.Cryptos.Add(new Crypto("Bitcoin", "BTC", string.Empty, 1));
        await context.SaveChangesAsync();

        var handler = CreateHandler(context);
        var orders = new[]
        {
            Order("115", "BUY", 1792879807, "BTCUSDT", "80000", "0.001", "80", "USDT", "BTC"),
        };

        var result = await handler.Handle(
            new ImportBybitDcaBotOrdersCommand(account.UserId, account.Id, orders, AutoDeposit: true),
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue(result.Message);
        var data = result.Data.Should().BeOfType<ImportBybitDcaBotOrdersResult>().Subject;
        data.AutoDepositedAmount.Should().Be(30m);
        data.AccountBalanceAfter.Should().Be(0m);

        var reloaded = await context.Accounts.Include(a => a.AccountTransactions).SingleAsync(a => a.Id == account.Id);
        reloaded.Balance.Should().Be(0m);
        reloaded.TotalDeposited().Should().Be(80m);
    }

    [Fact]
    public async Task Handle_WithAutoDepositDisabledAndInsufficientBalance_Returns400AndPersistsNothing()
    {
        await using var context = CreateContext();
        var account = await SeedManualAccountAsync(context, initialBalance: 50m);
        context.Cryptos.Add(new Crypto("Bitcoin", "BTC", string.Empty, 1));
        await context.SaveChangesAsync();

        var handler = CreateHandler(context);
        var orders = new[]
        {
            Order("115", "BUY", 1792879807, "BTCUSDT", "80000", "0.001", "80", "USDT", "BTC"),
        };

        var result = await handler.Handle(
            new ImportBybitDcaBotOrdersCommand(account.UserId, account.Id, orders, AutoDeposit: false),
            CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.Data.Should().Be(400);
        result.Message.Should().Contain("Insufficient");

        var reloaded = await context.Accounts
            .Include(a => a.CryptoAssets)
            .Include(a => a.AccountTransactions)
            .SingleAsync(a => a.Id == account.Id);
        reloaded.Balance.Should().Be(50m);
        reloaded.CryptoAssets.Should().BeEmpty();
        reloaded.AccountTransactions.Should().HaveCount(1); // Only initial deposit
    }

    [Fact]
    public async Task Handle_WhenReimportingSameOrders_SkipsDuplicatesWithoutDoubleDepositing()
    {
        await using var context = CreateContext();
        var account = await SeedManualAccountAsync(context);
        context.Cryptos.Add(new Crypto("Bitcoin", "BTC", string.Empty, 1));
        await context.SaveChangesAsync();

        var handler = CreateHandler(context);
        var firstBatch = new[]
        {
            Order("115", "BUY", 1792879807, "BTCUSDT", "80000", "0.001", "80", "USDT", "BTC"),
            Order("114", "BUY", 1792793407, "BTCUSDT", "81000", "0.001", "81", "USDT", "BTC"),
        };

        var firstResult = await handler.Handle(
            new ImportBybitDcaBotOrdersCommand(account.UserId, account.Id, firstBatch, AutoDeposit: true),
            CancellationToken.None);
        firstResult.IsSuccess.Should().BeTrue();

        // Re-import overlapping batch + 1 new order + duplicate within same batch
        var secondBatch = new[]
        {
            Order("116", "BUY", 1792966207, "BTCUSDT", "82000", "0.001", "82", "USDT", "BTC"),
            Order("116", "BUY", 1792966207, "BTCUSDT", "82000", "0.001", "82", "USDT", "BTC"),
            Order("115", "BUY", 1792879807, "BTCUSDT", "80000", "0.001", "80", "USDT", "BTC"),
        };

        var secondResult = await handler.Handle(
            new ImportBybitDcaBotOrdersCommand(account.UserId, account.Id, secondBatch, AutoDeposit: true),
            CancellationToken.None);

        secondResult.IsSuccess.Should().BeTrue(secondResult.Message);
        var data = secondResult.Data.Should().BeOfType<ImportBybitDcaBotOrdersResult>().Subject;
        data.ImportedCount.Should().Be(1);
        data.DuplicateCount.Should().Be(2);
        data.AutoDepositedAmount.Should().Be(82m);
        data.AccountBalanceAfter.Should().Be(0m);

        var btc = await context.CryptoAssets.Include(c => c.Transactions).SingleAsync();
        btc.Balance.Should().Be(0.003m);
        btc.TotalInvested.Should().Be(243m);
        btc.Transactions.Should().HaveCount(3);
    }

    [Fact]
    public async Task Handle_WhenAllOrdersAreDuplicates_ReturnsZeroImportedAndCreatesNoDeposit()
    {
        await using var context = CreateContext();
        var account = await SeedManualAccountAsync(context);
        context.Cryptos.Add(new Crypto("Bitcoin", "BTC", string.Empty, 1));
        await context.SaveChangesAsync();

        var handler = CreateHandler(context);
        var orders = new[]
        {
            Order("115", "BUY", 1792879807, "BTCUSDT", "80000", "0.001", "80", "USDT", "BTC"),
        };

        await handler.Handle(new ImportBybitDcaBotOrdersCommand(account.UserId, account.Id, orders, AutoDeposit: true), CancellationToken.None);
        var secondResult = await handler.Handle(new ImportBybitDcaBotOrdersCommand(account.UserId, account.Id, orders, AutoDeposit: true), CancellationToken.None);

        secondResult.IsSuccess.Should().BeTrue();
        var data = secondResult.Data.Should().BeOfType<ImportBybitDcaBotOrdersResult>().Subject;
        data.ImportedCount.Should().Be(0);
        data.DuplicateCount.Should().Be(1);
        data.AutoDepositedAmount.Should().Be(0m);
        data.AutoDepositDate.Should().BeNull();
    }

    [Fact]
    public async Task Handle_WhenAccountIsExchangeSynced_Returns400AndRejectsImport()
    {
        await using var context = CreateContext();
        var exchangeAccount = new Account("Bybit Master", 1, EAccountType.Exchange, "Bybit", "UID-1");
        context.Accounts.Add(exchangeAccount);
        await context.SaveChangesAsync();

        var handler = CreateHandler(context);
        var orders = new[]
        {
            Order("115", "BUY", 1792879807, "BTCUSDT", "80000", "0.001", "80", "USDT", "BTC"),
        };

        var result = await handler.Handle(
            new ImportBybitDcaBotOrdersCommand(exchangeAccount.UserId, exchangeAccount.Id, orders, AutoDeposit: true),
            CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.Data.Should().Be(400);
        result.Message.Should().Contain("manual");
    }

    [Fact]
    public async Task Handle_WhenAccountDoesNotExistOrBelongsToAnotherUser_Returns404()
    {
        await using var context = CreateContext();
        var account = await SeedManualAccountAsync(context, userId: 1);

        var handler = CreateHandler(context);
        var orders = new[]
        {
            Order("115", "BUY", 1792879807, "BTCUSDT", "80000", "0.001", "80", "USDT", "BTC"),
        };

        var result = await handler.Handle(
            new ImportBybitDcaBotOrdersCommand(UserId: 999, account.Id, orders, AutoDeposit: true),
            CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.Data.Should().Be(404);
    }

    [Fact]
    public async Task Handle_WhenOrderHasNonUsdQuoteCoin_SkipsItAndImportsValidOrders()
    {
        await using var context = CreateContext();
        var account = await SeedManualAccountAsync(context);
        context.Cryptos.Add(new Crypto("Bitcoin", "BTC", string.Empty, 1));
        await context.SaveChangesAsync();

        var handler = CreateHandler(context);
        var orders = new[]
        {
            Order("115", "BUY", 1792879807, "BTCUSDT", "80000", "0.001", "80", "USDT", "BTC"),
            Order("114", "BUY", 1792793407, "BTCBRL", "480000", "0.001", "480", "BRL", "BTC"),
        };

        var result = await handler.Handle(
            new ImportBybitDcaBotOrdersCommand(account.UserId, account.Id, orders, AutoDeposit: true),
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue(result.Message);
        var data = result.Data.Should().BeOfType<ImportBybitDcaBotOrdersResult>().Subject;
        data.ImportedCount.Should().Be(1);
        data.SkippedCount.Should().Be(1);
        data.SkippedReasons.Should().ContainSingle(r => r.Contains("BRL"));
        data.AutoDepositedAmount.Should().Be(80m);
    }

    [Fact]
    public async Task Handle_WhenCryptoNotInCatalog_FallsBackToCoinMarketCap()
    {
        await using var context = CreateContext();
        var account = await SeedManualAccountAsync(context);
        var cmcMock = new Mock<ICoinMarketCapService>();
        cmcMock.Setup(s => s.GetQuoteBySymbol("SOL"))
            .ReturnsAsync(new GetQuoteResponse(
                new Status(0, null),
                new Dictionary<string, Coin>
                {
                    ["SOL"] = new Coin(5426, "Solana", "SOL", DateTime.UtcNow, new Quote(new USD(150m, DateTime.UtcNow, 0)))
                }));

        var handler = CreateHandler(context, cmcMock.Object);
        var orders = new[]
        {
            Order("1", "BUY", 1792879807, "SOLUSDT", "150", "1", "150", "USDT", "SOL"),
        };

        var result = await handler.Handle(
            new ImportBybitDcaBotOrdersCommand(account.UserId, account.Id, orders, AutoDeposit: true),
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue(result.Message);
        var sol = await context.CryptoAssets.SingleAsync(c => c.Symbol == "SOL");
        sol.CoinMarketCapId.Should().Be(5426);
        sol.Balance.Should().Be(1m);
        sol.TotalInvested.Should().Be(150m);
    }

    [Fact]
    public void RequestDeserialization_SupportsRawBybitOrderHistoryJson()
    {
        const string rawBybitJson = """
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
              }
            ],
            "total": 17
          }
        }
        """;

        var request = JsonSerializer.Deserialize<ImportBybitDcaBotOrdersRequest>(
            rawBybitJson,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

        request.Should().NotBeNull();
        request!.AutoDeposit.Should().BeTrue();
        var orders = request.ResolvedOrders;
        orders.Should().ContainSingle();
        orders[0].InvestmentId.Should().Be("115");
        orders[0].Side.Should().Be("BUY");
        orders[0].ExecutionTime.Should().Be("1792879807");
        orders[0].Symbol.Should().Be("BTCUSDT");
        orders[0].AvgPrice.Should().Be("80459.5");
        orders[0].ExecutedQuantity.Should().Be("0.001242");
        orders[0].ExecutedAmount.Should().Be("99.930699");
        orders[0].QuoteCoin.Should().Be("USDT");
        orders[0].BaseCoin.Should().Be("BTC");
    }

    private static BybitDcaBotOrderDto Order(
        string investmentId,
        string side,
        long executionTime,
        string symbol,
        string avgPrice,
        string executedQuantity,
        string executedAmount,
        string quoteCoin,
        string baseCoin) =>
        new()
        {
            InvestmentId = investmentId,
            Side = side,
            ExecutionTime = executionTime.ToString(),
            Symbol = symbol,
            AvgPrice = avgPrice,
            ExecutedQuantity = executedQuantity,
            ExecutedAmount = executedAmount,
            QuoteCoin = quoteCoin,
            BaseCoin = baseCoin,
        };

    private static ImportBybitDcaBotOrdersCommandHandler CreateHandler(
        DataContext context,
        ICoinMarketCapService? cmcService = null)
    {
        var strategies = new ITransactionStrategy[]
        {
            new FiatDepositTransaction(Mock.Of<ILogger<FiatDepositTransaction>>()),
            new BuyTransaction(Mock.Of<ILogger<BuyTransaction>>()),
            new SellTransaction(Mock.Of<ILogger<SellTransaction>>()),
        };
        var transactionService = new TransactionService(strategies);
        return new ImportBybitDcaBotOrdersCommandHandler(
            context,
            transactionService,
            cmcService ?? Mock.Of<ICoinMarketCapService>(),
            Mock.Of<ILogger<ImportBybitDcaBotOrdersCommandHandler>>(),
            Options.Create(new CostBasisSettings { TransferCostPolicy = TransferCostPolicy.Proportional }));
    }

    private static async Task<Account> SeedManualAccountAsync(DataContext context, int userId = 1, decimal initialBalance = 0m)
    {
        var account = new Account("Bybit DCA Bot", userId, EAccountType.Manual);
        if (initialBalance > 0m)
        {
            var deposit = new FiatDepositTransaction(Mock.Of<ILogger<FiatDepositTransaction>>());
            deposit.ExecuteTransaction(account, new AccountTransaction(
                new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                EAccountTransactionType.DepositFiat,
                initialBalance,
                "Initial manual deposit"));
        }

        context.Accounts.Add(account);
        await context.SaveChangesAsync();
        return account;
    }

    private static DataContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<DataContext>()
            .UseInMemoryDatabase($"dca-bot-import-{Guid.NewGuid()}")
            .Options;
        return new DataContext(options);
    }
}
