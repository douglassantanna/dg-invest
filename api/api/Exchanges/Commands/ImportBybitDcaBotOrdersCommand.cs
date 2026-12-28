using System.Globalization;
using System.Text.Json.Serialization;
using api.CoinMarketCap.Service;
using api.Cryptos.Models;
using api.Cryptos.TransactionStrategies.Contracts;
using api.Data;
using api.Models.Cryptos;
using api.Shared;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace api.Exchanges.Commands;

public sealed class BybitDcaBotOrderDto
{
    [JsonPropertyName("investment_id")]
    public string InvestmentId { get; init; } = string.Empty;

    [JsonPropertyName("side")]
    public string Side { get; init; } = string.Empty;

    [JsonPropertyName("execution_time")]
    public string ExecutionTime { get; init; } = string.Empty;

    [JsonPropertyName("symbol")]
    public string Symbol { get; init; } = string.Empty;

    [JsonPropertyName("avg_price")]
    public string AvgPrice { get; init; } = string.Empty;

    [JsonPropertyName("executed_quantity")]
    public string ExecutedQuantity { get; init; } = string.Empty;

    [JsonPropertyName("executed_amount")]
    public string? ExecutedAmount { get; init; }

    [JsonPropertyName("quote_coin")]
    public string QuoteCoin { get; init; } = string.Empty;

    [JsonPropertyName("base_coin")]
    public string BaseCoin { get; init; } = string.Empty;
}

public sealed record ImportBybitDcaBotOrdersCommand(
    int UserId,
    int AccountId,
    IReadOnlyList<BybitDcaBotOrderDto> Orders,
    bool AutoDeposit = true) : IRequest<Response>;

public sealed record ImportBybitDcaBotOrdersResult(
    int ImportedCount,
    int DuplicateCount,
    int SkippedCount,
    decimal AutoDepositedAmount,
    DateTime? AutoDepositDate,
    decimal TotalInvestedImported,
    decimal AccountBalanceAfter,
    IReadOnlyList<string> SkippedReasons);

public sealed class ImportBybitDcaBotOrdersCommandHandler : IRequestHandler<ImportBybitDcaBotOrdersCommand, Response>
{
    private const string ExchangeLabel = "Bybit DCA Bot";
    private const int MaxOrderKeyLength = 100;

    private static readonly HashSet<string> SupportedQuoteCoins = new(StringComparer.OrdinalIgnoreCase)
    {
        "USDT",
        "USDC",
        "USD"
    };

    private readonly DataContext _context;
    private readonly ITransactionService _transactionService;
    private readonly ICoinMarketCapService _coinMarketCapService;
    private readonly ILogger<ImportBybitDcaBotOrdersCommandHandler> _logger;
    private readonly TransferCostPolicy _transferCostPolicy;

    public ImportBybitDcaBotOrdersCommandHandler(
        DataContext context,
        ITransactionService transactionService,
        ICoinMarketCapService coinMarketCapService,
        ILogger<ImportBybitDcaBotOrdersCommandHandler> logger,
        IOptions<CostBasisSettings>? costBasisSettings = null)
    {
        _context = context;
        _transactionService = transactionService;
        _coinMarketCapService = coinMarketCapService;
        _logger = logger;
        _transferCostPolicy = costBasisSettings?.Value.TransferCostPolicy ?? TransferCostPolicy.Legacy;
    }

