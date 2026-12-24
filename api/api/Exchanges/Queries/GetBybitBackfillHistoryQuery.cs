using api.Data;
using api.Exchanges.Models;
using api.Shared;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace api.Exchanges.Queries;

public sealed record GetBybitBackfillHistoryQuery(int UserId, int? AccountId = null, int Limit = 50) : IRequest<Response>;

public sealed class GetBybitBackfillHistoryQueryHandler : IRequestHandler<GetBybitBackfillHistoryQuery, Response>
{
    private const int DefaultLimit = 50;
    private const int MaxLimit = 200;

    private readonly DataContext _context;

    public GetBybitBackfillHistoryQueryHandler(DataContext context) => _context = context;

    public async Task<Response> Handle(GetBybitBackfillHistoryQuery request, CancellationToken cancellationToken)
    {
        var limit = request.Limit <= 0 ? DefaultLimit : Math.Min(request.Limit, MaxLimit);

        var accountNames = await _context.Accounts
            .AsNoTracking()
            .Where(account => account.UserId == request.UserId)
            .ToDictionaryAsync(account => account.Id, account => account.Name, cancellationToken);

        var query = _context.ExchangeBackfillJobs
            .AsNoTracking()
            .Where(job => job.UserId == request.UserId && job.Exchange == "Bybit");

        if (request.AccountId is { } accountId)
            query = query.Where(job => job.AccountId == accountId);

        var historyModels = await query
            .OrderByDescending(job => job.CreatedAtUtc)
            .ThenByDescending(job => job.Id)
            .Take(limit)
            .ToListAsync(cancellationToken);

        var activeModels = await query
            .Where(job => job.Status == ExchangeBackfillJob.QueuedStatus || job.Status == ExchangeBackfillJob.RunningStatus)
            .OrderByDescending(job => job.CreatedAtUtc)
            .ThenByDescending(job => job.Id)
            .ToListAsync(cancellationToken);

        ExchangeBackfillJobDto Map(ExchangeBackfillJob job) =>
            ExchangeBackfillJobDto.FromModel(job, accountNames.GetValueOrDefault(job.AccountId, $"Account #{job.AccountId}"));

        var activeJobs = activeModels.Select(Map).ToList();
        var history = historyModels.Select(Map).ToList();

        return new Response(
            string.Empty,
            true,
            new BybitBackfillHistoryResponse(activeJobs.FirstOrDefault(), activeJobs, history));
    }
}
