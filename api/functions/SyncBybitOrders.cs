using api.AzureKeyVault;
using api.Cryptos.Models;
using api.Data;
using api.Exchanges.Bybit;
using api.Exchanges.Models;
using api.Exchanges.Services;
using api.Services.Contracts;
using Microsoft.Azure.Functions.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace functions;

public class SyncBybitOrders
{
    private const int DefaultBackfillWindowsPerCycle = 4;

    private readonly IBybitAccountSyncService _accountSyncService;
    private readonly IKeyVaultService _keyVaultService;
    private readonly DataContext _context;
    private readonly ILogger<SyncBybitOrders> _logger;
    private readonly IConfiguration _configuration;
    private readonly IEmailService _emailService;
    private readonly int _backfillWindowsPerCycle;

    public SyncBybitOrders(
        IBybitAccountSyncService accountSyncService,
        IKeyVaultService keyVaultService,
        DataContext context,
        ILogger<SyncBybitOrders> logger,
        IConfiguration configuration,
        IEmailService emailService,
        IOptions<BybitSettings>? bybitSettings = null)
    {
        _accountSyncService = accountSyncService;
        _keyVaultService = keyVaultService;
        _context = context;
        _logger = logger;
        _configuration = configuration;
        _emailService = emailService;
        _backfillWindowsPerCycle = Math.Max(1, bybitSettings?.Value.BackfillWindowsPerCycle ?? DefaultBackfillWindowsPerCycle);
    }

    [Function("SyncBybitOrders")]
    public async Task Run([TimerTrigger("0 */1 * * * *")] TimerInfo timer, FunctionContext context)
    {
        var cancellationToken = context.CancellationToken;

        var syncEnabled = _configuration.GetValue<bool>("BybitSync:Enabled");
        if (!syncEnabled)
        {
            _logger.LogDebug("SyncBybitOrders: feature flag BybitSync:Enabled is false, skipping");
            return;
        }

        try
        {
            await SendPendingPauseNotificationsAsync(cancellationToken);

            var eligibleAccounts = await GetEligibleAccountsAsync(cancellationToken);
            if (eligibleAccounts.Count == 0)
                return;

            var activeBackfillAccountIds = await GetActiveBackfillAccountIdsAsync(eligibleAccounts, cancellationToken);
            var userOutcomes = CreateUserOutcomeMap(eligibleAccounts);

            // Phase 1: fast incremental sync for every account that is NOT running a historical backfill.
            var rateLimited = await RunIncrementalSyncPhaseAsync(
                eligibleAccounts,
                activeBackfillAccountIds,
                userOutcomes,
                cancellationToken);

            // Phase 2: fair round-robin backfill processing within a global window budget per tick.
            if (!rateLimited)
                await RunBackfillPhaseAsync(eligibleAccounts, userOutcomes, cancellationToken);

            // Finalize: persist one aggregated integration outcome per user across both phases.
            await PersistUserCycleOutcomesAsync(userOutcomes, cancellationToken);
            await SendPendingPauseNotificationsAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("SyncBybitOrders: cancellation requested");
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SyncBybitOrders: unexpected error");
        }
    }

    // Only ids here: each account is loaded when its turn comes, and its assets and transactions are loaded by
    // the sync service only if it will actually sync (see BybitAccountSyncService.EnsureHistoryLoadedAsync).
    private async Task<List<EligibleAccount>> GetEligibleAccountsAsync(CancellationToken cancellationToken)
    {
        return await _context.Accounts
            .AsNoTracking()
            .Where(a => a.ExternalId != null
                        && a.Enabled
                        && !a.IsDeleted
                        && a.AccountType == EAccountType.Exchange
                        && a.Exchange == "Bybit"
                        && _context.ExchangeIntegrations
                            .Where(integration => integration.UserId == a.UserId && integration.Exchange == "Bybit")
                            .All(integration => integration.Enabled))
            .OrderBy(a => a.UserId).ThenBy(a => a.Id)
            .Select(a => new EligibleAccount(a.Id, a.UserId))
            .ToListAsync(cancellationToken);
    }

