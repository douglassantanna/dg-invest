using Microsoft.Extensions.Options;
using api.AzureKeyVault;
using api.CoinMarketCap.Service;
using api.Cryptos.Models;
using api.Data;
using api.Exchanges.Bybit;
using api.Exchanges.Models;
using api.Models.Cryptos;
using Microsoft.EntityFrameworkCore;

namespace api.Exchanges.Services;

public sealed class BybitAccountSyncService : IBybitAccountSyncService
{
    private readonly TransferCostPolicy _transferCostPolicy;
    private readonly int _backfillWindowsPerCycle;
    private static readonly TimeSpan SyncOverlap = TimeSpan.FromMinutes(5);
    // Bybit order and transfer history accept at most 7 days per request (deposits and withdrawals 30).
    private static readonly TimeSpan MaxWindow = TimeSpan.FromDays(7);
    // Lookback when a status has no checkpoint at all (legacy rows without BybitCredentialsSetAt);
    // matches Bybit's own 30-day default for deposit and withdrawal history.
    private static readonly TimeSpan InitialLookback = TimeSpan.FromDays(30);
    // Caps the catch-up work of a single run; a checkpoint further behind resumes on the next run.
    private const int MaxWindowsPerSync = 8;

    private readonly IBybitService _bybitService;
    private readonly IBybitOrderSyncService _orderSyncService;
    private readonly IKeyVaultService _keyVaultService;
    private readonly DataContext _context;
    private readonly ICoinMarketCapService _coinMarketCapService;
    private readonly ILogger<BybitAccountSyncService> _logger;

    public BybitAccountSyncService(
        IBybitService bybitService,
        IBybitOrderSyncService orderSyncService,
        IKeyVaultService keyVaultService,
        DataContext context,
        ICoinMarketCapService coinMarketCapService,
        ILogger<BybitAccountSyncService> logger,
        IOptions<CostBasisSettings>? costBasisSettings = null,
        IOptions<BybitSettings>? bybitSettings = null)
    {
        _bybitService = bybitService;
        _orderSyncService = orderSyncService;
        _keyVaultService = keyVaultService;
        _context = context;
        _coinMarketCapService = coinMarketCapService;
        _logger = logger;
        _transferCostPolicy = costBasisSettings?.Value.TransferCostPolicy ?? TransferCostPolicy.Legacy;
        _backfillWindowsPerCycle = Math.Max(1, bybitSettings?.Value.BackfillWindowsPerCycle ?? 4);
    }

    public Task<BybitAccountSyncResult> SyncAsync(Account account, CancellationToken cancellationToken)
        => SyncAsync(account, cancellationToken, retriedWithFreshCredentials: false);

    private async Task<BybitAccountSyncResult> SyncAsync(Account account, CancellationToken cancellationToken, bool retriedWithFreshCredentials)
    {
        try
        {
            var userId = account.UserId;
            var accountId = account.Id;
            var syncStatus = await _context.SyncStatuses
                .FirstOrDefaultAsync(status => status.UserId == userId
                    && status.AccountId == accountId
                    && status.ExchangeName == "Bybit", cancellationToken);

            if (syncStatus is null)
            {
                _logger.LogInformation("Bybit sync: no sync status for user {UserId}, account {AccountId} (credentials may predate safeguard), skipping",
                    userId, accountId);
                return BybitAccountSyncResult.Skipped("Bybit sync is not configured for this account");
            }

            if (!syncStatus.IsEnabled)
            {
                _logger.LogInformation("Bybit sync: account {AccountId} is disabled, skipping", accountId);
                return BybitAccountSyncResult.Skipped("Bybit sync is disabled for this account");
            }

            if (!await IsIntegrationEnabledAsync(userId, cancellationToken))
                return BybitAccountSyncResult.Skipped("Bybit integration is disconnected or auto-paused");

            var apiKey = await BybitCredentialReader.ReadAsync(_keyVaultService, userId, accountId, "api-key", cancellationToken);
            var apiSecret = await BybitCredentialReader.ReadAsync(_keyVaultService, userId, accountId, "api-secret", cancellationToken);

            if (apiKey.IsUnavailable || apiSecret.IsUnavailable)
            {
                const string errorMessage = "Credential storage is temporarily unavailable";
                await _orderSyncService.MarkSyncStatusErrorAsync(userId, accountId, errorMessage, cancellationToken);
                return BybitAccountSyncResult.Failed(errorMessage, 503);
            }

            if (string.IsNullOrWhiteSpace(apiKey.Value) || string.IsNullOrWhiteSpace(apiSecret.Value))
            {
                // Record the state so a stale error is not shown forever; write only when it changes.
                if (syncStatus.Status != SyncStatus.NotConfiguredStatus)
                {
                    syncStatus.MarkNotConfigured();
                    await _context.SaveChangesAsync(cancellationToken);
                }

                const string errorMessage = "Bybit credentials are not configured for this account";
                return BybitAccountSyncResult.Skipped(errorMessage);
            }

            var region = BybitEndpoints.Parse(syncStatus.Region);
            await EnsureHistoryLoadedAsync(account, cancellationToken);

            // Fetch from the checkpoint to now in explicit windows of at most 7 days. With only a
            // startTime, Bybit returns startTime + 7 days for orders/transfers (silently dropping
            // newer items) and rejects deposits/withdrawals older than 30 days with 131002.
            var now = DateTimeOffset.UtcNow;
            var cutoff = syncStatus.LastSyncAt ?? syncStatus.BybitCredentialsSetAt;
            var windowStart = cutoff is { } dateTime
                ? new DateTimeOffset(dateTime.Subtract(SyncOverlap), TimeSpan.Zero)
                : now - InitialLookback;
            var events = new List<SyncEvent>();
            var partlyOpenOrderIds = new HashSet<string>(StringComparer.Ordinal);
            for (var windowCount = 0; windowStart < now && windowCount < MaxWindowsPerSync; windowCount++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var windowEnd = windowStart + MaxWindow < now ? windowStart + MaxWindow : now;
                events.AddRange(await CollectEventsAsync(
                    apiKey.Value, apiSecret.Value, region, (windowStart, windowEnd), dropOutsideWindow: false, account, cancellationToken, partlyOpenOrderIds));
                windowStart = windowEnd;
            }

            var pending = await ResolvePendingOrdersAsync(account, apiKey.Value, apiSecret.Value, region, events, cancellationToken);

            var checkpointAt = windowStart.UtcDateTime;

            // Process every Bybit event in time order so a buy is applied after the deposit,
            // transfer or sell that funded it. Cash is not mutated per event: Bybit is the source
            // of truth for cash, so it is reconciled to the wallet once all events are recorded.
            //
            // An item that can never be imported (a coin CoinMarketCap does not know, unparseable data, a record
            // without an id) is logged as Failed and skipped, so it cannot block the account forever. Temporary
            // failures (network, database, CoinMarketCap outage) throw, fail the run and keep the checkpoint.
            await PreWarmMissingEventSymbolsAsync(account, events, cancellationToken);

            var skipped = 0;
            string? lastOrderId = null;

            foreach (var syncEvent in events.OrderBy(item => item.Timestamp).ThenBy(item => item.Kind))
            {
                if (!await ProcessEventAsync(syncEvent, account, region, apiKey.Value, apiSecret.Value, "RestPoll", cancellationToken))
                    skipped++;

                if (syncEvent.Value is BybitOrderData order)
                    lastOrderId = order.OrderId;
            }

            await SavePendingOrdersAsync(account, pending, partlyOpenOrderIds, cancellationToken);
            await ReconcileCurrentCryptoBalancesAsync(account, apiKey.Value, apiSecret.Value, region, cancellationToken);
            await SyncCashBalanceAsync(account, apiKey.Value, apiSecret.Value, region, cancellationToken);

            await _orderSyncService.UpsertSyncStatusAsync(userId, accountId, lastOrderId, cancellationToken, checkpointAt);
            if (skipped > 0)
            {
                var warning = SkippedItemsWarning(skipped);
                _logger.LogWarning("Bybit sync for account {AccountId} skipped {Skipped} item(s) that could not be imported", accountId, skipped);
                await _orderSyncService.MarkSyncStatusWarningAsync(userId, accountId, warning, cancellationToken);
                return BybitAccountSyncResult.Succeeded($"Bybit account {account.Name} synchronized. {warning}");
            }

            return BybitAccountSyncResult.Succeeded($"Bybit account {account.Name} synchronized successfully");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("Bybit sync canceled for account {AccountId}", account.Id);
            throw;
        }
        catch (BybitApiException ex)
        {
            var failure = BybitApiFailureClassifier.Classify(ex);
            if (failure.Kind == BybitApiFailureKind.PermanentCredential && !retriedWithFreshCredentials)
            {
                // Credentials are cached per process for up to 24h, and saving through the API only clears the
                // API's cache. After a reconnect, the Functions host may still hold the revoked key: retry once with
                // values re-read from Key Vault before treating the rejection as permanent and pausing.
                BybitCredentialReader.Invalidate(_keyVaultService, account.UserId, account.Id);
                return await SyncAsync(account, cancellationToken, retriedWithFreshCredentials: true);
            }

            if (failure.Kind == BybitApiFailureKind.RateLimited)
                return RateLimited(account, failure);

            var message = BybitErrorMessages.Describe(ex, "sync request");
            await MarkErrorAsync(account, message, cancellationToken);
            if (failure.Kind == BybitApiFailureKind.PermanentCredential)
                await PauseForPermanentCredentialFailureAsync(account, failure, message, cancellationToken);
            return BybitAccountSyncResult.Failed(message, 400, failure.Kind, failure.Code, failure.Endpoint);
        }
        catch (BybitRateLimitException ex)
        {
            return RateLimited(account, BybitApiFailureClassifier.Classify(ex));
        }
        catch (BybitTransportException ex)
        {
            var message = BybitErrorMessages.Unreachable(ex.Endpoint);
            await MarkErrorAsync(account, message, cancellationToken);
            return BybitAccountSyncResult.Failed(message, 503, BybitApiFailureKind.Transport, "transport", ex.Endpoint);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Bybit sync failed for account {AccountId}", account.Id);
            await MarkErrorAsync(account, ex.Message, cancellationToken);
            return BybitAccountSyncResult.Failed(ex.Message);
        }
    }