    public async Task<Response> Handle(ImportBybitDcaBotOrdersCommand request, CancellationToken cancellationToken)
    {
        if (request.AccountId <= 0)
            return new Response("AccountId must be greater than zero.", false, 400);

        if (request.Orders is null || request.Orders.Count == 0)
            return new Response("At least one DCA Bot order is required.", false, 400);

        var account = await _context.Accounts
            .Include(a => a.CryptoAssets)
                .ThenInclude(c => c.Transactions)
            .Include(a => a.AccountTransactions)
            .FirstOrDefaultAsync(
                a => a.Id == request.AccountId && a.UserId == request.UserId && !a.IsDeleted,
                cancellationToken);

        if (account is null)
            return new Response("Account not found.", false, 404);

        if (account.AccountType != EAccountType.Manual)
        {
            return new Response(
                "Bybit DCA Bot import is only supported for manual accounts so exchange-synced balances are never distorted.",
                false,
                400);
        }

        var existingKeys = CollectExistingOrderKeys(account);
        var seenInBatch = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var skippedReasons = new List<string>();
        var parsedOrders = new List<ParsedDcaOrder>();
        var duplicateCount = 0;

        foreach (var raw in request.Orders)
        {
            if (!TryParseOrder(raw, out var parsed, out var error))
            {
                skippedReasons.Add(error!);
                continue;
            }

            if (existingKeys.Contains(parsed!.OrderKey) || !seenInBatch.Add(parsed.OrderKey))
            {
                duplicateCount++;
                continue;
            }

            parsedOrders.Add(parsed);
        }

        if (parsedOrders.Count == 0)
        {
            return new Response("ok", true, new ImportBybitDcaBotOrdersResult(
                ImportedCount: 0,
                DuplicateCount: duplicateCount,
                SkippedCount: skippedReasons.Count,
                AutoDepositedAmount: 0m,
                AutoDepositDate: null,
                TotalInvestedImported: 0m,
                AccountBalanceAfter: account.Balance,
                SkippedReasons: skippedReasons));
        }

        // Chronological order ensures earliest buy date is first and balance/cost replay is deterministic.
        var orderedBatch = parsedOrders
            .OrderBy(o => o.ExecutionDate)
            .ThenBy(o => o.InvestmentId, StringComparer.Ordinal)
            .ToList();

        var resolvedAssets = await ResolveAssetsAsync(account, orderedBatch, cancellationToken);
        var importableOrders = new List<ParsedDcaOrder>(orderedBatch.Count);
        foreach (var order in orderedBatch)
        {
            if (!resolvedAssets.ContainsKey(order.BaseCoin))
            {
                skippedReasons.Add($"Order {order.InvestmentId} ({order.Symbol}): could not resolve crypto asset {order.BaseCoin}.");
                continue;
            }
            importableOrders.Add(order);
        }

        if (importableOrders.Count == 0)
        {
            return new Response("ok", true, new ImportBybitDcaBotOrdersResult(
                ImportedCount: 0,
                DuplicateCount: duplicateCount,
                SkippedCount: skippedReasons.Count,
                AutoDepositedAmount: 0m,
                AutoDepositDate: null,
                TotalInvestedImported: 0m,
                AccountBalanceAfter: account.Balance,
                SkippedReasons: skippedReasons));
        }

        var (shortfall, totalBuyCost) = CalculateCashRequirement(account.Balance, importableOrders);
        if (shortfall > 0m && !request.AutoDeposit)
        {
            return new Response(
                $"Insufficient account balance for import. Required: {totalBuyCost:F2} USD, available: {account.Balance:F2} USD (shortfall: {shortfall:F2} USD).",
                false,
                400);
        }

        // Attach newly created crypto assets only after all pre-flight checks succeed.
        foreach (var asset in resolvedAssets.Values.Where(a => !account.CryptoAssets.Contains(a)))
        {
            var addAssetResult = account.AddCryptoAsset(asset);
            if (!addAssetResult.IsSuccess)
                return new Response($"Could not attach crypto asset {asset.Symbol}: {addAssetResult.Message}", false, 400);
        }

        decimal autoDepositedAmount = 0m;
        DateTime? autoDepositDate = null;

        if (shortfall > 0m && request.AutoDeposit)
        {
            var buyOrdersCount = importableOrders.Count(o => o.TransactionType == ETransactionType.Buy);
            var firstBuyDate = importableOrders.First(o => o.TransactionType == ETransactionType.Buy).ExecutionDate.UtcDateTime;
            var depositTx = new AccountTransaction(
                date: firstBuyDate,
                transactionType: EAccountTransactionType.DepositFiat,
                amount: shortfall,
                cryptoCurrentPrice: 1m,
                exchangeName: ExchangeLabel,
                notes: $"Auto-deposit for Bybit DCA Bot import ({buyOrdersCount} buys)",
                cryptoAssetId: null,
                cryptoAsset: null,
                fee: 0m,
                exchangeTransactionId: null,
                exchangeStatus: "Completed");

            var depositResult = _transactionService.ExecuteTransaction(account, depositTx);
            if (!depositResult.IsSuccess)
                return new Response(depositResult.Message, false, 400);

            autoDepositedAmount = shortfall;
            autoDepositDate = firstBuyDate;
        }

        decimal totalInvestedImported = 0m;

        foreach (var order in importableOrders)
        {
            var asset = resolvedAssets[order.BaseCoin];
            var cryptoTx = new CryptoTransaction(
                amount: order.Quantity,
                price: order.Price,
                purchaseDate: order.ExecutionDate,
                exchangeName: ExchangeLabel,
                transactionType: order.TransactionType,
                fee: 0m,
                exchangeOrderId: order.OrderKey);

            var accountTxType = order.TransactionType == ETransactionType.Buy
                ? EAccountTransactionType.Out
                : EAccountTransactionType.In;

            var accountTx = new AccountTransaction(
                date: order.ExecutionDate.UtcDateTime,
                transactionType: accountTxType,
                amount: order.Quantity,
                cryptoCurrentPrice: order.Price,
                exchangeName: ExchangeLabel,
                notes: $"Imported Bybit DCA Bot order #{order.InvestmentId} ({order.Symbol})",
                cryptoAssetId: asset.Id > 0 ? asset.Id : null,
                cryptoAsset: asset,
                fee: 0m,
                exchangeTransactionId: order.OrderKey,
                exchangeStatus: "Completed");

            var strategyResult = _transactionService.ExecuteTransaction(account, accountTx);
            if (!strategyResult.IsSuccess)
                return new Response($"Failed to import order {order.InvestmentId} ({order.Symbol}): {strategyResult.Message}", false, 400);

            asset.AddHistoricalTransaction(cryptoTx, _transferCostPolicy);

            if (order.TransactionType == ETransactionType.Buy)
                totalInvestedImported += order.Quantity * order.Price;
        }

        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Imported {ImportedCount} Bybit DCA Bot orders into manual account {AccountId} (duplicates: {DuplicateCount}, skipped: {SkippedCount}, autoDeposit: {AutoDepositedAmount})",
            importableOrders.Count,
            account.Id,
            duplicateCount,
            skippedReasons.Count,
            autoDepositedAmount);