    private async Task<HashSet<int>> GetActiveBackfillAccountIdsAsync(
        IReadOnlyCollection<EligibleAccount> eligibleAccounts,
        CancellationToken cancellationToken)
    {
        var eligibleIds = eligibleAccounts.Select(account => account.Id).ToList();
        var activeIds = await _context.ExchangeBackfillJobs
            .AsNoTracking()
            .Where(job => eligibleIds.Contains(job.AccountId)
                && job.Exchange == "Bybit"
                && (job.Status == ExchangeBackfillJob.QueuedStatus || job.Status == ExchangeBackfillJob.RunningStatus))
            .Select(job => job.AccountId)
            .Distinct()
            .ToListAsync(cancellationToken);

        return activeIds.ToHashSet();
    }

    private static Dictionary<int, UserCycleOutcome> CreateUserOutcomeMap(IReadOnlyCollection<EligibleAccount> eligibleAccounts)
        => eligibleAccounts
            .GroupBy(account => account.UserId)
            .ToDictionary(
                group => group.Key,
                group => new UserCycleOutcome(group.Key, group.Select(account => account.Id).ToList()));

    private async Task<bool> RunIncrementalSyncPhaseAsync(
        IReadOnlyCollection<EligibleAccount> eligibleAccounts,
        HashSet<int> activeBackfillAccountIds,
        Dictionary<int, UserCycleOutcome> userOutcomes,
        CancellationToken cancellationToken)
    {
        foreach (var accountsByUser in eligibleAccounts.GroupBy(account => account.UserId))
        {
            var incrementalAccountIds = accountsByUser
                .Select(account => account.Id)
                .Where(accountId => !activeBackfillAccountIds.Contains(accountId))
                .ToList();

            if (incrementalAccountIds.Count == 0)
                continue;

            var outcome = userOutcomes[accountsByUser.Key];
            var rateLimited = await SyncUserIncrementalAccountsAsync(incrementalAccountIds, outcome, cancellationToken);

            // Release this user's accounts, assets and transactions before the next user.
            _context.ChangeTracker.Clear();

            // Bybit limits per IP, so every account would hit the same limit: stop the run and let the next one
            // retry. Nothing is recorded for the rate-limited user, so rate limits never count toward auto-pause.
            if (rateLimited)
            {
                _logger.LogWarning("SyncBybitOrders: Bybit rate limit reached during incremental sync; stopping this run, the next one retries");
                return true;
            }
        }

        return false;
    }

    private async Task<bool> SyncUserIncrementalAccountsAsync(
        IReadOnlyCollection<int> incrementalAccountIds,
        UserCycleOutcome outcome,
        CancellationToken cancellationToken)
    {
        foreach (var accountId in incrementalAccountIds)
        {
            var account = await _context.Accounts.SingleOrDefaultAsync(candidate => candidate.Id == accountId, cancellationToken);
            if (account is null)
                continue;

            var result = await _accountSyncService.SyncAsync(account, cancellationToken);
            if (result.FailureKind == BybitApiFailureKind.RateLimited)
            {
                outcome.MarkRateLimited();
                return true;
            }

            outcome.Record(account.Id, result);
            if (result.FailureKind is BybitApiFailureKind.Transport or BybitApiFailureKind.PermanentCredential)
                break;
        }

        return false;
    }

    private async Task RunBackfillPhaseAsync(
        IReadOnlyCollection<EligibleAccount> eligibleAccounts,
        Dictionary<int, UserCycleOutcome> userOutcomes,
        CancellationToken cancellationToken)
    {
        var activeJobs = await GetActiveBackfillJobsForRoundRobinAsync(eligibleAccounts, cancellationToken);
        if (activeJobs.Count == 0)
            return;

        var remainingBudget = _backfillWindowsPerCycle;
        var remainingJobs = activeJobs.Count;

        foreach (var jobInfo in activeJobs)
        {
            if (remainingBudget <= 0)
                break;

            var sliceBudget = Math.Max(1, remainingBudget / remainingJobs);
            var account = await _context.Accounts.SingleOrDefaultAsync(candidate => candidate.Id == jobInfo.AccountId, cancellationToken);
            var job = await _context.ExchangeBackfillJobs.SingleOrDefaultAsync(candidate => candidate.Id == jobInfo.JobId, cancellationToken);
            if (account is null || job is null || !job.IsActive)
            {
                remainingJobs--;
                _context.ChangeTracker.Clear();
                continue;
            }

            var outcome = userOutcomes[account.UserId];
            if (outcome.HasPermanentCredentialFailure)
            {
                remainingJobs--;
                _context.ChangeTracker.Clear();
                continue;
            }

            var result = await _accountSyncService.ProcessBackfillJobAsync(account, job, cancellationToken, sliceBudget);
            _context.ChangeTracker.Clear();

            if (result.FailureKind == BybitApiFailureKind.RateLimited)
            {
                outcome.MarkRateLimited();
                _logger.LogWarning("SyncBybitOrders: Bybit rate limit reached during backfill; stopping this run, the next one retries");
                break;
            }

            outcome.Record(account.Id, result);

            var windowsUsed = Math.Max(1, result.WindowsProcessed);
            remainingBudget -= windowsUsed;
            remainingJobs--;
        }
    }

