using Flurl;
using Flurl.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;

namespace api.CoinMarketCap.Service;

public class CoinMarketCapService : ICoinMarketCapService
{
    public static readonly TimeSpan SymbolQuoteCacheTtl = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan UnknownSymbolCacheTtl = TimeSpan.FromMinutes(10);
    private const int MaxSymbolsPerRequest = 100;
    private const int MaxRateLimitRetries = 2;
    private static readonly TimeSpan MaxRetryAfterDelay = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan[] DefaultRateLimitBackoff =
    [
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5)
    ];

    private readonly string quotesLatestEndpoint = "v2/cryptocurrency/quotes/latest";
    private readonly CoinMarketCapSettings _coinMarketCapSettings;
    private readonly ILogger<CoinMarketCapService> _logger;
    private readonly IMemoryCache? _cache;
    private readonly TimeProvider _clock;
    private readonly Func<TimeSpan, Task> _delay;

    public CoinMarketCapService(
        IOptions<CoinMarketCapSettings> coinMarketCapSettings,
        ILogger<CoinMarketCapService> logger,
        IMemoryCache? cache = null,
        TimeProvider? clock = null)
        : this(coinMarketCapSettings, logger, cache, clock, delay: null)
    {
    }

    internal CoinMarketCapService(
        IOptions<CoinMarketCapSettings> coinMarketCapSettings,
        ILogger<CoinMarketCapService> logger,
        IMemoryCache? cache,
        TimeProvider? clock,
        Func<TimeSpan, Task>? delay)
    {
        _coinMarketCapSettings = coinMarketCapSettings.Value;
        _logger = logger;
        _cache = cache;
        _clock = clock ?? TimeProvider.System;
        _delay = delay ?? Task.Delay;
    }

    public Task<GetQuoteResponse> GetQuoteBySymbol(string symbol)
        => GetQuotesBySymbols([symbol]);

    public async Task<GetQuoteResponse> GetQuotesBySymbols(string[] symbols)
    {
        var normalizedSymbols = symbols
            .Where(symbol => !string.IsNullOrWhiteSpace(symbol))
            .Select(symbol => symbol.Trim().ToUpperInvariant())
            .Where(IsValidSymbol)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var data = new Dictionary<string, Coin>(StringComparer.OrdinalIgnoreCase);
        var toFetch = new List<string>();
        var now = _clock.GetUtcNow();

        foreach (var symbol in normalizedSymbols)
        {
            if (_cache is not null && _cache.TryGetValue(SymbolCacheKey(symbol), out CachedSymbolQuote? cached) && cached is not null)
            {
                if (cached.Coin is not null && now - cached.FetchedAt < SymbolQuoteCacheTtl)
                {
                    data[symbol] = cached.Coin;
                    continue;
                }

                if (cached.Coin is null && now - cached.FetchedAt < UnknownSymbolCacheTtl)
                {
                    continue;
                }
            }

            toFetch.Add(symbol);
        }

        if (toFetch.Count == 0)
            return new GetQuoteResponse(new Status(0, null), data);

        var lastStatus = new Status(0, null);
        foreach (var chunk in toFetch.Chunk(MaxSymbolsPerRequest))
        {
            var symbolList = string.Join(",", chunk);
            var raw = await ExecuteWithRateLimitRetryAsync(
                "GetQuotesBySymbols",
                () => _coinMarketCapSettings.BaseUrl
                    .AppendPathSegment(quotesLatestEndpoint)
                    .WithHeader(_coinMarketCapSettings.Header, _coinMarketCapSettings.ApiKey)
                    .SetQueryParam("symbol", symbolList)
                    .GetStringAsync());

            var jObject = JObject.Parse(raw);
            var foundInChunk = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var fetchedAt = _clock.GetUtcNow();
            var dataToken = jObject["data"];
            if (dataToken is JObject dataObj)
            {
                foreach (var kvp in dataObj)
                {
                    var first = kvp.Value?.First;
                    if (first != null)
                    {
                        var coin = first.ToObject<Coin>();
                        if (coin != null)
                        {
                            data[kvp.Key] = coin;
                            foundInChunk.Add(kvp.Key);
                            CacheSymbolQuote(kvp.Key, coin, fetchedAt, SymbolQuoteCacheTtl);
                        }
                    }
                }
            }

            foreach (var requested in chunk)
            {
                if (!foundInChunk.Contains(requested))
                    CacheSymbolQuote(requested, null, fetchedAt, UnknownSymbolCacheTtl);
            }

            lastStatus = jObject["status"]?.ToObject<Status>() ?? lastStatus;
        }

        return new GetQuoteResponse(lastStatus, data);
    }

    public async Task<GetQuoteResponse> GetQuotesByIds(string[] ids)
    {
        string idList = FormatSymbolList(ids);

        var raw = await ExecuteWithRateLimitRetryAsync(
            "GetQuotesByIds",
            () => _coinMarketCapSettings.BaseUrl
                .AppendPathSegment(quotesLatestEndpoint)
                .WithHeader(_coinMarketCapSettings.Header, _coinMarketCapSettings.ApiKey)
                .SetQueryParam("id", idList)
                .GetStringAsync());

        var response = Newtonsoft.Json.JsonConvert.DeserializeObject<GetQuoteResponse>(raw);
        return response!;
    }

    private async Task<string> ExecuteWithRateLimitRetryAsync(string operation, Func<Task<string>> request)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await request();
            }
            catch (FlurlHttpException ex) when (ex.StatusCode == StatusCodes.Status429TooManyRequests && attempt < MaxRateLimitRetries)
            {
                var delay = ResolveRetryDelay(ex, attempt);
                _logger.LogWarning(
                    "{Operation}. CoinMarketCap rate limited (429). Retrying attempt {Attempt}/{MaxRetries} after {DelaySeconds}s.",
                    operation,
                    attempt + 1,
                    MaxRateLimitRetries,
                    delay.TotalSeconds);
                await _delay(delay);
            }
            catch (FlurlHttpException ex)
            {
                var body = await ex.GetResponseStringAsync();
                _logger.LogError(ex, "{Operation}. Error calling CoinMarketCap. Status: {Status}, Body: {Body}", operation, ex.StatusCode, body);
                throw;
            }
        }
    }

    private static TimeSpan ResolveRetryDelay(FlurlHttpException ex, int attempt)
    {
        if (ex.Call?.Response?.Headers is { } headers
            && headers.TryGetFirst("Retry-After", out var retryAfterRaw)
            && int.TryParse(retryAfterRaw, out var retryAfterSeconds)
            && retryAfterSeconds > 0)
        {
            var requested = TimeSpan.FromSeconds(retryAfterSeconds);
            return requested <= MaxRetryAfterDelay ? requested : MaxRetryAfterDelay;
        }

        return attempt < DefaultRateLimitBackoff.Length
            ? DefaultRateLimitBackoff[attempt]
            : DefaultRateLimitBackoff[^1];
    }

    private void CacheSymbolQuote(string symbol, Coin? coin, DateTimeOffset fetchedAt, TimeSpan ttl)
    {
        if (_cache is null)
            return;

        _cache.Set(
            SymbolCacheKey(symbol),
            new CachedSymbolQuote(coin, fetchedAt),
            new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = ttl });
    }

    private static bool IsValidSymbol(string symbol)
        => symbol.Length > 0 && symbol.All(char.IsAsciiLetterOrDigit);

    private static string SymbolCacheKey(string symbol) => $"cmc_symbol_quote_{symbol.ToUpperInvariant()}";

    private static string FormatSymbolList(string[] ids)
        => string.Join(",", ids.Select(id => id.Trim().ToUpperInvariant()));

    public decimal GetCryptoCurrencyPriceById(int coinMarketCapId, GetQuoteResponse cmpResponse)
    {
        if (cmpResponse?.Data != null)
        {
            if (cmpResponse.Data.TryGetValue(coinMarketCapId.ToString(), out var coin))
            {
                return coin.Quote.USD.Price ?? 0;
            }
        }
        return 0;
    }

    private sealed record CachedSymbolQuote(Coin? Coin, DateTimeOffset FetchedAt);
}
