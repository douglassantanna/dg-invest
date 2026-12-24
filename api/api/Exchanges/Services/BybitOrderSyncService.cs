using api.AzureStorage;
using api.AzureStorage.Blob;
using api.CoinMarketCap.Service;
using api.Cryptos.Models;
using api.Cryptos.TransactionStrategies.Contracts;
using api.Data;
using api.Exchanges.Bybit;
using api.Exchanges.Models;
using api.Models.Cryptos;
using api.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace api.Exchanges.Services;

public class BybitOrderSyncService : IBybitOrderSyncService
{
    private readonly TransferCostPolicy _transferCostPolicy;
    private List<string>? _knownQuoteCurrencies;

    private readonly ICoinMarketCapService _coinMarketCapService;
    private readonly ITransactionService _transactionService;
    private readonly IBlobStorageService _blobStorageService;
    private readonly AzureStorageSettings _storageSettings;
    private readonly DataContext _context;
    private readonly ILogger<BybitOrderSyncService> _logger;
    private readonly IBybitService? _bybitService;

    public BybitOrderSyncService(
        ICoinMarketCapService coinMarketCapService,
        ITransactionService transactionService,
        IBlobStorageService blobStorageService,
        IOptions<AzureStorageSettings> storageSettings,
        DataContext context,
        ILogger<BybitOrderSyncService> logger,
        IOptions<CostBasisSettings>? costBasisSettings = null,
        IBybitService? bybitService = null)
    {
        _bybitService = bybitService;
        _coinMarketCapService = coinMarketCapService;
        _transactionService = transactionService;
        _blobStorageService = blobStorageService;
        _storageSettings = storageSettings.Value;
        _context = context;
        _logger = logger;
        _transferCostPolicy = costBasisSettings?.Value.TransferCostPolicy ?? TransferCostPolicy.Legacy;
    }

    public Task<bool> ProcessOrderAsync(BybitOrderData order, Account account, int userId, string importSource, CancellationToken cancellationToken)
        => ProcessOrderAsync(order, account, userId, importSource, cancellationToken, null, true);

    public async Task<bool> ProcessOrderAsync(
        BybitOrderData order,
        Account account,
        int userId,
        string importSource,
        CancellationToken cancellationToken,
        IReadOnlyList<BybitExecutionData>? executions = null,
        bool applyCashBalance = true)
    {
        var quoteCurrencies = await GetQuoteCurrenciesAsync();
        var baseSymbol = ExtractBaseSymbol(order.Symbol, quoteCurrencies);
        var logId = Guid.NewGuid().ToString();

        var alreadyProcessed = await _context.CryptoTransactions
            .Where(t => t.ExchangeOrderId == order.OrderId)
            .Join(
                _context.CryptoAssets,
                transaction => EF.Property<int>(transaction, "CryptoAssetId"),
                asset => asset.Id,
                (_, asset) => asset)
            .AnyAsync(asset => EF.Property<int>(asset, "AccountId") == account.Id, cancellationToken);
        if (alreadyProcessed)
        {
            // Null executions: the caller did not fetch them because the stored fee is already final.
            if (executions is not null && TryParseOrderValues(order, out var existingPrice, out _, out _))
                await ReconcileExistingOrderFeeAsync(order, account, baseSymbol, existingPrice, executions, cancellationToken, applyCashBalance);
            _logger.LogInformation("Bybit sync: order {OrderId} already saved, skipping", order.OrderId);
            await WriteSyncLogAsync(order, baseSymbol, userId, account.Id, "Duplicate", null, importSource, logId, cancellationToken);
            return true;
        }

        // Only USD-quoted pairs are supported: a BTCBRL or ETHBTC price is in BRL or BTC, and storing it as USD would
        // distort cost and gains. Such orders are logged as not imported and counted as skipped.
        if (!IsUsdQuoted(order.Symbol))
        {
            _logger.LogWarning("Bybit sync: order {OrderId} ({Symbol}) is not quoted in USDT/USDC/USD; not imported", order.OrderId, order.Symbol);
            await WriteSyncLogAsync(order, baseSymbol, userId, account.Id, "Failed",
                $"Not imported: {order.Symbol} is not quoted in USDT, USDC or USD", importSource, logId, cancellationToken);
            return false;
        }

        if (!TryParseOrderValues(order, out var price, out var qty, out _))
        {
            _logger.LogDebug("Bybit sync: could not parse numeric values for order {OrderId}", order.OrderId);
            await WriteSyncLogAsync(order, baseSymbol, userId, account.Id, "Failed", "Could not parse numeric values", importSource, logId, cancellationToken);
            return false;
        }

        var cryptoAsset = await FindOrCreateCryptoAssetAsync(account, baseSymbol, cancellationToken);
        if (cryptoAsset == null)
        {
            _logger.LogDebug("Bybit sync: could not resolve crypto asset for symbol {Symbol}", baseSymbol);
            await WriteSyncLogAsync(order, baseSymbol, userId, account.Id, "Failed", $"Could not resolve asset for symbol {baseSymbol}", importSource, logId, cancellationToken);
            return false;
        }

        var transactionType = order.Side.Equals("Buy", StringComparison.OrdinalIgnoreCase)
            ? ETransactionType.Buy
            : ETransactionType.Sell;

        var fee = ResolveFee(order, executions, baseSymbol, price);

        var purchaseDate = DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(order.CreatedTime));
        var cryptoTx = new CryptoTransaction(qty, price, purchaseDate, "Bybit", transactionType,
            fee.Amount, order.OrderId, fee.Currency, fee.QuoteValue, fee.ExecutionId);

        var accountTransactionType = transactionType == ETransactionType.Buy
            ? EAccountTransactionType.Out
            : EAccountTransactionType.In;

        var accountTx = new AccountTransaction(
            date: purchaseDate.DateTime,
            transactionType: accountTransactionType,
            amount: qty,
            cryptoCurrentPrice: price,
            exchangeName: "Bybit",
            notes: $"Auto-synced from Bybit order {order.OrderId}",
            cryptoAssetId: cryptoAsset.Id,
            cryptoAsset: cryptoAsset,
            fee: fee.Amount,
            exchangeTransactionId: order.OrderId,
            exchangeStatus: order.OrderStatus,
            feeCurrency: fee.Currency,
            feeQuoteValue: fee.QuoteValue,
            exchangeExecutionId: fee.ExecutionId);

