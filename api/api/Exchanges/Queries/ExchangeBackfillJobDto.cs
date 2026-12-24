using api.Exchanges.Models;

namespace api.Exchanges.Queries;

public sealed record ExchangeBackfillJobDto(
    int Id,
    int AccountId,
    string AccountName,
    string Exchange,
    string Status,
    DateTime FromDateUtc,
    DateTime ToDateUtc,
    DateTime CursorUtc,
    int ProgressPercent,
    DateTime CreatedAtUtc,
    DateTime? StartedAtUtc,
    DateTime UpdatedAtUtc,
    DateTime? CompletedAtUtc,
    int ImportedOrders,
    int ImportedDeposits,
    int ImportedWithdrawals,
    int ImportedTransfers,
    int TotalImported,
    int SkippedItems,
    string? ErrorMessage)
{
    public static ExchangeBackfillJobDto FromModel(ExchangeBackfillJob job, string accountName) => new(
        job.Id,
        job.AccountId,
        accountName,
        job.Exchange,
        job.Status,
        DateTime.SpecifyKind(job.FromDateUtc, DateTimeKind.Utc),
        DateTime.SpecifyKind(job.ToDateUtc, DateTimeKind.Utc),
        DateTime.SpecifyKind(job.CursorUtc, DateTimeKind.Utc),
        job.CalculateProgressPercent(),
        DateTime.SpecifyKind(job.CreatedAtUtc, DateTimeKind.Utc),
        job.StartedAtUtc is { } started ? DateTime.SpecifyKind(started, DateTimeKind.Utc) : null,
        DateTime.SpecifyKind(job.UpdatedAtUtc, DateTimeKind.Utc),
        job.CompletedAtUtc is { } completed ? DateTime.SpecifyKind(completed, DateTimeKind.Utc) : null,
        job.ImportedOrders,
        job.ImportedDeposits,
        job.ImportedWithdrawals,
        job.ImportedTransfers,
        job.TotalImported,
        job.SkippedItems,
        job.ErrorMessage);
}

public sealed record BybitBackfillHistoryResponse(
    ExchangeBackfillJobDto? ActiveJob,
    IReadOnlyList<ExchangeBackfillJobDto> ActiveJobs,
    IReadOnlyList<ExchangeBackfillJobDto> History);