    public async Task<BybitAccountSyncResult> BackfillAsync(Account account, DateTime fromUtc, CancellationToken cancellationToken)
    {
        var start = new DateTimeOffset(DateTime.SpecifyKind(fromUtc, DateTimeKind.Utc));
        var end = DateTimeOffset.UtcNow;
        if (start >= end)
            return BybitAccountSyncResult.Failed("The import date must be before now.", 400);

        if (start < end.AddYears(-2))
            return BybitAccountSyncResult.Failed("Bybit history imports can cover at most two years.", 400);

        try
        {
            var syncStatus = await _context.SyncStatuses
                .FirstOrDefaultAsync(status => status.UserId == account.UserId
                    && status.AccountId == account.Id
                    && status.ExchangeName == "Bybit", cancellationToken);
            if (syncStatus is null)
                return BybitAccountSyncResult.Skipped("Bybit sync is not configured for this account");

            if (!syncStatus.IsEnabled)
                return BybitAccountSyncResult.Skipped("Bybit sync is disabled for this account");

            if (!await IsIntegrationEnabledAsync(account.UserId, cancellationToken))
                return BybitAccountSyncResult.Skipped("Bybit integration is disconnected or auto-paused");

            var apiKey = await BybitCredentialReader.ReadAsync(_keyVaultService, account.UserId, account.Id, "api-key", cancellationToken);
            var apiSecret = await BybitCredentialReader.ReadAsync(_keyVaultService, account.UserId, account.Id, "api-secret", cancellationToken);
            if (apiKey.IsUnavailable || apiSecret.IsUnavailable)
                return BybitAccountSyncResult.Failed(KeyVaultSecretReadResult.UnavailableMessage, 503);

            if (string.IsNullOrWhiteSpace(apiKey.Value) || string.IsNullOrWhiteSpace(apiSecret.Value))
                return BybitAccountSyncResult.Skipped("Bybit credentials are not configured for this account");

            var region = BybitEndpoints.Parse(syncStatus.Region);
            await EnsureHistoryLoadedAsync(account, cancellationToken);
            var events = new List<SyncEvent>();
            var windowStart = start;

            while (windowStart < end)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var windowEnd = windowStart.AddDays(7) < end ? windowStart.AddDays(7) : end;
                events.AddRange(await CollectEventsAsync(
                    apiKey.Value, apiSecret.Value, region, (windowStart, windowEnd), dropOutsideWindow: true, account, cancellationToken));
                windowStart = windowEnd;
            }

            await PreWarmMissingEventSymbolsAsync(account, events, cancellationToken);

            var processed = 0;
            var skipped = 0;
            string? lastOrderId = null;
            foreach (var backfillEvent in events.OrderBy(item => item.Timestamp).ThenBy(item => item.Kind))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var succeeded = await ProcessEventAsync(
                    backfillEvent, account, region, apiKey.Value, apiSecret.Value, "BybitBackfill", cancellationToken);

                // Same rule as the regular sync: an item that can never be imported is logged and skipped.
                if (!succeeded)
                {
                    skipped++;
                    continue;
                }

                if (backfillEvent.Value is BybitOrderData order)
                    lastOrderId = order.OrderId;
                processed++;
            }

            await ReconcileCurrentCryptoBalancesAsync(account, apiKey.Value, apiSecret.Value, region, cancellationToken);

            await _orderSyncService.UpsertSyncStatusAsync(
                account.UserId,
                account.Id,
                lastOrderId,
                cancellationToken,
                end.UtcDateTime);
            if (skipped > 0)
            {
                var warning = SkippedItemsWarning(skipped);
                await _orderSyncService.MarkSyncStatusWarningAsync(account.UserId, account.Id, warning, cancellationToken);
                return BybitAccountSyncResult.Succeeded($"Imported {processed} Bybit historical items without changing the cash balance. {warning}");
            }

            return BybitAccountSyncResult.Succeeded($"Imported {processed} Bybit historical items without changing the cash balance.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (BybitApiException ex)
        {
            var failure = BybitApiFailureClassifier.Classify(ex);
            if (failure.Kind == BybitApiFailureKind.RateLimited)
                return RateLimited(account, failure);

            var message = BybitErrorMessages.Describe(ex, "the historical import");
            if (failure.Kind == BybitApiFailureKind.PermanentCredential)
                await PauseForPermanentCredentialFailureAsync(account, failure, message, cancellationToken);
            return BybitAccountSyncResult.Failed(
                message,
                400,
                failure.Kind,
                failure.Code,
                failure.Endpoint);
        }
        catch (BybitRateLimitException ex)
        {
            return RateLimited(account, BybitApiFailureClassifier.Classify(ex));
        }
        catch (BybitTransportException ex)
        {
            return BybitAccountSyncResult.Failed(
                BybitErrorMessages.Unreachable(ex.Endpoint),
                503,
                BybitApiFailureKind.Transport,
                "transport",
                ex.Endpoint);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Bybit historical import failed for account {AccountId}", account.Id);
            return BybitAccountSyncResult.Failed("Bybit historical import failed. Check the sync logs for details.");
        }
    }