        var result = applyCashBalance
            ? _transactionService.ExecuteTransaction(account, accountTx)
            : RecordWithoutCashMutation(account, accountTx);
        if (!result.IsSuccess)
        {
            _logger.LogWarning("Bybit sync: transaction strategy failed for order {OrderId} ({Symbol}): {Message}", order.OrderId, baseSymbol, result.Message);
            await WriteSyncLogAsync(order, baseSymbol, userId, account.Id, "Failed", result.Message, importSource, logId, cancellationToken);
            return false;
        }

        if (applyCashBalance)
            cryptoAsset.AddTransaction(cryptoTx, _transferCostPolicy);
        else
            cryptoAsset.AddHistoricalTransaction(cryptoTx, _transferCostPolicy);

        await WriteSyncLogAsync(order, baseSymbol, userId, account.Id, "Success", null, importSource, logId, cancellationToken);
        _logger.LogInformation("Bybit sync: saved order {OrderId} ({Side} {Qty} {Symbol} @ {Price})", order.OrderId, order.Side, qty, baseSymbol, price);
        await _context.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<bool> ProcessDepositAsync(BybitDepositWithdrawalRow deposit, Account account, int userId, CancellationToken cancellationToken, bool applyCashBalance = true)
    {
        var logId = Guid.NewGuid().ToString();
        var symbol = deposit.Coin;
        _logger.LogInformation("Bybit sync: processing deposit {TxId} (Coin: {Coin}, Amount: {Amount}, Status: {Status})",
            deposit.TxId, deposit.Coin, deposit.Amount, deposit.Status);

        var depositKey = DepositKey(deposit);
        if (depositKey is null)
        {
            _logger.LogWarning("Bybit sync: deposit without txID or id for account {AccountId} cannot be deduplicated; skipped", account.Id);
            await WriteDepositWithdrawalSyncLogAsync(deposit, symbol, userId, account.Id, "Failed", "Deposit has no txID or id", "BybitDeposit", logId, cancellationToken);
            return false;
        }

        if (!TryParseDepositWithdrawalAmount(deposit, out var amount))
        {
            _logger.LogDebug("Bybit sync: could not parse amount for deposit {TxId}", deposit.TxId);
            await WriteDepositWithdrawalSyncLogAsync(deposit, symbol, userId, account.Id, "Failed", "Could not parse amount", "BybitDeposit", logId, cancellationToken);
            return false;
        }

        var existingTx = await _context.AccountTransactions
            .FirstOrDefaultAsync(t => t.ExchangeTransactionId == depositKey
                && EF.Property<int?>(t, "AccountId") == account.Id, cancellationToken);
        if (existingTx != null)
        {
            if (existingTx.ExchangeStatus != deposit.Status)
            {
                existingTx.UpdateExchangeStatus(deposit.Status);
                await _context.SaveChangesAsync(cancellationToken);
                _logger.LogInformation("Bybit sync: updated deposit {TxId} status {OldStatus} -> {NewStatus}", deposit.TxId, existingTx.ExchangeStatus, deposit.Status);
            }
            await WriteDepositWithdrawalSyncLogAsync(deposit, symbol, userId, account.Id, "Duplicate", null, "BybitDeposit", logId, cancellationToken);
            return true;
        }

        if (deposit.Status != "3")
        {
            _logger.LogInformation("Bybit sync: skipping non-success deposit {TxId} (Status: {Status})", deposit.TxId, deposit.Status);
            await WriteDepositWithdrawalSyncLogAsync(deposit, symbol, userId, account.Id, "Skipped", $"Non-success status: {deposit.Status}", "BybitDeposit", logId, cancellationToken);
            return true;
        }

        if (IsCashCoin(symbol))
            return await ProcessCashDepositAsync(deposit, account, userId, amount, symbol, logId, cancellationToken, applyCashBalance);

        var cryptoAsset = await FindOrCreateCryptoAssetAsync(account, symbol, cancellationToken);
        if (cryptoAsset == null)
        {
            _logger.LogDebug("Bybit sync: could not resolve crypto asset for deposit symbol {Symbol}", symbol);
            await WriteDepositWithdrawalSyncLogAsync(deposit, symbol, userId, account.Id, "Failed", $"Could not resolve asset for symbol {symbol}", "BybitDeposit", logId, cancellationToken);
            return false;
        }

        var successAt = ParseExchangeDate(deposit.SuccessAt);

        var depositPrice = await GetPriceAtAsync(symbol, successAt, cancellationToken);

        var depositCryptoTx = new CryptoTransaction(
            amount,
            depositPrice,
            successAt,
            "Bybit",
            ETransactionType.TransferIn,
            0);

        if (applyCashBalance)
            cryptoAsset.AddTransaction(depositCryptoTx, _transferCostPolicy);
        else
            cryptoAsset.AddHistoricalTransaction(depositCryptoTx, _transferCostPolicy);

        var accountTx = new AccountTransaction(
            date: successAt,
            transactionType: EAccountTransactionType.DepositCrypto,
            amount: amount,
            cryptoCurrentPrice: depositPrice,
            exchangeName: "Bybit",
            notes: $"Auto-synced from Bybit deposit {deposit.TxId ?? "unknown"}",
            cryptoAssetId: cryptoAsset.Id,
            cryptoAsset: cryptoAsset,
            fee: 0,
            exchangeTransactionId: DepositKey(deposit),
            exchangeStatus: deposit.Status);

        var result = applyCashBalance
            ? _transactionService.ExecuteTransaction(account, accountTx)
            : RecordWithoutCashMutation(account, accountTx);
        if (!result.IsSuccess)
        {
            _logger.LogDebug("Bybit sync: transaction strategy failed for deposit {TxId}: {Message}", deposit.TxId, result.Message);
            await WriteDepositWithdrawalSyncLogAsync(deposit, symbol, userId, account.Id, "Failed", result.Message, "BybitDeposit", logId, cancellationToken);
            return false;
        }

        await WriteDepositWithdrawalSyncLogAsync(deposit, symbol, userId, account.Id, "Success", null, "BybitDeposit", logId, cancellationToken);
        _logger.LogInformation("Bybit sync: saved deposit {TxId} ({Amount} {Symbol}, Status: {Status})", deposit.TxId, amount, symbol, deposit.Status);
        await _context.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<bool> ProcessWithdrawalAsync(BybitDepositWithdrawalRow withdrawal, Account account, int userId, CancellationToken cancellationToken, bool applyCashBalance = true)
    {
        var logId = Guid.NewGuid().ToString();
        var symbol = withdrawal.Coin;
        _logger.LogInformation("Bybit sync: processing withdrawal {TxId} (Coin: {Coin}, Amount: {Amount}, Status: {Status})",
            withdrawal.TxId, withdrawal.Coin, withdrawal.Amount, withdrawal.Status);

        var withdrawalKey = WithdrawalKey(withdrawal);
        if (withdrawalKey is null)
        {
            _logger.LogWarning("Bybit sync: withdrawal without txID or withdrawId for account {AccountId} cannot be deduplicated; skipped", account.Id);
            await WriteDepositWithdrawalSyncLogAsync(withdrawal, symbol, userId, account.Id, "Failed", "Withdrawal has no txID or withdrawId", "BybitWithdrawal", logId, cancellationToken);
            return false;
        }

        if (!TryParseDepositWithdrawalAmount(withdrawal, out var amount))
        {
            _logger.LogDebug("Bybit sync: could not parse amount for withdrawal {TxId}", withdrawal.TxId);
            await WriteDepositWithdrawalSyncLogAsync(withdrawal, symbol, userId, account.Id, "Failed", "Could not parse amount", "BybitWithdrawal", logId, cancellationToken);
            return false;
        }

        if (!decimal.TryParse(withdrawal.WithdrawFee, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var fee))
        {
            fee = 0;
        }

        var existingTx = await _context.AccountTransactions
            .FirstOrDefaultAsync(t => t.ExchangeTransactionId == withdrawalKey
                && EF.Property<int?>(t, "AccountId") == account.Id, cancellationToken);
        if (existingTx != null)
        {
            if (existingTx.ExchangeStatus != withdrawal.Status)
            {
                existingTx.UpdateExchangeStatus(withdrawal.Status);
                await _context.SaveChangesAsync(cancellationToken);
                _logger.LogInformation("Bybit sync: updated withdrawal {TxId} status {OldStatus} -> {NewStatus}", withdrawal.TxId, existingTx.ExchangeStatus, withdrawal.Status);
            }
            await WriteDepositWithdrawalSyncLogAsync(withdrawal, symbol, userId, account.Id, "Duplicate", null, "BybitWithdrawal", logId, cancellationToken);
            return true;
        }

        if (!withdrawal.Status.Equals("success", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogInformation("Bybit sync: skipping non-success withdrawal {TxId} (Status: {Status})", withdrawal.TxId, withdrawal.Status);
            await WriteDepositWithdrawalSyncLogAsync(withdrawal, symbol, userId, account.Id, "Skipped", $"Non-success status: {withdrawal.Status}", "BybitWithdrawal", logId, cancellationToken);
            return true;
        }

        if (IsCashCoin(symbol))
            return await ProcessCashWithdrawalAsync(withdrawal, account, userId, amount, fee, symbol, logId, cancellationToken, applyCashBalance);

        var cryptoAsset = await FindOrCreateCryptoAssetAsync(account, symbol, cancellationToken);
        if (cryptoAsset == null)
        {
            _logger.LogDebug("Bybit sync: could not resolve crypto asset for withdrawal symbol {Symbol}", symbol);
            await WriteDepositWithdrawalSyncLogAsync(withdrawal, symbol, userId, account.Id, "Failed", $"Could not resolve asset for symbol {symbol}", "BybitWithdrawal", logId, cancellationToken);
            return false;
        }

        var successAt = ParseExchangeDate(withdrawal.CreateTime ?? withdrawal.SuccessAt);

        var withdrawalPrice = await GetPriceAtAsync(symbol, successAt, cancellationToken);

        var withdrawalCryptoTx = new CryptoTransaction(
            amount,
            withdrawalPrice,
            successAt,
            "Bybit",
            ETransactionType.TransferOut,
            fee);

        if (applyCashBalance)
            cryptoAsset.AddTransaction(withdrawalCryptoTx, _transferCostPolicy);
        else
            cryptoAsset.AddHistoricalTransaction(withdrawalCryptoTx, _transferCostPolicy);

        var accountTx = new AccountTransaction(
            date: successAt,
            transactionType: EAccountTransactionType.WithdrawCrypto,
            amount: amount,
            cryptoCurrentPrice: withdrawalPrice,
            exchangeName: "Bybit",
            notes: $"Auto-synced from Bybit withdrawal {withdrawal.TxId ?? "unknown"}",
            cryptoAssetId: cryptoAsset.Id,
            cryptoAsset: cryptoAsset,
            fee: fee,
            exchangeTransactionId: WithdrawalKey(withdrawal),
            exchangeStatus: withdrawal.Status);

        var result = applyCashBalance
            ? _transactionService.ExecuteTransaction(account, accountTx)
            : RecordWithoutCashMutation(account, accountTx);
        if (!result.IsSuccess)
        {
            _logger.LogDebug("Bybit sync: transaction strategy failed for withdrawal {TxId}: {Message}", withdrawal.TxId, result.Message);
            await WriteDepositWithdrawalSyncLogAsync(withdrawal, symbol, userId, account.Id, "Failed", result.Message, "BybitWithdrawal", logId, cancellationToken);
            return false;
        }

        await WriteDepositWithdrawalSyncLogAsync(withdrawal, symbol, userId, account.Id, "Success", null, "BybitWithdrawal", logId, cancellationToken);
        _logger.LogInformation("Bybit sync: saved withdrawal {TxId} ({Amount} {Symbol}, Status: {Status})", withdrawal.TxId, amount, symbol, withdrawal.Status);
        await _context.SaveChangesAsync(cancellationToken);
        return true;
    }

    private async Task<bool> ProcessCashDepositAsync(BybitDepositWithdrawalRow deposit, Account account, int userId, decimal amount, string symbol, string logId, CancellationToken cancellationToken, bool applyCashBalance)
    {
        var successAt = ParseExchangeDate(deposit.SuccessAt);

        var accountTx = new AccountTransaction(
            date: successAt,
            transactionType: EAccountTransactionType.DepositFiat,
            amount: amount,
            cryptoCurrentPrice: 1,
            exchangeName: "Bybit",
            notes: $"Auto-synced from Bybit {symbol} deposit {deposit.TxId ?? "unknown"}",
            cryptoAssetId: null,
            cryptoAsset: null,
            fee: 0,
            exchangeTransactionId: DepositKey(deposit),
            exchangeStatus: deposit.Status);

        var result = applyCashBalance
            ? _transactionService.ExecuteTransaction(account, accountTx)
            : RecordWithoutCashMutation(account, accountTx);
        if (!result.IsSuccess)
        {
            _logger.LogDebug("Bybit sync: transaction strategy failed for deposit {TxId}: {Message}", deposit.TxId, result.Message);
            await WriteDepositWithdrawalSyncLogAsync(deposit, symbol, userId, account.Id, "Failed", result.Message, "BybitDeposit", logId, cancellationToken);
            return false;
        }

        await WriteDepositWithdrawalSyncLogAsync(deposit, symbol, userId, account.Id, "Success", null, "BybitDeposit", logId, cancellationToken);
        _logger.LogInformation("Bybit sync: saved cash deposit {TxId} ({Amount} {Symbol}, Status: {Status})", deposit.TxId, amount, symbol, deposit.Status);
        await _context.SaveChangesAsync(cancellationToken);
        return true;
    }

    private async Task<bool> ProcessCashWithdrawalAsync(BybitDepositWithdrawalRow withdrawal, Account account, int userId, decimal amount, decimal fee, string symbol, string logId, CancellationToken cancellationToken, bool applyCashBalance)
    {
        var successAt = ParseExchangeDate(withdrawal.CreateTime ?? withdrawal.SuccessAt);

        var accountTx = new AccountTransaction(
            date: successAt,
            transactionType: EAccountTransactionType.WithdrawToBank,
            amount: amount,
            cryptoCurrentPrice: 1,
            exchangeName: "Bybit",
            notes: $"Auto-synced from Bybit {symbol} withdrawal {withdrawal.TxId ?? "unknown"}",
            cryptoAssetId: null,
            cryptoAsset: null,
            fee: fee,
            exchangeTransactionId: WithdrawalKey(withdrawal),
            exchangeStatus: withdrawal.Status);

        var result = applyCashBalance
            ? _transactionService.ExecuteTransaction(account, accountTx)
            : RecordWithoutCashMutation(account, accountTx);
        if (!result.IsSuccess)
        {
            _logger.LogDebug("Bybit sync: transaction strategy failed for withdrawal {TxId}: {Message}", withdrawal.TxId, result.Message);
            await WriteDepositWithdrawalSyncLogAsync(withdrawal, symbol, userId, account.Id, "Failed", result.Message, "BybitWithdrawal", logId, cancellationToken);
            return false;
        }

        await WriteDepositWithdrawalSyncLogAsync(withdrawal, symbol, userId, account.Id, "Success", null, "BybitWithdrawal", logId, cancellationToken);
        _logger.LogInformation("Bybit sync: saved cash withdrawal {TxId} ({Amount} {Symbol}, Status: {Status})", withdrawal.TxId, amount, symbol, withdrawal.Status);
        await _context.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<bool> ProcessInternalTransferAsync(BybitInternalTransferRow transfer, Account account, int userId, CancellationToken cancellationToken, bool applyCashBalance = true)
    {
        // Decide whether the transfer involves this account before validating it, so a malformed transfer between
        // two other accounts is ignored here rather than reported as a skipped item.
        var isTransferIn = IsTransferMatch(account, transfer.ToAccountType, transfer.ToMemberId);
        var isTransferOut = IsTransferMatch(account, transfer.FromAccountType, transfer.FromMemberId);
        if (isTransferIn && isTransferOut)
            return true;
        if (!isTransferIn && !isTransferOut)
            return true;

        if (!decimal.TryParse(transfer.Amount, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var amount))
        {
            _logger.LogWarning("Bybit sync: transfer {TransferId} for account {AccountId} has an unparseable amount; skipped", transfer.TransferId, account.Id);
            await WriteTransferSyncLogAsync(transfer, userId, account.Id, $"Could not parse amount '{transfer.Amount}'", cancellationToken);
            return false;
        }

        var direction = isTransferIn ? "in" : "out";
        var exchangeTransactionId = $"bybit-internal-transfer-{transfer.TransferId}-{direction}-{account.Id}";
        var existingTx = await _context.AccountTransactions
            .AnyAsync(t => t.ExchangeTransactionId == exchangeTransactionId, cancellationToken);
        if (existingTx)
            return true;

        var timestamp = long.TryParse(transfer.Timestamp, out var unixMilliseconds)
            ? DateTimeOffset.FromUnixTimeMilliseconds(unixMilliseconds).DateTime
            : DateTime.UtcNow;

        if (!IsCashCoin(transfer.Coin))
            return await ProcessCryptoTransferAsync(transfer, account, userId, isTransferIn, amount, exchangeTransactionId,
                new DateTimeOffset(DateTime.SpecifyKind(timestamp, DateTimeKind.Utc)), cancellationToken);

        var transactionType = isTransferIn
            ? EAccountTransactionType.TransferIn
            : EAccountTransactionType.TransferOut;
        var accountTx = new AccountTransaction(
            date: timestamp,
            transactionType: transactionType,
            amount: amount,
            cryptoCurrentPrice: 1,
            exchangeName: "Bybit",
            notes: $"Auto-synced from Bybit {transfer.Coin} internal transfer {transfer.TransferId}",
            cryptoAssetId: null,
            cryptoAsset: null,
            fee: 0,
            exchangeTransactionId: exchangeTransactionId,
            exchangeStatus: "InternalTransfer");

        var result = applyCashBalance
            ? _transactionService.ExecuteTransaction(account, accountTx)
            : RecordWithoutCashMutation(account, accountTx);
        if (!result.IsSuccess)
        {
            _logger.LogError("Bybit sync: internal transfer {TransferId} failed for account {AccountId}: {Message}", transfer.TransferId, account.Id, result.Message);
            await WriteTransferSyncLogAsync(transfer, userId, account.Id, result.Message, cancellationToken);
            return false;
        }

        await _context.SaveChangesAsync(cancellationToken);
        return true;
    }

    // A coin moved between two of the user's Bybit UIDs. Each side records its half from its own sync: a TransferOut on
    // the source and a TransferIn on the destination, priced at what the coins cost the source, so the cost moves with
    // them. Cash and total deposited are not touched: the account history entry is a crypto deposit or withdrawal.
    private async Task<bool> ProcessCryptoTransferAsync(BybitInternalTransferRow transfer, Account account, int userId, bool isTransferIn,
        decimal amount, string exchangeTransactionId, DateTimeOffset transferredAt, CancellationToken cancellationToken)
    {
        var cryptoAsset = await FindOrCreateCryptoAssetAsync(account, transfer.Coin, cancellationToken);
        if (cryptoAsset == null)
        {
            await WriteTransferSyncLogAsync(transfer, userId, account.Id, $"Could not resolve asset for symbol {transfer.Coin}", cancellationToken);
            return false;
        }

        var price = await GetTransferPriceAsync(transfer, account, cryptoAsset, isTransferIn, amount, transferredAt, cancellationToken);
        cryptoAsset.AddHistoricalTransaction(new CryptoTransaction(
            amount,
            price,
            transferredAt,
            "Bybit",
            isTransferIn ? ETransactionType.TransferIn : ETransactionType.TransferOut,
            0), _transferCostPolicy);

        RecordWithoutCashMutation(account, new AccountTransaction(
            date: transferredAt.UtcDateTime,
            transactionType: isTransferIn ? EAccountTransactionType.DepositCrypto : EAccountTransactionType.WithdrawCrypto,
            amount: amount,
            cryptoCurrentPrice: price,
            exchangeName: "Bybit",
            notes: isTransferIn
                ? $"Auto-synced from Bybit {transfer.Coin} transfer {transfer.TransferId} from UID {transfer.FromMemberId}"
                : $"Auto-synced from Bybit {transfer.Coin} transfer {transfer.TransferId} to UID {transfer.ToMemberId}",
            cryptoAssetId: cryptoAsset.Id,
            cryptoAsset: cryptoAsset,
            fee: 0,
            exchangeTransactionId: exchangeTransactionId,
            exchangeStatus: "InternalTransfer"));

        await _context.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("Bybit sync: recorded {Coin} transfer {TransferId} ({Direction}) for account {AccountId} at {Price}",
            transfer.Coin, transfer.TransferId, isTransferIn ? "in" : "out", account.Id, price);
        return true;
    }

    // The source's average cost just before the transfer. Falls back to the market price at the transfer when the
    // source is not one of the user's accounts, or its history does not explain the coins sent: carrying an average
    // from incomplete history would record a wrong cost for good.
    private async Task<decimal> GetTransferPriceAsync(BybitInternalTransferRow transfer, Account account, CryptoAsset accountAsset,
        bool isTransferIn, decimal amount, DateTimeOffset transferredAt, CancellationToken cancellationToken)
    {
        var sourceAsset = isTransferIn
            ? await FindSourceAssetAsync(account, transfer.FromMemberId, transfer.Coin, cancellationToken)
            : accountAsset;
        if (sourceAsset?.AveragePriceBefore(transferredAt, amount) is { } averagePrice)
            return averagePrice;

        _logger.LogInformation("Bybit sync: no known cost for {Coin} transfer {TransferId} from UID {FromUid}; using the market price at the transfer",
            transfer.Coin, transfer.TransferId, transfer.FromMemberId);
        return await GetPriceAtAsync(transfer.Coin, transferredAt, cancellationToken);
    }

    private async Task<CryptoAsset?> FindSourceAssetAsync(Account account, string sourceUid, string coin, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(sourceUid))
            return null;

        var source = await _context.Accounts
            .Include(a => a.CryptoAssets).ThenInclude(a => a.Transactions)
            .FirstOrDefaultAsync(a => a.UserId == account.UserId
                && a.Id != account.Id
                && a.Exchange == "Bybit"
                && a.ExternalId == sourceUid
                && !a.IsDeleted, cancellationToken);
        return source?.CryptoAssets.FirstOrDefault(a => a.Symbol.Equals(coin, StringComparison.OrdinalIgnoreCase));
    }

    private static Response RecordWithoutCashMutation(Account account, AccountTransaction accountTransaction)
    {
        account.AddTransaction(accountTransaction);
        return new Response("Transaction recorded successfully", true);
    }

    private static DateTime ParseExchangeDate(string? value)
    {
        if (long.TryParse(value, out var unixMilliseconds))
            return DateTimeOffset.FromUnixTimeMilliseconds(unixMilliseconds).UtcDateTime;

        return DateTimeOffset.TryParse(
                value,
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                out var parsed)
            ? parsed.UtcDateTime
            : DateTime.UtcNow;
    }

    public async Task<bool> ProcessOpeningBalanceAsync(Account account, int userId, decimal balance, CancellationToken cancellationToken)
    {
        if (balance <= 0)
            return true;

        var exchangeTransactionId = $"bybit-opening-balance-{account.Id}";
        var existingTx = await _context.AccountTransactions
            .SingleOrDefaultAsync(t => t.ExchangeTransactionId == exchangeTransactionId, cancellationToken);
        if (existingTx is not null)
        {
            var hasLedgerHistory = await _context.AccountTransactions
                .AnyAsync(t => EF.Property<int>(t, "AccountId") == account.Id && t.Id != existingTx.Id, cancellationToken);
            if (!hasLedgerHistory && account.Balance != balance)
            {
                account.AddToBalance(balance - account.Balance);
                existingTx.UpdateAmount(balance);
                await _context.SaveChangesAsync(cancellationToken);
            }
            return true;
        }

        if (account.Balance != 0)
            return true;

        var accountTx = new AccountTransaction(
            date: DateTime.UtcNow,
            transactionType: EAccountTransactionType.DepositFiat,
            amount: balance,
            cryptoCurrentPrice: 1,
            exchangeName: "Bybit",
            notes: "Opening balance from Bybit",
            cryptoAssetId: null,
            cryptoAsset: null,
            fee: 0,
            exchangeTransactionId: exchangeTransactionId,
            exchangeStatus: "OpeningBalance");

        var result = _transactionService.ExecuteTransaction(account, accountTx);
        if (!result.IsSuccess)
        {
            _logger.LogError("Bybit sync: opening balance transaction failed for account {AccountId}: {Message}", account.Id, result.Message);
            return false;
        }

        await _context.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task UpsertSyncStatusAsync(
        int userId,
        int accountId,
        string? lastOrderId,
        CancellationToken cancellationToken,
        DateTime? checkpointAt = null)
    {
        var status = await _context.SyncStatuses
            .FirstOrDefaultAsync(s => s.UserId == userId && s.AccountId == accountId && s.ExchangeName == "Bybit", cancellationToken);

        if (status == null)
        {
            status = new SyncStatus(userId, accountId, "Bybit");
            _context.SyncStatuses.Add(status);
        }
        else if (checkpointAt.HasValue)
        {
            // Backfills can run long enough for a timer or webhook sync in another
            // DbContext to advance this checkpoint. Refresh the tracked entity before
            // applying the captured backfill end so that MarkConnected keeps the newer value.
            await _context.Entry(status).ReloadAsync(cancellationToken);
        }

        status.MarkConnected(lastOrderId ?? string.Empty, checkpointAt);
        await _context.SaveChangesAsync(cancellationToken);
    }

    public async Task MarkSyncStatusWarningAsync(int userId, int accountId, string warningMessage, CancellationToken cancellationToken)
    {
        var status = await _context.SyncStatuses
            .FirstOrDefaultAsync(s => s.UserId == userId && s.AccountId == accountId && s.ExchangeName == "Bybit", cancellationToken);
        if (status is null)
            return;

        status.RecordWarning(warningMessage);
        await _context.SaveChangesAsync(cancellationToken);
    }

    public async Task MarkSyncStatusErrorAsync(int userId, int accountId, string errorMessage, CancellationToken cancellationToken)
    {
        var status = await _context.SyncStatuses
            .FirstOrDefaultAsync(s => s.UserId == userId && s.AccountId == accountId && s.ExchangeName == "Bybit", cancellationToken);

        if (status == null)
        {
            status = new SyncStatus(userId, accountId, "Bybit");
            _context.SyncStatuses.Add(status);
        }

        status.MarkError(errorMessage);
        await _context.SaveChangesAsync(cancellationToken);
    }

    private async Task WriteSyncLogAsync(BybitOrderData order, string symbol, int userId, int accountId, string status, string? errorMessage, string importSource, string logId, CancellationToken cancellationToken)
    {
        if (!string.Equals(status, "Failed", StringComparison.OrdinalIgnoreCase))
            return;

        var parsed = TryParseOrderValues(order, out var price, out var qty, out _);
        var entry = new SyncLogEntry(
            Id: logId,
            UserId: userId,
            AccountId: accountId,
            ExchangeName: "Bybit",
            OrderId: order.OrderId,
            Symbol: symbol,
            Side: order.Side,
            Qty: parsed ? qty : 0,
            Price: parsed ? price : 0,
            Status: status,
            ErrorMessage: errorMessage,
            Timestamp: DateTime.UtcNow,
            ImportSource: importSource);

        var blobPath = BlobLogPaths.Daily("sync", DateTime.UtcNow);
        await _blobStorageService.AppendLogAsync(_storageSettings.LogContainer, blobPath, entry, cancellationToken);
    }

    private async Task<CryptoAsset?> FindOrCreateCryptoAssetAsync(Account account, string symbol, CancellationToken cancellationToken)
    {
        var existing = account.CryptoAssets
            .FirstOrDefault(ca => ca.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
            return existing;

        if (BybitCashBalance.IsFiatCoin(symbol))
        {
            _logger.LogDebug("Bybit sync: skipping fiat symbol {Symbol} for crypto asset resolution", symbol);
            return null;
        }

        var normalizedSymbol = symbol.Trim().ToUpperInvariant();
        var metadata = await FindKnownCryptoMetadataAsync(normalizedSymbol, cancellationToken);
        if (metadata is null)
        {
            // Exceptions (CoinMarketCap outage, database error) propagate so the sync fails and retries the item later.
            // Only an answer that the coin is unknown, or an asset the account rejects, returns null so the caller skips it.
            var quote = await _coinMarketCapService.GetQuoteBySymbol(normalizedSymbol);
            if (quote?.Data == null || !quote.Data.Any())
            {
                _logger.LogDebug("Bybit sync: CoinMarketCap returned no data for symbol {Symbol}", symbol);
                return null;
            }

            var coin = quote.Data.First().Value;
            metadata = (coin.Name, coin.Symbol, coin.Id);
        }

        var newAsset = new CryptoAsset(metadata.Value.Name, metadata.Value.Name, metadata.Value.Symbol, metadata.Value.CoinMarketCapId);
        var addResult = account.AddCryptoAsset(newAsset);

        if (!addResult.IsSuccess)
        {
            _logger.LogDebug("Bybit sync: could not add crypto asset {Symbol}: {Message}", symbol, addResult.Message);
            return null;
        }

        _context.Accounts.Update(account);
        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Bybit sync: auto-created crypto asset {Symbol} (CMC ID {Id})", metadata.Value.Symbol, metadata.Value.CoinMarketCapId);
        return newAsset;
    }

    private async Task<(string Name, string Symbol, int CoinMarketCapId)?> FindKnownCryptoMetadataAsync(
        string normalizedSymbol,
        CancellationToken cancellationToken)
    {
        var catalogCrypto = await _context.Cryptos
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.Symbol.ToUpper() == normalizedSymbol && c.CoinMarketCapId > 0, cancellationToken);
        if (catalogCrypto is not null)
            return (catalogCrypto.Name, catalogCrypto.Symbol, catalogCrypto.CoinMarketCapId);

        var existingAsset = await _context.CryptoAssets
            .AsNoTracking()
            .FirstOrDefaultAsync(ca => ca.Symbol.ToUpper() == normalizedSymbol && ca.CoinMarketCapId > 0, cancellationToken);
        if (existingAsset is not null)
            return (existingAsset.CryptoCurrency, existingAsset.Symbol, existingAsset.CoinMarketCapId);

        return null;
    }

    private async Task<List<string>> GetQuoteCurrenciesAsync()
    {
        if (_knownQuoteCurrencies != null)
            return _knownQuoteCurrencies;

        var symbols = await _context.Cryptos
            .Select(c => c.Symbol)
            .ToListAsync();

        var hardcoded = new[] { "USDT", "USDC", "BUSD", "USD", "BRL", "BTC", "ETH", "BNB" };
        _knownQuoteCurrencies = symbols
            .Concat(hardcoded)
            .Distinct()
            .OrderByDescending(s => s.Length)
            .ToList();
        return _knownQuoteCurrencies;
    }

    internal static string ExtractBaseSymbol(string tradingPair, IEnumerable<string> quoteCurrencies)
    {
        var upper = tradingPair.ToUpperInvariant();
        foreach (var quote in quoteCurrencies)
        {
            if (upper.EndsWith(quote))
                return upper[..^quote.Length];
        }
        return upper;
    }

    internal static bool TryParseOrderValues(BybitOrderData order, out decimal price, out decimal qty, out decimal fee)
    {
        price = 0; qty = 0; fee = 0;
        return decimal.TryParse(order.AvgPrice, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out price)
            && decimal.TryParse(order.CumExecQty, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out qty)
            && decimal.TryParse(order.CumExecFee, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out fee);
    }

    private async Task WriteDepositWithdrawalSyncLogAsync(BybitDepositWithdrawalRow row, string symbol, int userId, int accountId, string status, string? errorMessage, string importSource, string logId, CancellationToken cancellationToken)
    {
        if (!string.Equals(status, "Failed", StringComparison.OrdinalIgnoreCase))
            return;

        _ = decimal.TryParse(row.Amount, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var qty);
        var entry = new SyncLogEntry(
            Id: logId,
            UserId: userId,
            AccountId: accountId,
            ExchangeName: "Bybit",
            OrderId: row.TxId,
            Symbol: symbol,
            Side: string.Empty,
            Qty: qty,
            Price: 0,
            Status: status,
            ErrorMessage: errorMessage,
            Timestamp: DateTime.UtcNow,
            ImportSource: importSource);

        var blobPath = BlobLogPaths.Daily("sync", DateTime.UtcNow);
        await _blobStorageService.AppendLogAsync(_storageSettings.LogContainer, blobPath, entry, cancellationToken);
    }

    // Transfers that cannot be imported are skipped and the checkpoint moves past them, so the sync log is the only
    // place a user can find them. OrderId carries the Bybit transfer id.
    private async Task WriteTransferSyncLogAsync(BybitInternalTransferRow transfer, int userId, int accountId, string? errorMessage, CancellationToken cancellationToken)
    {
        _ = decimal.TryParse(transfer.Amount, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var qty);
        var entry = new SyncLogEntry(
            Id: Guid.NewGuid().ToString(),
            UserId: userId,
            AccountId: accountId,
            ExchangeName: "Bybit",
            OrderId: transfer.TransferId,
            Symbol: transfer.Coin,
            Side: "Transfer",
            Qty: qty,
            Price: 0,
            Status: "Failed",
            ErrorMessage: errorMessage,
            Timestamp: DateTime.UtcNow,
            ImportSource: "BybitTransfer");

        var blobPath = BlobLogPaths.Daily("sync", DateTime.UtcNow);
        await _blobStorageService.AppendLogAsync(_storageSettings.LogContainer, blobPath, entry, cancellationToken);
    }

    private static bool TryParseDepositWithdrawalAmount(BybitDepositWithdrawalRow row, out decimal amount)
    {
        return decimal.TryParse(row.Amount, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out amount);
    }

    private ResolvedBybitFee ResolveFee(
        BybitOrderData order,
        IReadOnlyList<BybitExecutionData>? executions,
        string baseSymbol,
        decimal executionPrice)
    {
        var quoteSymbol = order.Symbol[baseSymbol.Length..].ToUpperInvariant();
        var feeAmount = 0m;
        string? feeCurrency = null;

        var executionFees = executions?
            .Where(execution => decimal.TryParse(execution.ExecFee, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out _)
                && !string.IsNullOrWhiteSpace(execution.FeeCurrency))
            .GroupBy(execution => execution.FeeCurrency, StringComparer.OrdinalIgnoreCase)
            .Select(group => new
            {
                Currency = group.Key,
                Amount = group.Sum(execution => decimal.Parse(execution.ExecFee, System.Globalization.CultureInfo.InvariantCulture))
            })
            .ToList() ?? [];

        if (executionFees.Count == 1)
        {
            feeCurrency = executionFees[0].Currency.ToUpperInvariant();
            feeAmount = executionFees[0].Amount;
        }
        else if (order.CumFeeDetail.Count == 1)
        {
            var feeDetail = order.CumFeeDetail.Single();
            feeCurrency = feeDetail.Key.ToUpperInvariant();
            decimal.TryParse(feeDetail.Value, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out feeAmount);
        }
        else if (decimal.TryParse(order.CumExecFee, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var legacyFee)
            && legacyFee > 0)
        {
            _logger.LogWarning("Bybit order {OrderId} returned a fee without currency; quote accounting will not assume USDT", order.OrderId);
            return new ResolvedBybitFee(legacyFee, "UNKNOWN", 0m, null);
        }

        if (feeAmount == 0 || feeCurrency is null)
            return new ResolvedBybitFee(0m, null, 0m, null);

        var quoteValue = feeCurrency.Equals(quoteSymbol, StringComparison.OrdinalIgnoreCase)
            ? feeAmount
            : feeCurrency.Equals(baseSymbol, StringComparison.OrdinalIgnoreCase)
                ? feeAmount * executionPrice
                : 0m;

        if (quoteValue == 0m && !feeCurrency.Equals(quoteSymbol, StringComparison.OrdinalIgnoreCase)
            && !feeCurrency.Equals(baseSymbol, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning("Bybit order {OrderId} fee currency {FeeCurrency} cannot be converted to {QuoteCurrency}",
                order.OrderId, feeCurrency, quoteSymbol);
        }

        var executionId = executions is not null
            ? executions
                .Where(execution => string.Equals(execution.FeeCurrency, feeCurrency, StringComparison.OrdinalIgnoreCase))
                .Select(execution => execution.ExecId)
                .FirstOrDefault(id => !string.IsNullOrWhiteSpace(id))
            : null;

        return new ResolvedBybitFee(feeAmount, feeCurrency, quoteValue, executionId);
    }

    private async Task ReconcileExistingOrderFeeAsync(
        BybitOrderData order,
        Account account,
        string baseSymbol,
        decimal price,
        IReadOnlyList<BybitExecutionData>? executions,
        CancellationToken cancellationToken,
        bool applyCashBalance)
    {
        var cryptoAsset = account.CryptoAssets.FirstOrDefault(asset => asset.Symbol.Equals(baseSymbol, StringComparison.OrdinalIgnoreCase));
        var cryptoTransaction = cryptoAsset?.Transactions.FirstOrDefault(transaction => transaction.ExchangeOrderId == order.OrderId);
        if (cryptoAsset is null || cryptoTransaction is null)
            return;

        var accountTransaction = await _context.AccountTransactions
            .FirstOrDefaultAsync(transaction =>
                EF.Property<int?>(transaction, "AccountId") == account.Id &&
                transaction.CryptoAssetId == cryptoAsset.Id &&
                (transaction.ExchangeTransactionId == order.OrderId || transaction.Notes.Contains(order.OrderId)), cancellationToken);
        if (accountTransaction is null)
            return;

        var fee = ResolveFee(order, executions, baseSymbol, price);
        var previousQuoteValue = accountTransaction.FeeInQuoteValue;
        var currentQuoteValue = fee.QuoteValue ?? 0m;
        var delta = currentQuoteValue - previousQuoteValue;

        if (applyCashBalance && delta != 0)
        {
            if (accountTransaction.TransactionType == EAccountTransactionType.Out)
                account.SubtractFromBalance(delta);
            else if (accountTransaction.TransactionType == EAccountTransactionType.In)
                account.AddToBalance(-delta);
        }

        accountTransaction.UpdateFee(fee.Amount, fee.Currency, fee.QuoteValue, fee.ExecutionId);
        cryptoTransaction.UpdateFee(fee.Amount, fee.Currency, fee.QuoteValue, fee.ExecutionId);
        cryptoAsset.RecalculateFromTransactions(_transferCostPolicy);
        await _context.SaveChangesAsync(cancellationToken);
    }

    private sealed record ResolvedBybitFee(decimal Amount, string? Currency, decimal? QuoteValue, string? ExecutionId);

    private static readonly string[] UsdQuoteCurrencies = ["USDT", "USDC", "USD"];

    internal static bool IsUsdQuoted(string tradingPair) =>
        UsdQuoteCurrencies.Any(quote => tradingPair.EndsWith(quote, StringComparison.OrdinalIgnoreCase));

    // Key stored in AccountTransactions.ExchangeTransactionId. The on-chain txID is kept when present so rows saved
    // before Bybit record ids were used still match; otherwise Bybit's own unique record id identifies the record.
    // Lookups are scoped to the account: two accounts can legitimately share a txID (one withdraws, the other receives).
    internal static string? DepositKey(BybitDepositWithdrawalRow row) =>
        !string.IsNullOrWhiteSpace(row.TxId) ? row.TxId
        : !string.IsNullOrWhiteSpace(row.Id) ? $"bybit-deposit-{row.Id}"
        : null;

    internal static string? WithdrawalKey(BybitDepositWithdrawalRow row) =>
        !string.IsNullOrWhiteSpace(row.TxId) ? row.TxId
        : !string.IsNullOrWhiteSpace(row.WithdrawId) ? $"bybit-withdraw-{row.WithdrawId}"
        : null;

    private static bool IsCashCoin(string symbol) => BybitCashBalance.CashCoins.Contains(symbol, StringComparer.OrdinalIgnoreCase);

    private static bool IsTransferMatch(Account account, string accountType, string memberId)
    {
        if (account.AccountType == EAccountType.Manual && account.Name == "main")
            return accountType.Equals("FUND", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(memberId);

        return account.AccountType == EAccountType.Exchange
            && (accountType.Equals("UNIFIED", StringComparison.OrdinalIgnoreCase)
                || accountType.Equals("FUND", StringComparison.OrdinalIgnoreCase))
            && string.Equals(account.ExternalId, memberId, StringComparison.Ordinal);
    }

    // Price at the time an event happened, from Bybit's candles. Only when Bybit has no {coin}USDT candle does it fall back
    // to today's CoinMarketCap price. A failed candle request throws, so the event is retried rather than mispriced.
    private async Task<decimal> GetPriceAtAsync(string symbol, DateTimeOffset at, CancellationToken cancellationToken)
    {
        if (_bybitService is not null && await _bybitService.GetSpotPriceAtAsync(symbol, at, cancellationToken) is { } price)
            return price;

        _logger.LogWarning("Bybit sync: no {Symbol}USDT candle at {At}; using the current CoinMarketCap price", symbol, at);
        return await GetMarketPriceAsync(symbol, cancellationToken);
    }

    private async Task<decimal> GetMarketPriceAsync(string symbol, CancellationToken cancellationToken)
    {
        try
        {
            var quote = await _coinMarketCapService.GetQuoteBySymbol(symbol.ToUpperInvariant());
            if (quote?.Data != null && quote.Data.Any())
            {
                var coin = quote.Data.First().Value;
                return coin.Quote?.USD?.Price ?? 0;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not fetch market price for {Symbol}, using 0", symbol);
        }
        return 0;
    }
}