    // Oldest UpdatedAtUtc first ensures fair round-robin across users: jobs that did not fit in this tick's
    // window budget stay oldest and are picked up first on the next minute.
    private async Task<List<ActiveBackfillJobRef>> GetActiveBackfillJobsForRoundRobinAsync(
        IReadOnlyCollection<EligibleAccount> eligibleAccounts,
        CancellationToken cancellationToken)
    {
        var eligibleIds = eligibleAccounts.Select(account => account.Id).ToList();
        return await _context.ExchangeBackfillJobs
            .AsNoTracking()
            .Where(job => eligibleIds.Contains(job.AccountId)
                && job.Exchange == "Bybit"
                && (job.Status == ExchangeBackfillJob.QueuedStatus || job.Status == ExchangeBackfillJob.RunningStatus))
            .OrderBy(job => job.UpdatedAtUtc)
            .ThenBy(job => job.Id)
            .Select(job => new ActiveBackfillJobRef(job.Id, job.AccountId))
            .ToListAsync(cancellationToken);
    }

    private async Task PersistUserCycleOutcomesAsync(
        Dictionary<int, UserCycleOutcome> userOutcomes,
        CancellationToken cancellationToken)
    {
        foreach (var outcome in userOutcomes.Values)
        {
            if (outcome.ClassifiedFailure is not null)
                await RecordIntegrationFailureAsync(outcome.UserId, outcome.AllAccountIds, outcome.ClassifiedFailure, outcome.FailureAccountId, cancellationToken);
            else if (outcome.WasRateLimited)
                continue;
            else if (outcome.OtherFailure is not null)
                await RecordNonTransportFailureAsync(outcome.UserId, outcome.OtherFailure, cancellationToken);
            else if (outcome.AnySuccessOrSkip)
                await RecordSuccessfulCycleAsync(outcome.UserId, cancellationToken);
        }
    }

    private async Task RecordIntegrationFailureAsync(
        int userId,
        IReadOnlyCollection<int> accountIds,
        BybitAccountSyncResult failure,
        int? accountId,
        CancellationToken cancellationToken)
    {
        var integration = await _context.ExchangeIntegrations
            .SingleOrDefaultAsync(item => item.UserId == userId && item.Exchange == "Bybit", cancellationToken);
        if (integration is null || !integration.Enabled)
            return;

        var now = DateTime.UtcNow;
        var paused = failure.FailureKind == BybitApiFailureKind.PermanentCredential
            ? integration.RecordPermanentCredentialFailure(
                failure.ErrorCode ?? "credential-rejected",
                failure.Message,
                failure.Endpoint ?? "Bybit API request",
                accountId,
                now)
            : integration.RecordTransportFailure(
                failure.ErrorCode ?? "transport",
                failure.Message,
                failure.Endpoint ?? "Bybit API request",
                accountId,
                now);

        await _context.SaveChangesAsync(cancellationToken);

        BybitCredentialReader.Invalidate(_keyVaultService, userId, null);
        foreach (var userAccountId in accountIds)
            BybitCredentialReader.Invalidate(_keyVaultService, userId, userAccountId);

        if (paused)
        {
            _logger.LogError(
                "Bybit integration automatically paused for user {UserId}, account {AccountId}, error code {ErrorCode}, endpoint {Endpoint}, consecutive transport failures {FailureCount}",
                userId,
                accountId,
                integration.LastErrorCode,
                integration.LastErrorEndpoint,
                integration.ConsecutiveTransportFailures);
        }
        else
        {
            _logger.LogDebug(
                "Bybit integration transport failure for user {UserId}, account {AccountId}, retry {FailureCount} of {Threshold}, endpoint {Endpoint}",
                userId,
                accountId,
                integration.ConsecutiveTransportFailures,
                ExchangeIntegration.TransportFailurePauseThreshold,
                integration.LastErrorEndpoint);
        }
    }

