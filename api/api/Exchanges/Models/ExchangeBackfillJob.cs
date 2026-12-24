using api.Shared;

namespace api.Exchanges.Models;

public class ExchangeBackfillJob : Entity
{
    public const string QueuedStatus = "Queued";
    public const string RunningStatus = "Running";
    public const string CompletedStatus = "Completed";
    public const string FailedStatus = "Failed";
    public const int MaxConsecutiveTransientFailures = 5;
    private const int MaxErrorMessageLength = 1000;

    public int UserId { get; private set; }
    public int AccountId { get; private set; }
    public string Exchange { get; private set; } = string.Empty;
    public DateTime FromDateUtc { get; private set; }
    public DateTime ToDateUtc { get; private set; }
    public DateTime CursorUtc { get; private set; }
    public string Status { get; private set; } = QueuedStatus;
    public DateTime CreatedAtUtc { get; private set; }
    public DateTime? StartedAtUtc { get; private set; }
    public DateTime UpdatedAtUtc { get; private set; }
    public DateTime? CompletedAtUtc { get; private set; }
    public int ImportedOrders { get; private set; }
    public int ImportedDeposits { get; private set; }
    public int ImportedWithdrawals { get; private set; }
    public int ImportedTransfers { get; private set; }
    public int SkippedItems { get; private set; }
    public string? LastOrderId { get; private set; }
    public int ConsecutiveFailures { get; private set; }
    public string? ErrorMessage { get; private set; }

    public bool IsActive => Status is QueuedStatus or RunningStatus;
    public int TotalImported => ImportedOrders + ImportedDeposits + ImportedWithdrawals + ImportedTransfers;

    private ExchangeBackfillJob() { }

    public ExchangeBackfillJob(int userId, int accountId, string exchange, DateTime fromDateUtc, DateTime toDateUtc, DateTime? createdAtUtc = null)
    {
        var createdAt = DateTime.SpecifyKind(createdAtUtc ?? DateTime.UtcNow, DateTimeKind.Utc);
        var from = DateTime.SpecifyKind(fromDateUtc, DateTimeKind.Utc);
        var to = DateTime.SpecifyKind(toDateUtc, DateTimeKind.Utc);

        UserId = userId;
        AccountId = accountId;
        Exchange = exchange;
        FromDateUtc = from;
        ToDateUtc = to;
        CursorUtc = from;
        Status = QueuedStatus;
        CreatedAtUtc = createdAt;
        UpdatedAtUtc = createdAt;
    }

    public void MarkRunning(DateTime nowUtc)
    {
        var now = DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc);
        Status = RunningStatus;
        StartedAtUtc ??= now;
        UpdatedAtUtc = now;
    }

    public void RecordWindowProgress(
        DateTime cursorUtc,
        int importedOrders,
        int importedDeposits,
        int importedWithdrawals,
        int importedTransfers,
        int skippedItems,
        string? lastOrderId,
        DateTime nowUtc)
    {
        var now = DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc);
        var nextCursor = DateTime.SpecifyKind(cursorUtc, DateTimeKind.Utc);
        if (nextCursor > CursorUtc)
            CursorUtc = nextCursor > ToDateUtc ? ToDateUtc : nextCursor;

        ImportedOrders += importedOrders;
        ImportedDeposits += importedDeposits;
        ImportedWithdrawals += importedWithdrawals;
        ImportedTransfers += importedTransfers;
        SkippedItems += skippedItems;
        if (!string.IsNullOrWhiteSpace(lastOrderId))
            LastOrderId = lastOrderId;

        ConsecutiveFailures = 0;
        ErrorMessage = null;
        UpdatedAtUtc = now;
    }

    public void RecordRateLimitPause(DateTime nowUtc)
    {
        var now = DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc);
        Status = RunningStatus;
        StartedAtUtc ??= now;
        UpdatedAtUtc = now;
    }

    public bool RecordTransientFailure(string errorMessage, DateTime nowUtc)
    {
        var now = DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc);
        ConsecutiveFailures++;
        ErrorMessage = Truncate(errorMessage);
        UpdatedAtUtc = now;

        if (ConsecutiveFailures >= MaxConsecutiveTransientFailures)
        {
            Status = FailedStatus;
            CompletedAtUtc = now;
            return true;
        }

        Status = RunningStatus;
        StartedAtUtc ??= now;
        return false;
    }

    public void MarkCompleted(DateTime nowUtc)
    {
        var now = DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc);
        Status = CompletedStatus;
        CursorUtc = ToDateUtc;
        StartedAtUtc ??= now;
        CompletedAtUtc = now;
        UpdatedAtUtc = now;
        ConsecutiveFailures = 0;
        ErrorMessage = null;
    }

    public void MarkFailed(string errorMessage, DateTime nowUtc)
    {
        var now = DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc);
        Status = FailedStatus;
        ErrorMessage = Truncate(errorMessage);
        CompletedAtUtc = now;
        UpdatedAtUtc = now;
    }

    public int CalculateProgressPercent()
    {
        if (Status == CompletedStatus)
            return 100;

        var totalSpan = (ToDateUtc - FromDateUtc).TotalSeconds;
        if (totalSpan <= 0)
            return 0;

        var elapsed = Math.Clamp((CursorUtc - FromDateUtc).TotalSeconds, 0, totalSpan);
        return (int)Math.Floor((elapsed / totalSpan) * 100);
    }

    private static string Truncate(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return "Historical import failed.";

        return message.Length <= MaxErrorMessageLength
            ? message
            : message[..MaxErrorMessageLength];
    }
}