    public Task<BybitAccountSyncResult> ProcessBackfillJobAsync(
        Account account,
        ExchangeBackfillJob job,
        CancellationToken cancellationToken,
        int? maxWindows = null)
        => ProcessBackfillJobAsync(account, job, cancellationToken, maxWindows, retriedWithFreshCredentials: false);

    private async Task<BybitAccountSyncResult> ProcessBackfillJobAsync(
        Account account,
        ExchangeBackfillJob job,
        CancellationToken cancellationToken,
        int? maxWindows,
        bool retriedWithFreshCredentials)
    {
        var windowsProcessed = 0;
        try
        {
            var syncStatus = await _context.SyncStatuses
                .FirstOrDefaultAsync(status => status.UserId == account.UserId
                    && status.AccountId == account.Id
                    && status.ExchangeName == "Bybit", cancellationToken);
            if (syncStatus is null)
            {
                const string message = "Bybit sync is not configured for this account";
                job.MarkFailed(message, DateTime.UtcNow);
                await _context.SaveChangesAsync(cancellationToken);
                return BybitAccountSyncResult.Skipped(message);
            }

            if (!syncStatus.IsEnabled)
            {
                const string message = "Bybit sync is disabled for this account";
                job.MarkFailed(message, DateTime.UtcNow);
                await _context.SaveChangesAsync(cancellationToken);
                return BybitAccountSyncResult.Skipped(message);
            }

            if (!await IsIntegrationEnabledAsync(account.UserId, cancellationToken))
            {
                const string message = "Bybit integration is disconnected or auto-paused";
                job.MarkFailed(message, DateTime.UtcNow);
                await _context.SaveChangesAsync(cancellationToken);
                return BybitAccountSyncResult.Skipped(message);
            }

            var apiKey = await BybitCredentialReader.ReadAsync(_keyVaultService, account.UserId, account.Id, "api-key", cancellationToken);
            var apiSecret = await BybitCredentialReader.ReadAsync(_keyVaultService, account.UserId, account.Id, "api-secret", cancellationToken);
            if (apiKey.IsUnavailable || apiSecret.IsUnavailable)
            {
                job.RecordTransientFailure(KeyVaultSecretReadResult.UnavailableMessage, DateTime.UtcNow);
                await _context.SaveChangesAsync(cancellationToken);
                return BybitAccountSyncResult.Failed(KeyVaultSecretReadResult.UnavailableMessage, 503);
            }

            if (string.IsNullOrWhiteSpace(apiKey.Value) || string.IsNullOrWhiteSpace(apiSecret.Value))
            {
                const string message = "Bybit credentials are not configured for this account";
                job.MarkFailed(message, DateTime.UtcNow);
                await _context.SaveChangesAsync(cancellationToken);
                return BybitAccountSyncResult.Skipped(message);
            }

            var region = BybitEndpoints.Parse(syncStatus.Region);
            job.MarkRunning(DateTime.UtcNow);
            await _context.SaveChangesAsync(cancellationToken);

            await EnsureHistoryLoadedAsync(account, cancellationToken);

            var windowLimit = Math.Max(1, maxWindows ?? _backfillWindowsPerCycle);
            var end = new DateTimeOffset(DateTime.SpecifyKind(job.ToDateUtc, DateTimeKind.Utc));
            var windowStart = new DateTimeOffset(DateTime.SpecifyKind(job.CursorUtc, DateTimeKind.Utc));

            for (var windowCount = 0; windowStart < end && windowCount < windowLimit; windowCount++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var windowEnd = windowStart + MaxWindow < end ? windowStart + MaxWindow : end;
                var windowEvents = await CollectEventsAsync(
                    apiKey.Value, apiSecret.Value, region, (windowStart, windowEnd), dropOutsideWindow: true, account, cancellationToken);

                await PreWarmMissingEventSymbolsAsync(account, windowEvents, cancellationToken);

                var importedOrders = 0;
                var importedDeposits = 0;
                var importedWithdrawals = 0;
                var importedTransfers = 0;
                var skippedItems = 0;
                string? lastOrderId = null;

                foreach (var backfillEvent in windowEvents.OrderBy(item => item.Timestamp).ThenBy(item => item.Kind))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var succeeded = await ProcessEventAsync(
                        backfillEvent, account, region, apiKey.Value, apiSecret.Value, "BybitBackfill", cancellationToken);

                    if (!succeeded)
                    {
                        skippedItems++;
                        continue;
                    }

                    switch (backfillEvent.Kind)
                    {
                        case SyncEventKind.Order:
                            importedOrders++;
                            if (backfillEvent.Value is BybitOrderData order)
                                lastOrderId = order.OrderId;
                            break;
                        case SyncEventKind.Deposit:
                            importedDeposits++;
                            break;
                        case SyncEventKind.Withdrawal:
                            importedWithdrawals++;
                            break;
                        case SyncEventKind.InternalTransfer:
                        case SyncEventKind.UniversalTransfer:
                            importedTransfers++;
                            break;
                    }
                }

                job.RecordWindowProgress(
                    windowEnd.UtcDateTime,
                    importedOrders,
                    importedDeposits,
                    importedWithdrawals,
                    importedTransfers,
                    skippedItems,
                    lastOrderId,
                    DateTime.UtcNow);
                await _context.SaveChangesAsync(cancellationToken);
                windowsProcessed++;
                windowStart = windowEnd;
            }

            if (job.CursorUtc < job.ToDateUtc)
                return BybitAccountSyncResult.Succeeded($"Historical import in progress ({job.CalculateProgressPercent()}%).", windowsProcessed);

            await ReconcileCurrentCryptoBalancesAsync(account, apiKey.Value, apiSecret.Value, region, cancellationToken);

            await _orderSyncService.UpsertSyncStatusAsync(
                account.UserId,
                account.Id,
                job.LastOrderId,
                cancellationToken,
                job.ToDateUtc);
            if (job.SkippedItems > 0)
            {
                var warning = SkippedItemsWarning(job.SkippedItems);
                await _orderSyncService.MarkSyncStatusWarningAsync(account.UserId, account.Id, warning, cancellationToken);
            }

            job.MarkCompleted(DateTime.UtcNow);
            await _context.SaveChangesAsync(cancellationToken);

            var summary = job.SkippedItems > 0
                ? $"Imported {job.TotalImported} Bybit historical items without changing the cash balance. {SkippedItemsWarning(job.SkippedItems)}"
                : $"Imported {job.TotalImported} Bybit historical items without changing the cash balance.";
            return BybitAccountSyncResult.Succeeded(summary, windowsProcessed);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (BybitApiException ex)
        {
            var failure = BybitApiFailureClassifier.Classify(ex);
            if (failure.Kind == BybitApiFailureKind.PermanentCredential && !retriedWithFreshCredentials)
            {
                BybitCredentialReader.Invalidate(_keyVaultService, account.UserId, account.Id);
                return await ProcessBackfillJobAsync(account, job, cancellationToken, maxWindows, retriedWithFreshCredentials: true);
            }

            if (failure.Kind == BybitApiFailureKind.RateLimited)
            {
                job.RecordRateLimitPause(DateTime.UtcNow);
                await _context.SaveChangesAsync(cancellationToken);
                return RateLimited(account, failure);
            }

            var message = BybitErrorMessages.Describe(ex, "the historical import");
            if (failure.Kind == BybitApiFailureKind.PermanentCredential)
            {
                await PauseForPermanentCredentialFailureAsync(account, failure, message, cancellationToken);
                job.MarkFailed(message, DateTime.UtcNow);
            }
            else
            {
                job.RecordTransientFailure(message, DateTime.UtcNow);
            }

            await _context.SaveChangesAsync(cancellationToken);
            return BybitAccountSyncResult.Failed(message, 400, failure.Kind, failure.Code, failure.Endpoint, windowsProcessed);
        }
        catch (BybitRateLimitException ex)
        {
            job.RecordRateLimitPause(DateTime.UtcNow);
            await _context.SaveChangesAsync(cancellationToken);
            return RateLimited(account, BybitApiFailureClassifier.Classify(ex));
        }
        catch (BybitTransportException ex)
        {
            var message = BybitErrorMessages.Unreachable(ex.Endpoint);
            job.RecordTransientFailure(message, DateTime.UtcNow);
            await _context.SaveChangesAsync(cancellationToken);
            return BybitAccountSyncResult.Failed(message, 503, BybitApiFailureKind.Transport, "transport", ex.Endpoint, windowsProcessed);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Bybit historical import failed for account {AccountId} (job {JobId})", account.Id, job.Id);
            job.RecordTransientFailure("Bybit historical import failed. Check the sync logs for details.", DateTime.UtcNow);
            await _context.SaveChangesAsync(cancellationToken);
            return BybitAccountSyncResult.Failed("Bybit historical import failed. Check the sync logs for details.", windowsProcessed: windowsProcessed);
        }
    }