        return new Response("ok", true, new ImportBybitDcaBotOrdersResult(
            ImportedCount: importableOrders.Count,
            DuplicateCount: duplicateCount,
            SkippedCount: skippedReasons.Count,
            AutoDepositedAmount: autoDepositedAmount,
            AutoDepositDate: autoDepositDate,
            TotalInvestedImported: totalInvestedImported,
            AccountBalanceAfter: account.Balance,
            SkippedReasons: skippedReasons));
    }

    private static HashSet<string> CollectExistingOrderKeys(Account account)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var tx in account.AccountTransactions)
        {
            if (!string.IsNullOrWhiteSpace(tx.ExchangeTransactionId))
                keys.Add(tx.ExchangeTransactionId);
        }

        foreach (var asset in account.CryptoAssets)
        {
            foreach (var tx in asset.Transactions)
            {
                if (!string.IsNullOrWhiteSpace(tx.ExchangeOrderId))
                    keys.Add(tx.ExchangeOrderId);
            }
        }

        return keys;
    }

    private static bool TryParseOrder(BybitDcaBotOrderDto? raw, out ParsedDcaOrder? parsed, out string? error)
    {
        parsed = null;
        error = null;

        if (raw is null)
        {
            error = "Skipped null order entry.";
            return false;
        }

        var investmentId = raw.InvestmentId?.Trim() ?? string.Empty;
        var symbol = raw.Symbol?.Trim().ToUpperInvariant() ?? string.Empty;
        var baseCoin = raw.BaseCoin?.Trim().ToUpperInvariant() ?? string.Empty;
        var quoteCoin = raw.QuoteCoin?.Trim().ToUpperInvariant() ?? string.Empty;

        if (string.IsNullOrWhiteSpace(investmentId) || string.IsNullOrWhiteSpace(symbol) || string.IsNullOrWhiteSpace(baseCoin))
        {
            error = $"Order '{investmentId}': missing required investment_id, symbol or base_coin.";
            return false;
        }

        if (!SupportedQuoteCoins.Contains(quoteCoin))
        {
            error = $"Order {investmentId} ({symbol}): unsupported quote coin '{quoteCoin}'. Only USDT, USDC and USD are supported.";
            return false;
        }

        ETransactionType transactionType;
        if (string.Equals(raw.Side?.Trim(), "BUY", StringComparison.OrdinalIgnoreCase))
            transactionType = ETransactionType.Buy;
        else if (string.Equals(raw.Side?.Trim(), "SELL", StringComparison.OrdinalIgnoreCase))
            transactionType = ETransactionType.Sell;
        else
        {
            error = $"Order {investmentId} ({symbol}): unsupported side '{raw.Side}'.";
            return false;
        }

        if (!long.TryParse(raw.ExecutionTime?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var rawUnixTime) || rawUnixTime <= 0)
        {
            error = $"Order {investmentId} ({symbol}): invalid execution_time '{raw.ExecutionTime}'.";
            return false;
        }

        // Bybit DCA endpoint returns Unix seconds, but accept milliseconds too if supplied.
        var unixSeconds = rawUnixTime >= 1_000_000_000_000L ? rawUnixTime / 1000L : rawUnixTime;

        if (!decimal.TryParse(raw.AvgPrice?.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var price) || price <= 0m)
        {
            error = $"Order {investmentId} ({symbol}): invalid avg_price '{raw.AvgPrice}'.";
            return false;
        }

        if (!decimal.TryParse(raw.ExecutedQuantity?.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var qty) || qty <= 0m)
        {
            error = $"Order {investmentId} ({symbol}): invalid executed_quantity '{raw.ExecutedQuantity}'.";
            return false;
        }

        var orderKey = BuildOrderKey(symbol, unixSeconds, investmentId);
        parsed = new ParsedDcaOrder(
            OrderKey: orderKey,
            InvestmentId: investmentId,
            Symbol: symbol,
            BaseCoin: baseCoin,
            QuoteCoin: quoteCoin,
            TransactionType: transactionType,
            ExecutionDate: DateTimeOffset.FromUnixTimeSeconds(unixSeconds),
            Price: price,
            Quantity: qty);
        return true;
    }

    private static string BuildOrderKey(string symbol, long unixSeconds, string investmentId)
    {
        var key = $"bybit-dca:{symbol}:{unixSeconds}:{investmentId}";
        return key.Length <= MaxOrderKeyLength ? key : key[..MaxOrderKeyLength];
    }

    private static (decimal Shortfall, decimal TotalBuyCost) CalculateCashRequirement(
        decimal startingBalance,
        IReadOnlyList<ParsedDcaOrder> orderedBatch)
    {
        decimal runningCash = startingBalance;
        decimal minCash = runningCash;
        decimal totalBuyCost = 0m;

        foreach (var order in orderedBatch)
        {
            var value = order.Quantity * order.Price;
            if (order.TransactionType == ETransactionType.Buy)
            {
                totalBuyCost += value;
                runningCash -= value;
            }
            else
            {
                runningCash += value;
            }

            if (runningCash < minCash)
                minCash = runningCash;
        }

        var shortfall = minCash < 0m ? -minCash : 0m;
        return (shortfall, totalBuyCost);
    }

    private async Task<Dictionary<string, CryptoAsset>> ResolveAssetsAsync(
        Account account,
        IReadOnlyList<ParsedDcaOrder> orders,
        CancellationToken cancellationToken)
    {
        var resolved = new Dictionary<string, CryptoAsset>(StringComparer.OrdinalIgnoreCase);

        foreach (var baseCoin in orders.Select(o => o.BaseCoin).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var existing = account.CryptoAssets.FirstOrDefault(
                a => string.Equals(a.Symbol, baseCoin, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                resolved[baseCoin] = existing;
                continue;
            }

            var metadata = await FindKnownCryptoMetadataAsync(baseCoin, cancellationToken);
            if (metadata is null)
            {
                var quote = await _coinMarketCapService.GetQuoteBySymbol(baseCoin);
                if (quote?.Data is not null && quote.Data.Count > 0)
                {
                    var coin = quote.Data.First().Value;
                    metadata = (coin.Name, coin.Symbol, coin.Id);
                }
            }

            if (metadata is not null)
            {
                resolved[baseCoin] = new CryptoAsset(
                    metadata.Value.Name,
                    metadata.Value.Name,
                    metadata.Value.Symbol,
                    metadata.Value.CoinMarketCapId);
            }
        }

        return resolved;
    }

    private async Task<(string Name, string Symbol, int CoinMarketCapId)?> FindKnownCryptoMetadataAsync(
        string normalizedSymbol,
        CancellationToken cancellationToken)
    {
        var catalogCrypto = await _context.Cryptos
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.Symbol.ToUpper() == normalizedSymbol && c.CoinMarketCapId > 0, cancellationToken);

        return catalogCrypto is null
            ? null
            : (catalogCrypto.Name, catalogCrypto.Symbol, catalogCrypto.CoinMarketCapId);
    }

    private sealed record ParsedDcaOrder(
        string OrderKey,
        string InvestmentId,
        string Symbol,
        string BaseCoin,
        string QuoteCoin,
        ETransactionType TransactionType,
        DateTimeOffset ExecutionDate,
        decimal Price,
        decimal Quantity);
}
