using api.Data;
using api.Exchanges.Models;
using api.Exchanges.Queries;
using api.Shared;
using MediatR;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace api.Exchanges.Commands;

public sealed record BackfillBybitAccountCommand(int UserId, int AccountId, DateOnly FromDate) : IRequest<Response>;

public sealed class BackfillBybitAccountCommandHandler : IRequestHandler<BackfillBybitAccountCommand, Response>
{
    private readonly DataContext _context;
    private readonly TimeProvider _clock;

    public BackfillBybitAccountCommandHandler(DataContext context, TimeProvider? clock = null)
    {
        _context = context;
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<Response> Handle(BackfillBybitAccountCommand request, CancellationToken cancellationToken)
    {
        var account = await _context.Accounts
            .AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Id == request.AccountId
                && candidate.UserId == request.UserId
                && !candidate.IsDeleted
                && candidate.Enabled
                && candidate.AccountType == api.Cryptos.Models.EAccountType.Exchange
                && candidate.Exchange == "Bybit", cancellationToken);

        if (account is null)
            return new Response("Bybit exchange account not found", false, 404);

        if (string.IsNullOrWhiteSpace(account.ExternalId))
            return new Response("Bybit account must be mapped to a Bybit UID before running a historical import.", false, 400);

        var nowUtc = _clock.GetUtcNow().UtcDateTime;
        var fromUtc = request.FromDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);

        if (fromUtc >= nowUtc)
            return new Response("The import date must be before now.", false, 400);

        if (fromUtc < nowUtc.AddYears(-2))
            return new Response("Bybit history imports can cover at most two years.", false, 400);

        var syncStatus = await _context.SyncStatuses
            .AsNoTracking()
            .FirstOrDefaultAsync(status => status.UserId == account.UserId
                && status.AccountId == account.Id
                && status.ExchangeName == "Bybit", cancellationToken);
        if (syncStatus is null)
            return new Response("Bybit sync is not configured for this account", false, 400);

        if (!syncStatus.IsEnabled)
            return new Response("Bybit sync is disabled for this account", false, 400);

        var integrationEnabled = await _context.ExchangeIntegrations
            .AsNoTracking()
            .Where(integration => integration.UserId == account.UserId && integration.Exchange == "Bybit")
            .Select(integration => (bool?)integration.Enabled)
            .SingleOrDefaultAsync(cancellationToken) ?? true;
        if (!integrationEnabled)
            return new Response("Bybit integration is disconnected or auto-paused", false, 400);

        var hasActiveJob = await _context.ExchangeBackfillJobs
            .AsNoTracking()
            .AnyAsync(job => job.AccountId == account.Id
                && job.Exchange == "Bybit"
                && (job.Status == ExchangeBackfillJob.QueuedStatus || job.Status == ExchangeBackfillJob.RunningStatus),
                cancellationToken);
        if (hasActiveJob)
            return new Response("A historical import is already queued or running for this account.", false, 409);

        var job = new ExchangeBackfillJob(account.UserId, account.Id, "Bybit", fromUtc, nowUtc, nowUtc);
        _context.ExchangeBackfillJobs.Add(job);

        try
        {
            await _context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex))
        {
            return new Response("A historical import is already queued or running for this account.", false, 409);
        }

        return new Response(
            "Bybit historical import queued successfully.",
            true,
            ExchangeBackfillJobDto.FromModel(job, account.Name));
    }

    private static bool IsUniqueConstraintViolation(DbUpdateException ex)
        => ex.InnerException is SqlException { Number: 2601 or 2627 };
}
