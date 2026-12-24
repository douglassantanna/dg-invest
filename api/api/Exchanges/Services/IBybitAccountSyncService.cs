using api.Cryptos.Models;
using api.Exchanges.Bybit;
using api.Exchanges.Models;

namespace api.Exchanges.Services;

public interface IBybitAccountSyncService
{
    Task<BybitAccountSyncResult> SyncAsync(Account account, CancellationToken cancellationToken);
    Task<BybitAccountSyncResult> BackfillAsync(Account account, DateTime fromUtc, CancellationToken cancellationToken);
    Task<BybitAccountSyncResult> ProcessBackfillJobAsync(
        Account account,
        ExchangeBackfillJob job,
        CancellationToken cancellationToken,
        int? maxWindows = null);
    Task<BybitAccountSyncResult> RecalculateAsync(Account account, CancellationToken cancellationToken);
}

public sealed record BybitAccountSyncResult(
    bool IsSuccess,
    bool IsSkipped,
    string Message,
    int StatusCode,
    BybitApiFailureKind FailureKind = BybitApiFailureKind.Other,
    string? ErrorCode = null,
    string? Endpoint = null,
    int WindowsProcessed = 0)
{
    public static BybitAccountSyncResult Succeeded(string message, int windowsProcessed = 0)
        => new(true, false, message, 200, WindowsProcessed: windowsProcessed);
    public static BybitAccountSyncResult Skipped(string message) => new(false, true, message, 400);
    public static BybitAccountSyncResult Failed(
        string message,
        int statusCode = 400,
        BybitApiFailureKind failureKind = BybitApiFailureKind.Other,
        string? errorCode = null,
        string? endpoint = null,
        int windowsProcessed = 0)
        => new(false, false, message, statusCode, failureKind, errorCode, endpoint, windowsProcessed);
}