    public async Task<BybitAccountSyncResult> RecalculateAsync(Account account, CancellationToken cancellationToken)
    {
        try
        {
            var syncStatus = await _context.SyncStatuses
                .FirstOrDefaultAsync(status => status.UserId == account.UserId
                    && status.AccountId == account.Id
                    && status.ExchangeName == "Bybit", cancellationToken);
            if (syncStatus is null)
                return BybitAccountSyncResult.Skipped("Bybit sync is not configured for this account");

            if (!syncStatus.IsEnabled)
                return BybitAccountSyncResult.Skipped("Bybit sync is disabled for this account");

            if (!await IsIntegrationEnabledAsync(account.UserId, cancellationToken))
                return BybitAccountSyncResult.Skipped("Bybit integration is disconnected or auto-paused");

            var apiKey = await BybitCredentialReader.ReadAsync(_keyVaultService, account.UserId, account.Id, "api-key", cancellationToken);
            var apiSecret = await BybitCredentialReader.ReadAsync(_keyVaultService, account.UserId, account.Id, "api-secret", cancellationToken);

            if (apiKey.IsUnavailable || apiSecret.IsUnavailable)
                return BybitAccountSyncResult.Failed("Credential storage is temporarily unavailable", 503);

            if (string.IsNullOrWhiteSpace(apiKey.Value) || string.IsNullOrWhiteSpace(apiSecret.Value))
                return BybitAccountSyncResult.Skipped("Bybit credentials are not configured for this account");

            await EnsureHistoryLoadedAsync(account, cancellationToken);
            await ReconcileCurrentCryptoBalancesAsync(
                account,
                apiKey.Value,
                apiSecret.Value,
                BybitEndpoints.Parse(syncStatus.Region),
                cancellationToken);

            return BybitAccountSyncResult.Succeeded("Bybit crypto balances recalculated successfully");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (BybitApiException ex)
        {
            var failure = BybitApiFailureClassifier.Classify(ex);
            if (failure.Kind == BybitApiFailureKind.RateLimited)
                return RateLimited(account, failure);

            var message = BybitErrorMessages.Describe(ex, "balance reconciliation");
            if (failure.Kind == BybitApiFailureKind.PermanentCredential)
                await PauseForPermanentCredentialFailureAsync(account, failure, message, cancellationToken);
            return BybitAccountSyncResult.Failed(
                message,
                400,
                failure.Kind,
                failure.Code,
                failure.Endpoint);
        }
        catch (BybitRateLimitException ex)
        {
            return RateLimited(account, BybitApiFailureClassifier.Classify(ex));
        }
        catch (BybitTransportException ex)
        {
            return BybitAccountSyncResult.Failed(
                BybitErrorMessages.Unreachable(ex.Endpoint),
                503,
                BybitApiFailureKind.Transport,
                "transport",
                ex.Endpoint);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Bybit balance recalculation failed for account {AccountId}", account.Id);
            return BybitAccountSyncResult.Failed("Bybit balance recalculation failed. Check the sync logs for details.");
        }
    }

    private async Task ReconcileCurrentCryptoBalancesAsync(
        Account account,
        string apiKey,
        string apiSecret,
        BybitRegion region,
        CancellationToken cancellationToken)
    {
        var cryptoAssets = account.CryptoAssets
            .Where(asset => !BybitCashBalance.IsCashCoin(asset.Symbol))
            .ToList();

        foreach (var cashAsset in account.CryptoAssets.Where(asset => BybitCashBalance.IsCashCoin(asset.Symbol)))
        {
            cashAsset.ReconcileBalance(0);
        }

        foreach (var asset in cryptoAssets)
            asset.RecalculateFromTransactions(_transferCostPolicy);

        // Bybit's wallet-balance endpoint supports UNIFIED only. FUND balances
        // use a different account-coin endpoint.
        var walletResponse = await _bybitService.GetWalletBalanceAsync(
            apiKey,
            apiSecret,
            region,
            accountType: "UNIFIED",
            account.ExternalId);
        var currentBalances = new Dictionary<string, decimal>(
            BybitCashBalance.SumWalletBalances([walletResponse]),
            StringComparer.OrdinalIgnoreCase);
        var fundBalancesAvailable = false;
        try
        {
            var fundResponse = await _bybitService.GetAccountCoinBalancesAsync(
                apiKey,
                apiSecret,
                region,
                accountType: "FUND",
                account.ExternalId);
            fundBalancesAvailable = true;
            foreach (var coin in fundResponse.Result.Balance)
            {
                if (!string.IsNullOrWhiteSpace(coin.Coin))
                    currentBalances[coin.Coin] = currentBalances.GetValueOrDefault(coin.Coin)
                        + BybitCashBalance.ParseAccountCoinBalance(coin);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException
            && BybitApiFailureClassifier.Classify(ex).Kind == BybitApiFailureKind.Other)
        {
            _logger.LogDebug(ex,
                "Bybit balance reconciliation could not fetch FUND balances for account {AccountId}",
                account.Id);
        }

        var missingSymbols = currentBalances
            .Where(balance => balance.Value > 0
                && !BybitCashBalance.IsCashCoin(balance.Key)
                && !BybitCashBalance.IsFiatCoin(balance.Key))
            .Select(balance => balance.Key.Trim().ToUpperInvariant())
            .Where(symbol => !string.IsNullOrWhiteSpace(symbol)
                && !account.CryptoAssets.Any(asset => asset.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (missingSymbols.Count > 0)
        {
            var resolvedBySymbol = await FindKnownCryptoMetadataBatchAsync(missingSymbols, cancellationToken);
            var unresolvedSymbols = missingSymbols
                .Where(symbol => !resolvedBySymbol.ContainsKey(symbol))
                .ToArray();

            if (unresolvedSymbols.Length > 0)
            {
                try
                {
                    var quotes = await _coinMarketCapService.GetQuotesBySymbols(unresolvedSymbols);
                    if (quotes?.Data is not null)
                    {
                        foreach (var kvp in quotes.Data)
                        {
                            if (kvp.Value is not null)
                                resolvedBySymbol[kvp.Key] = (kvp.Value.Name, kvp.Value.Symbol, kvp.Value.Id);
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex,
                        "Bybit balance reconciliation failed to fetch CoinMarketCap metadata for {Count} symbol(s)",
                        unresolvedSymbols.Length);
                }
            }

            foreach (var symbol in missingSymbols)
            {
                if (!resolvedBySymbol.TryGetValue(symbol, out var metadata))
                {
                    _logger.LogWarning("Bybit balance reconciliation could not resolve CoinMarketCap metadata for {Symbol}", symbol);
                    continue;
                }

                var asset = new CryptoAsset(metadata.Name, metadata.Name, metadata.Symbol, metadata.CoinMarketCapId);
                if (account.AddCryptoAsset(asset).IsSuccess)
                {
                    cryptoAssets.Add(asset);
                    _logger.LogInformation(
                        "Bybit balance reconciliation created crypto asset {Symbol} (CMC ID {Id})",
                        metadata.Symbol,
                        metadata.CoinMarketCapId);
                }
            }
        }

        foreach (var asset in cryptoAssets)
        {
            if (!currentBalances.ContainsKey(asset.Symbol) && !fundBalancesAvailable)
            {
                _logger.LogWarning(
                    "Bybit balance reconciliation skipped {Symbol} for account {AccountId}; current balance is unavailable",
                    asset.Symbol,
                    account.Id);
                continue;
            }

            var currentBalance = currentBalances.GetValueOrDefault(asset.Symbol);
            if (asset.Balance != currentBalance)
            {
                _logger.LogWarning(
                    "Bybit balance reconciliation changed {Symbol} for account {AccountId}: historical {HistoricalBalance}, Bybit {BybitBalance}",
                    asset.Symbol,
                    account.Id,
                    asset.Balance,
                    currentBalance);
            }

            asset.ReconcileBalance(currentBalance);
        }

        await _context.SaveChangesAsync(cancellationToken);
    }

    private async Task<List<SyncEvent>> CollectEventsAsync(
        string apiKey,
        string apiSecret,
        BybitRegion region,
        (DateTimeOffset Start, DateTimeOffset End) window,
        bool dropOutsideWindow,
        Account account,
        CancellationToken cancellationToken,
        ISet<string>? partlyOpenOrderIds = null)
    {
        var accountId = account.Id;
        var events = new List<SyncEvent>();
        var startTime = window.Start.ToUnixTimeMilliseconds();
        var endTime = window.End.ToUnixTimeMilliseconds();

        // Backfill drops rows without a usable timestamp or outside the window. The incremental sync
        // keeps every row Bybit returned (timestamp-less rows ordered last); downstream processing is
        // idempotent, so a row returned by two adjacent windows is recorded once.
        void Add<T>(IEnumerable<T> rows, SyncEventKind kind, Func<T, DateTimeOffset?> timestampOf) where T : notnull
        {
            foreach (var row in rows)
            {
                var timestamp = timestampOf(row);
                if (dropOutsideWindow && (timestamp is null || timestamp < window.Start || timestamp >= window.End))
                    continue;
                events.Add(new SyncEvent(timestamp ?? DateTimeOffset.MaxValue, kind, row));
            }
        }

        var orders = await _bybitService.GetOrderHistoryAsync(apiKey, apiSecret, region, 50, startTime, cancellationToken, endTime);
        Add(orders.Where(IsExecuted), SyncEventKind.Order,
            order => TryGetTimestamp(order, out var timestamp) ? timestamp : null);

        // Order history is filtered by creation time: a limit order that fills after its window has passed is never
        // returned again. Fills are listed by execution time, so they catch it.
        // A partly filled order still open may be cancelled long after its window; remember it (see BybitPendingOrder).
        foreach (var order in orders.Where(order => order.OrderStatus == "PartiallyFilled" && !HasImportedOrder(account, order.OrderId)))
            partlyOpenOrderIds?.Add(order.OrderId);

        foreach (var lateOrder in await CollectLateFilledOrdersAsync(apiKey, apiSecret, region, startTime, endTime, orders, account, cancellationToken, partlyOpenOrderIds))
        {
            var timestamp = TryGetTimestamp(lateOrder.Order, out var filledAt) ? filledAt : (DateTimeOffset?)null;
            if (dropOutsideWindow && (timestamp is null || timestamp < window.Start || timestamp >= window.End))
                continue;
            events.Add(new SyncEvent(timestamp ?? DateTimeOffset.MaxValue, SyncEventKind.Order, lateOrder.Order, lateOrder.Fills));
        }

        var deposits = await _bybitService.GetDepositHistoryAsync(apiKey, apiSecret, region, 50, startTime, cancellationToken, endTime);
        Add(deposits, SyncEventKind.Deposit,
            deposit => TryGetTimestamp(deposit.SuccessAt, out var timestamp) ? timestamp : null);

        var withdrawals = await _bybitService.GetWithdrawalHistoryAsync(apiKey, apiSecret, region, 50, startTime, cancellationToken, endTime);
        Add(withdrawals, SyncEventKind.Withdrawal,
            withdrawal => TryGetTimestamp(withdrawal, out var timestamp) ? timestamp : null);

        var transfers = await TransfersOrEmptyAsync(
            () => _bybitService.GetInternalTransferHistoryAsync(apiKey, apiSecret, region, 50, startTime, cancellationToken, endTime),
            accountId, "internal", "transfer permissions");
        Add(transfers, SyncEventKind.InternalTransfer,
            transfer => TryGetTimestamp(transfer.Timestamp, out var timestamp) ? timestamp : null);

        var universalTransfers = await TransfersOrEmptyAsync(
            () => _bybitService.GetUniversalTransferHistoryAsync(apiKey, apiSecret, region, 50, startTime, cancellationToken, endTime),
            accountId, "universal", "Subaccount Transfer (master key) / SubMemberTransferList (sub-account key)");
        Add(universalTransfers, SyncEventKind.UniversalTransfer,
            transfer => TryGetTimestamp(transfer.Timestamp, out var timestamp) ? timestamp : null);

        return events;
    }

    private static string SkippedItemsWarning(int skipped) =>
        $"{skipped} Bybit item(s) could not be imported and were skipped; see the sync logs for the reason. "
        + "After fixing it (for example, adding a missing coin), run the historical import to bring them in.";

    // Transfers are optional data. Listing them needs a Wallet permission that read-only keys may not carry
    // (10005); without it, skip transfers instead of failing the whole sync, so orders, deposits and
    // withdrawals still import. Cash is reconciled from the wallet either way.
    private async Task<List<BybitInternalTransferRow>> TransfersOrEmptyAsync(
        Func<Task<List<BybitInternalTransferRow>>> fetch,
        int accountId,
        string transferKind,
        string requiredPermission)
    {
        try
        {
            return await fetch();
        }
        catch (BybitApiException ex) when (ex.RetCode == 10005)
        {
            _logger.LogWarning(
                "Bybit sync: the API key for account {AccountId} cannot list {TransferKind} transfers (10005); transfers are skipped. Enable Wallet > {RequiredPermission} on the key to import them.",
                accountId, transferKind, requiredPermission);
            return [];
        }
    }

    // A spot order that partly filled before being canceled still executed its filled quantity;
    // AvgPrice and CumExecQty describe only the executed part, so it is imported like a fill.
    private static bool IsExecuted(BybitOrderData order) =>
        order.OrderStatus == "Filled"
        || (order.OrderStatus == "PartiallyFilledCanceled"
            && decimal.TryParse(order.CumExecQty, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var executedQty)
            && executedQty > 0);

    // Events are recorded without touching account cash; callers reconcile cash to Bybit afterwards.
    private async Task<bool> ProcessEventAsync(
        SyncEvent syncEvent,
        Account account,
        BybitRegion region,
        string apiKey,
        string apiSecret,
        string importSource,
        CancellationToken cancellationToken) => syncEvent.Kind switch
    {
        SyncEventKind.Order => await ProcessOrderAsync((BybitOrderData)syncEvent.Value, account, region, apiKey, apiSecret, importSource, cancellationToken, syncEvent.Fills),
        SyncEventKind.Deposit => await _orderSyncService.ProcessDepositAsync((BybitDepositWithdrawalRow)syncEvent.Value, account, account.UserId, cancellationToken, applyCashBalance: false),
        SyncEventKind.Withdrawal => await _orderSyncService.ProcessWithdrawalAsync((BybitDepositWithdrawalRow)syncEvent.Value, account, account.UserId, cancellationToken, applyCashBalance: false),
        SyncEventKind.InternalTransfer or SyncEventKind.UniversalTransfer
            => await _orderSyncService.ProcessInternalTransferAsync((BybitInternalTransferRow)syncEvent.Value, account, account.UserId, cancellationToken, applyCashBalance: false),
        _ => false
    };

    private async Task<bool> ProcessOrderAsync(
        BybitOrderData order,
        Account account,
        BybitRegion region,
        string apiKey,
        string apiSecret,
        string importSource,
        CancellationToken cancellationToken,
        IReadOnlyList<BybitExecutionData>? prefetchedFills = null)
    {
        // An order already imported with its execution has its final fee: fetching executions again would cost one
        // Bybit call per order per run for nothing. Null tells the order sync to leave the stored fee as it is.
        IReadOnlyList<BybitExecutionData>? executions = prefetchedFills;
        if (executions is null && !HasImportedExecution(account, order.OrderId))
            executions = await TryGetExecutionHistoryAsync(apiKey, apiSecret, region, order.OrderId, cancellationToken);

        return await _orderSyncService.ProcessOrderAsync(
            order,
            account,
            account.UserId,
            importSource,
            cancellationToken,
            executions,
            applyCashBalance: false);
    }

    private static bool TryGetTimestamp(BybitOrderData order, out DateTimeOffset timestamp)
    {
        timestamp = default;
        return long.TryParse(order.CreatedTime, out var milliseconds)
            && TryGetTimestamp(milliseconds, out timestamp);
    }

    private static bool TryGetTimestamp(string? value, out DateTimeOffset timestamp)
    {
        if (long.TryParse(value, out var milliseconds))
            return TryGetTimestamp(milliseconds, out timestamp);

        return DateTimeOffset.TryParse(
            value,
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
            out timestamp);
    }

    private static bool TryGetTimestamp(BybitDepositWithdrawalRow withdrawal, out DateTimeOffset timestamp)
        => TryGetTimestamp(withdrawal.CreateTime ?? withdrawal.SuccessAt, out timestamp);

    private static bool TryGetTimestamp(long milliseconds, out DateTimeOffset timestamp)
    {
        timestamp = DateTimeOffset.FromUnixTimeMilliseconds(milliseconds);
        return true;
    }

    private enum SyncEventKind
    {
        Order,
        Deposit,
        Withdrawal,
        InternalTransfer,
        UniversalTransfer
    }

    // Fills: executions already fetched for the order (late-filled orders), so they are not requested again.
    private sealed record SyncEvent(DateTimeOffset Timestamp, SyncEventKind Kind, object Value, IReadOnlyList<BybitExecutionData>? Fills = null);

    private sealed record LateFilledOrder(BybitOrderData Order, IReadOnlyList<BybitExecutionData> Fills);

    // Orders with a fill in this window that order history did not return and that are not imported yet. The order
    // itself is looked up by id, so quantity and price are Bybit's totals: its fills may span more than the 7 days
    // Bybit returns by default, so they are never summed into the order. Still open, or not found: remembered as pending.
    private async Task<List<LateFilledOrder>> CollectLateFilledOrdersAsync(
        string apiKey,
        string apiSecret,
        BybitRegion region,
        long startTime,
        long endTime,
        IReadOnlyCollection<BybitOrderData> listedOrders,
        Account account,
        CancellationToken cancellationToken,
        ISet<string>? partlyOpenOrderIds)
    {
        List<BybitExecutionData> fills;
        try
        {
            fills = await _bybitService.GetExecutionsAsync(apiKey, apiSecret, region, startTime, endTime, cancellationToken);
        }
        catch (BybitApiException ex) when (BybitApiFailureClassifier.Classify(ex).Kind == BybitApiFailureKind.Other)
        {
            _logger.LogWarning("Bybit sync: fill list unavailable for account {AccountId} ({RetCode}); late-filled limit orders are not checked in this window",
                account.Id, ex.RetCode);
            return [];
        }

        var listedOrderIds = listedOrders.Select(order => order.OrderId).ToHashSet(StringComparer.Ordinal);
        var candidates = fills
            .Select(fill => fill.OrderId)
            .Where(orderId => !string.IsNullOrWhiteSpace(orderId) && !listedOrderIds.Contains(orderId) && !HasImportedOrder(account, orderId))
            .Distinct(StringComparer.Ordinal);

        var lateOrders = new List<LateFilledOrder>();
        foreach (var orderId in candidates)
        {
            var order = await _bybitService.GetOrderAsync(apiKey, apiSecret, region, orderId, cancellationToken);
            if (order is null || !IsExecuted(order))
            {
                partlyOpenOrderIds?.Add(orderId);
                continue;
            }

            var orderFills = await _bybitService.GetExecutionHistoryAsync(apiKey, apiSecret, region, orderId, cancellationToken);
            var lateOrder = DateByCompletion(order, orderFills, out var fillsComplete);
            _logger.LogInformation("Bybit sync: order {OrderId} closed as {Status} after its creation window; importing it ({FillCount} fill(s), complete: {Complete})",
                orderId, order.OrderStatus, orderFills.Count, fillsComplete);
            // Empty fills make the order sync take fees from the order itself instead of a partial sum.
            lateOrders.Add(new LateFilledOrder(lateOrder, fillsComplete ? orderFills : []));
        }

        return lateOrders;
    }

    private sealed record PendingOrders(IReadOnlySet<string> KnownIds, List<BybitPendingOrder> Resolved);

    // Checks the orders remembered as partly filled. Still open: kept. Closed with fills (partly filled then cancelled,
    // or filled): imported now through the normal order path. Imported already, closed without fills, or not found for
    // BybitPendingOrder.GiveUpAfter: dropped. No Bybit call when nothing is pending; otherwise one call lists the open
    // orders and only orders that left that list are looked up.
    private async Task<PendingOrders> ResolvePendingOrdersAsync(
        Account account,
        string apiKey,
        string apiSecret,
        BybitRegion region,
        List<SyncEvent> events,
        CancellationToken cancellationToken)
    {
        var pending = await _context.BybitPendingOrders
            .Where(order => order.AccountId == account.Id)
            .ToListAsync(cancellationToken);
        var knownIds = pending.Select(order => order.OrderId).ToHashSet(StringComparer.Ordinal);
        var collectedOrderIds = events
            .Where(syncEvent => syncEvent.Kind == SyncEventKind.Order && syncEvent.Value is BybitOrderData)
            .Select(syncEvent => ((BybitOrderData)syncEvent.Value).OrderId)
            .ToHashSet(StringComparer.Ordinal);
        var resolved = pending
            .Where(order => HasImportedOrder(account, order.OrderId) || collectedOrderIds.Contains(order.OrderId))
            .ToList();
        var toCheck = pending.Except(resolved).ToList();
        if (toCheck.Count == 0)
            return new PendingOrders(knownIds, resolved);

        HashSet<string> openIds;
        try
        {
            openIds = (await _bybitService.GetOpenOrdersAsync(apiKey, apiSecret, region, cancellationToken))
                .Select(order => order.OrderId)
                .ToHashSet(StringComparer.Ordinal);
        }
        catch (BybitApiException ex) when (BybitApiFailureClassifier.Classify(ex).Kind == BybitApiFailureKind.Other)
        {
            _logger.LogWarning("Bybit sync: open orders unavailable for account {AccountId} ({RetCode}); pending orders are checked next run",
                account.Id, ex.RetCode);
            return new PendingOrders(knownIds, resolved);
        }

        var now = DateTime.UtcNow;
        foreach (var pendingOrder in toCheck.Where(order => !openIds.Contains(order.OrderId)))
        {
            var order = await _bybitService.GetOrderAsync(apiKey, apiSecret, region, pendingOrder.OrderId, cancellationToken);
            if (order is null)
            {
                if (pendingOrder.IsExpired(now))
                {
                    _logger.LogWarning("Bybit sync: pending order {OrderId} for account {AccountId} not found for {Days} days; run the historical import to recover it",
                        pendingOrder.OrderId, account.Id, BybitPendingOrder.GiveUpAfter.TotalDays);
                    resolved.Add(pendingOrder);
                }
                continue;
            }

            if (IsExecuted(order))
            {
                var orderFills = await TryGetExecutionHistoryAsync(apiKey, apiSecret, region, order.OrderId, cancellationToken);
                var datedOrder = DateByCompletion(order, orderFills, out var fillsComplete);
                var timestamp = TryGetTimestamp(datedOrder, out var completedAt) ? completedAt : DateTimeOffset.MaxValue;
                _logger.LogInformation("Bybit sync: pending order {OrderId} closed as {Status}; importing it ({FillCount} fill(s), complete: {Complete})",
                    order.OrderId, order.OrderStatus, orderFills.Count, fillsComplete);
                // Empty fills make the order sync take fees from the order itself instead of a partial sum.
                events.Add(new SyncEvent(timestamp, SyncEventKind.Order, datedOrder, fillsComplete ? orderFills : []));
                resolved.Add(pendingOrder);
            }
            else if (order.OrderStatus is not ("New" or "PartiallyFilled" or "Untriggered"))
            {
                resolved.Add(pendingOrder);
            }
        }

        return new PendingOrders(knownIds, resolved);
    }

    private async Task<List<BybitExecutionData>> TryGetExecutionHistoryAsync(
        string apiKey,
        string apiSecret,
        BybitRegion region,
        string orderId,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _bybitService.GetExecutionHistoryAsync(apiKey, apiSecret, region, orderId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException
            && BybitApiFailureClassifier.Classify(ex).Kind == BybitApiFailureKind.Other)
        {
            _logger.LogDebug(ex, "Bybit execution history unavailable for order {OrderId}; using order fee details", orderId);
            return [];
        }
    }

    // Runs after the events were processed, so a resolved order is only dropped once it was imported.
    private async Task SavePendingOrdersAsync(Account account, PendingOrders pending, IEnumerable<string> partlyOpenOrderIds, CancellationToken cancellationToken)
    {
        _context.BybitPendingOrders.RemoveRange(pending.Resolved);
        var now = DateTime.UtcNow;
        foreach (var orderId in partlyOpenOrderIds.Where(orderId => !pending.KnownIds.Contains(orderId) && !HasImportedOrder(account, orderId)))
            _context.BybitPendingOrders.Add(new BybitPendingOrder(account.Id, orderId, now));

        if (_context.ChangeTracker.HasChanges())
            await _context.SaveChangesAsync(cancellationToken);
    }

    // Callers may pass only the account row (the timer does, so accounts that end up skipped never load their history).
    // Once the account will be synced, its assets and their transactions are loaded here; callers that already included
    // them (the API commands) are left as they are.
    private async Task EnsureHistoryLoadedAsync(Account account, CancellationToken cancellationToken)
    {
        var entry = _context.Entry(account);
        if (entry.State == EntityState.Detached)
            return;

        var assets = entry.Collection(a => a.CryptoAssets);
        if (assets.IsLoaded)
            return;

        await assets.Query().Include(asset => asset.Transactions).AsSplitQuery().LoadAsync(cancellationToken);
        assets.IsLoaded = true;
    }

    private static bool HasImportedOrder(Account account, string orderId) =>
        account.CryptoAssets.SelectMany(asset => asset.Transactions).Any(transaction => transaction.ExchangeOrderId == orderId);

    // A late order is dated by when it completed, not when it was placed: the last fill when the fills add up to the
    // order's filled quantity, otherwise the order's last update.
    private static BybitOrderData DateByCompletion(BybitOrderData order, IReadOnlyList<BybitExecutionData> fills, out bool fillsComplete)
    {
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        var filledQuantity = fills.Sum(fill => decimal.TryParse(fill.ExecQty, System.Globalization.NumberStyles.Any, culture, out var quantity) ? quantity : 0m);
        fillsComplete = fills.Count > 0
            && decimal.TryParse(order.CumExecQty, System.Globalization.NumberStyles.Any, culture, out var orderQuantity)
            && filledQuantity == orderQuantity;

        var completedAt = fillsComplete
            ? fills.Max(fill => long.TryParse(fill.ExecTime, out var executedAt) ? executedAt : 0L).ToString(culture)
            : string.IsNullOrWhiteSpace(order.UpdatedTime) ? order.CreatedTime : order.UpdatedTime;

        return new BybitOrderData
        {
            OrderId = order.OrderId,
            Symbol = order.Symbol,
            Side = order.Side,
            OrderType = order.OrderType,
            OrderStatus = order.OrderStatus,
            AvgPrice = order.AvgPrice,
            CumExecQty = order.CumExecQty,
            CumExecFee = order.CumExecFee,
            CumFeeDetail = order.CumFeeDetail,
            CreatedTime = completedAt,
            UpdatedTime = order.UpdatedTime,
            Category = order.Category
        };
    }

    private static bool HasImportedExecution(Account account, string orderId) =>
        account.CryptoAssets
            .SelectMany(asset => asset.Transactions)
            .Any(transaction => transaction.ExchangeOrderId == orderId && !string.IsNullOrEmpty(transaction.ExchangeExecutionId));

    private BybitAccountSyncResult RateLimited(Account account, BybitApiFailure failure)
    {
        _logger.LogWarning("Bybit rate limit ({Code}) at {Endpoint} for account {AccountId}; the next run retries",
            failure.Code, failure.Endpoint, account.Id);
        return BybitAccountSyncResult.Failed(BybitErrorMessages.RateLimited, 429, BybitApiFailureKind.RateLimited, failure.Code, failure.Endpoint);
    }

    // Bybit already executed every synced order, so its wallet is the source of truth for cash. The wallet is read once
    // per run, after the events are recorded: the same read sets the opening balance on the first sync and reconciles
    // cash afterwards. Only a complete read is used; a partial or failed read leaves cash unchanged.
    private async Task SyncCashBalanceAsync(
        Account account,
        string apiKey,
        string apiSecret,
        BybitRegion region,
        CancellationToken cancellationToken)
    {
        (decimal Total, bool IsComplete) cash;
        try
        {
            cash = await GetBybitCashBalanceAsync(account, apiKey, apiSecret, region);
        }
        // A rate limit is not an incomplete read: it fails the run (keeping the checkpoint) so the next run retries.
        catch (Exception ex) when (ex is not OperationCanceledException && !BybitApiFailureClassifier.IsRateLimit(ex))
        {
            _logger.LogWarning(ex, "Bybit cash reconciliation skipped for account {AccountId}: wallet balance unavailable", account.Id);
            return;
        }

        if (!cash.IsComplete)
        {
            _logger.LogWarning("Bybit cash reconciliation skipped for account {AccountId}: wallet balance read was incomplete", account.Id);
            return;
        }

        await _orderSyncService.ProcessOpeningBalanceAsync(account, account.UserId, cash.Total, cancellationToken);
        if (account.Balance == cash.Total)
            return;

        _logger.LogWarning(
            "Bybit cash reconciliation changed account {AccountId} cash: local {LocalBalance}, Bybit {BybitBalance}",
            account.Id,
            account.Balance,
            cash.Total);
        account.AddToBalance(cash.Total - account.Balance);
        await _context.SaveChangesAsync(cancellationToken);
    }

    private async Task<(decimal Total, bool IsComplete)> GetBybitCashBalanceAsync(
        Account account,
        string apiKey,
        string apiSecret,
        BybitRegion region)
    {
        var total = 0m;
        var isComplete = true;
        foreach (var accountType in new[] { "FUND", "UNIFIED" })
        {
            foreach (var coin in BybitCashBalance.CashCoins)
            {
                try
                {
                    var coinBalance = await _bybitService.GetAccountCoinBalanceAsync(
                        apiKey,
                        apiSecret,
                        region,
                        accountType,
                        coin,
                        account.ExternalId);
                    total += BybitCashBalance.FromAccountCoinBalance(coinBalance);
                }
                catch (Exception ex) when (ex is not OperationCanceledException
                    && BybitApiFailureClassifier.Classify(ex).Kind == BybitApiFailureKind.Other)
                {
                    isComplete = false;
                    _logger.LogDebug(ex, "Bybit sync: failed to fetch {AccountType} {Coin} balance for account {AccountId}",
                        accountType, coin, account.Id);
                }
            }
        }

        return (total, isComplete);
    }

    private async Task MarkErrorAsync(Account account, string message, CancellationToken cancellationToken)
    {
        try
        {
            await _orderSyncService.MarkSyncStatusErrorAsync(account.UserId, account.Id, message, cancellationToken);
        }
        catch (Exception error)
        {
            _logger.LogError(error, "Bybit sync: failed to persist error status for account {AccountId}", account.Id);
        }
    }

    private async Task PauseForPermanentCredentialFailureAsync(
        Account account,
        BybitApiFailure failure,
        string message,
        CancellationToken cancellationToken)
    {
        var integration = await _context.ExchangeIntegrations
            .SingleOrDefaultAsync(item => item.UserId == account.UserId && item.Exchange == "Bybit", cancellationToken);
        if (integration is null || !integration.Enabled)
            return;

        if (!integration.RecordPermanentCredentialFailure(
                failure.Code ?? "credential-rejected",
                message,
                failure.Endpoint ?? "Bybit API request",
                account.Id,
                DateTime.UtcNow))
            return;

        await _context.SaveChangesAsync(cancellationToken);
        BybitCredentialReader.Invalidate(_keyVaultService, account.UserId, null);
        var accountIds = await _context.Accounts
            .Where(candidate => candidate.UserId == account.UserId
                && !candidate.IsDeleted
                && candidate.AccountType == EAccountType.Exchange
                && candidate.Exchange == "Bybit")
            .Select(candidate => candidate.Id)
            .ToListAsync(cancellationToken);
        foreach (var accountId in accountIds)
            BybitCredentialReader.Invalidate(_keyVaultService, account.UserId, accountId);

        _logger.LogError(
            "Bybit integration automatically paused after permanent credential error for user {UserId}, account {AccountId}, error code {ErrorCode}, endpoint {Endpoint}",
            account.UserId,
            account.Id,
            integration.LastErrorCode,
            integration.LastErrorEndpoint);
    }

    private async Task PreWarmMissingEventSymbolsAsync(
        Account account,
        IReadOnlyList<SyncEvent> events,
        CancellationToken cancellationToken)
    {
        if (events.Count == 0)
            return;

        var candidateSymbols = events
            .Select(ExtractEventCoinSymbol)
            .Where(symbol => !string.IsNullOrWhiteSpace(symbol))
            .Select(symbol => symbol!.Trim().ToUpperInvariant())
            .Where(symbol => !BybitCashBalance.IsCashCoin(symbol)
                && !BybitCashBalance.IsFiatCoin(symbol)
                && !account.CryptoAssets.Any(asset => asset.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (candidateSymbols.Count == 0)
            return;

        var knownInDb = await FindKnownCryptoMetadataBatchAsync(candidateSymbols, cancellationToken);
        var unresolved = candidateSymbols
            .Where(symbol => !knownInDb.ContainsKey(symbol))
            .ToArray();

        if (unresolved.Length == 0)
            return;

        try
        {
            await _coinMarketCapService.GetQuotesBySymbols(unresolved);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex,
                "Bybit sync could not pre-warm CoinMarketCap metadata for {Count} symbol(s)",
                unresolved.Length);
        }
    }

    private async Task<Dictionary<string, (string Name, string Symbol, int CoinMarketCapId)>> FindKnownCryptoMetadataBatchAsync(
        List<string> normalizedSymbols,
        CancellationToken cancellationToken)
    {
        var resolved = new Dictionary<string, (string Name, string Symbol, int CoinMarketCapId)>(StringComparer.OrdinalIgnoreCase);
        if (normalizedSymbols.Count == 0)
            return resolved;

        var catalogMatches = await _context.Cryptos
            .AsNoTracking()
            .Where(c => normalizedSymbols.Contains(c.Symbol.ToUpper()) && c.CoinMarketCapId > 0)
            .Select(c => new { c.Name, c.Symbol, c.CoinMarketCapId })
            .ToListAsync(cancellationToken);

        foreach (var match in catalogMatches)
            resolved.TryAdd(match.Symbol, (match.Name, match.Symbol, match.CoinMarketCapId));

        return resolved;
    }

    private static string? ExtractEventCoinSymbol(SyncEvent syncEvent) => syncEvent.Value switch
    {
        BybitOrderData order => ExtractUsdQuotedBaseSymbol(order.Symbol),
        BybitDepositWithdrawalRow row => row.Coin,
        BybitInternalTransferRow transfer => transfer.Coin,
        _ => null
    };

    private static string? ExtractUsdQuotedBaseSymbol(string symbol)
    {
        if (string.IsNullOrWhiteSpace(symbol))
            return null;

        var upper = symbol.Trim().ToUpperInvariant();
        foreach (var quote in new[] { "USDT", "USDC", "USD" })
        {
            if (upper.EndsWith(quote, StringComparison.Ordinal) && upper.Length > quote.Length)
                return upper[..^quote.Length];
        }

        return null;
    }

    private async Task<bool> IsIntegrationEnabledAsync(int userId, CancellationToken cancellationToken)
    {
        var enabled = await _context.ExchangeIntegrations
            .Where(integration => integration.UserId == userId && integration.Exchange == "Bybit")
            .Select(integration => (bool?)integration.Enabled)
            .SingleOrDefaultAsync(cancellationToken);
        return enabled ?? true;
    }
}
