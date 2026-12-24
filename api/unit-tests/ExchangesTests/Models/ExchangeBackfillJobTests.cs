using api.Exchanges.Models;

namespace unit_tests.ExchangesTests.Models;

public class ExchangeBackfillJobTests
{
    [Fact]
    public void RecordWindowProgress_AdvancesCursorAccumulatesCountersAndClearsTransientFailure()
    {
        var from = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var to = new DateTime(2026, 1, 29, 0, 0, 0, DateTimeKind.Utc);
        var job = new ExchangeBackfillJob(1, 10, "Bybit", from, to, to);

        job.MarkRunning(to.AddSeconds(5));
        job.RecordTransientFailure("temporary timeout", to.AddSeconds(10)).Should().BeFalse();
        job.ConsecutiveFailures.Should().Be(1);
        job.Status.Should().Be(ExchangeBackfillJob.RunningStatus);

        job.RecordWindowProgress(
            cursorUtc: from.AddDays(14),
            importedOrders: 3,
            importedDeposits: 1,
            importedWithdrawals: 2,
            importedTransfers: 4,
            skippedItems: 1,
            lastOrderId: "order-123",
            nowUtc: to.AddSeconds(20));

        job.CursorUtc.Should().Be(from.AddDays(14));
        job.ImportedOrders.Should().Be(3);
        job.ImportedDeposits.Should().Be(1);
        job.ImportedWithdrawals.Should().Be(2);
        job.ImportedTransfers.Should().Be(4);
        job.TotalImported.Should().Be(10);
        job.SkippedItems.Should().Be(1);
        job.LastOrderId.Should().Be("order-123");
        job.ConsecutiveFailures.Should().Be(0);
        job.ErrorMessage.Should().BeNull();
        job.CalculateProgressPercent().Should().Be(50);
    }

    [Fact]
    public void RecordTransientFailure_MarksJobFailedOnFifthConsecutiveFailure()
    {
        var from = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var to = new DateTime(2026, 1, 15, 0, 0, 0, DateTimeKind.Utc);
        var job = new ExchangeBackfillJob(1, 10, "Bybit", from, to, to);

        for (var attempt = 1; attempt < ExchangeBackfillJob.MaxConsecutiveTransientFailures; attempt++)
        {
            var failed = job.RecordTransientFailure($"error {attempt}", to.AddMinutes(attempt));
            failed.Should().BeFalse();
            job.Status.Should().Be(ExchangeBackfillJob.RunningStatus);
            job.CompletedAtUtc.Should().BeNull();
        }

        var finalFailed = job.RecordTransientFailure("error 5", to.AddMinutes(5));

        finalFailed.Should().BeTrue();
        job.Status.Should().Be(ExchangeBackfillJob.FailedStatus);
        job.ConsecutiveFailures.Should().Be(5);
        job.ErrorMessage.Should().Be("error 5");
        job.CompletedAtUtc.Should().Be(to.AddMinutes(5));
    }

    [Fact]
    public void MarkCompleted_SetsStatusCursorAnd100PercentProgress()
    {
        var from = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var to = new DateTime(2026, 1, 15, 0, 0, 0, DateTimeKind.Utc);
        var job = new ExchangeBackfillJob(1, 10, "Bybit", from, to, to);

        job.MarkCompleted(to.AddMinutes(3));

        job.Status.Should().Be(ExchangeBackfillJob.CompletedStatus);
        job.CursorUtc.Should().Be(to);
        job.CompletedAtUtc.Should().Be(to.AddMinutes(3));
        job.CalculateProgressPercent().Should().Be(100);
    }
}