    private async Task RecordSuccessfulCycleAsync(int userId, CancellationToken cancellationToken)
    {
        var integration = await _context.ExchangeIntegrations
            .SingleOrDefaultAsync(item => item.UserId == userId && item.Exchange == "Bybit" && item.Enabled, cancellationToken);
        if (integration is null)
            return;

        integration.MarkSyncCycleSucceeded(DateTime.UtcNow);
        await _context.SaveChangesAsync(cancellationToken);
    }

    private async Task RecordNonTransportFailureAsync(int userId, BybitAccountSyncResult failure, CancellationToken cancellationToken)
    {
        var integration = await _context.ExchangeIntegrations
            .SingleOrDefaultAsync(item => item.UserId == userId && item.Exchange == "Bybit" && item.Enabled, cancellationToken);
        if (integration is null)
            return;

        integration.MarkNonTransportFailure(failure.Message, null, DateTime.UtcNow);
        await _context.SaveChangesAsync(cancellationToken);
        _logger.LogDebug("Bybit sync recorded a non-transport failure for user {UserId}: {Message}", userId, failure.Message);
    }

    private async Task SendPendingPauseNotificationsAsync(CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var pending = await _context.ExchangeIntegrations
            .Where(item => item.Exchange == "Bybit"
                && item.Status == ExchangeIntegration.AutoPausedStatus
                && item.PauseNotificationSentAt == null
                && item.PauseNotificationAttempts < ExchangeIntegration.MaxPauseNotificationAttempts)
            .ToListAsync(cancellationToken);

        foreach (var integration in pending)
        {
            if (!integration.CanAttemptPauseNotification(now))
                continue;

            var user = await _context.Users.SingleOrDefaultAsync(candidate => candidate.Id == integration.UserId, cancellationToken);
            var sent = false;
            try
            {
                if (user is null)
                    throw new InvalidOperationException($"User {integration.UserId} no longer exists.");

                await _emailService.SendBybitIntegrationPausedAlertAsync(
                    new BybitIntegrationPausedAlert(
                        user.FullName,
                        user.Email,
                        integration.UserId,
                        integration.LastErrorAccountId,
                        integration.LastErrorCode,
                        integration.LastErrorMessage ?? "Bybit sync failed repeatedly.",
                        integration.LastErrorEndpoint,
                        integration.ConsecutiveTransportFailures,
                        integration.AutoPausedAt ?? now),
                    cancellationToken);
                sent = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Could not send Bybit auto-pause notification for user {UserId}, attempt {Attempt}",
                    integration.UserId, integration.PauseNotificationAttempts + 1);
            }

            integration.RecordPauseNotificationAttempt(now, sent);
            await _context.SaveChangesAsync(cancellationToken);
        }
    }

    private sealed record EligibleAccount(int Id, int UserId);
    private sealed record ActiveBackfillJobRef(int JobId, int AccountId);

    private sealed class UserCycleOutcome(int userId, IReadOnlyCollection<int> allAccountIds)
    {
        public int UserId { get; } = userId;
        public IReadOnlyCollection<int> AllAccountIds { get; } = allAccountIds;
        public BybitAccountSyncResult? ClassifiedFailure { get; private set; }
        public int? FailureAccountId { get; private set; }
        public BybitAccountSyncResult? OtherFailure { get; private set; }
        public bool WasRateLimited { get; private set; }
        public bool AnySuccessOrSkip { get; private set; }
        public bool HasPermanentCredentialFailure => ClassifiedFailure?.FailureKind == BybitApiFailureKind.PermanentCredential;

        public void MarkRateLimited() => WasRateLimited = true;

        public void Record(int accountId, BybitAccountSyncResult result)
        {
            if (result.FailureKind is BybitApiFailureKind.Transport or BybitApiFailureKind.PermanentCredential)
            {
                if (ClassifiedFailure is null
                    || (!HasPermanentCredentialFailure && result.FailureKind == BybitApiFailureKind.PermanentCredential))
                {
                    ClassifiedFailure = result;
                    FailureAccountId = accountId;
                }
                return;
            }

            if (!result.IsSuccess && !result.IsSkipped)
            {
                OtherFailure ??= result;
                return;
            }

            AnySuccessOrSkip = true;
        }
    }
}
