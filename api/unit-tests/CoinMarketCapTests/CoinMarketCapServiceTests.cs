using api.CoinMarketCap;
using api.CoinMarketCap.Service;
using Flurl.Http;
using Flurl.Http.Testing;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace unit_tests.CoinMarketCapTests;

public class CoinMarketCapServiceTests
{
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero));
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly List<TimeSpan> _recordedDelays = [];

    private CoinMarketCapService CreateService() => new(
        Options.Create(new CoinMarketCapSettings
        {
            BaseUrl = "https://pro-api.coinmarketcap.com",
            Header = "X-CMC_PRO_API_KEY",
            ApiKey = "test-key"
        }),
        NullLogger<CoinMarketCapService>.Instance,
        _cache,
        _clock,
        delay =>
        {
            _recordedDelays.Add(delay);
            return Task.CompletedTask;
        });

    [Fact]
    public async Task GetQuotesBySymbols_ShouldBatchDeduplicateAndNormalizeInOneCall()
    {
        using var httpTest = new HttpTest();
        httpTest.RespondWith(QuotesJson(("BNB", 1839, "BNB", 650m), ("NIGHT", 99999, "Midnight", 0.12m)));
        var sut = CreateService();

        var response = await sut.GetQuotesBySymbols(["bnb", " NIGHT ", "BNB", "", "invalid symbol!"]);

        response.Data.Keys.Should().BeEquivalentTo(["BNB", "NIGHT"]);
        response.Data["BNB"].Id.Should().Be(1839);
        response.Data["NIGHT"].Quote.USD.Price.Should().Be(0.12m);
        httpTest.ShouldHaveCalled("https://pro-api.coinmarketcap.com/v2/cryptocurrency/quotes/latest*")
            .WithQueryParam("symbol", "BNB,NIGHT")
            .Times(1);
    }

    [Fact]
    public async Task GetQuotesBySymbols_ShouldReuseCachedQuotesAndOnlyFetchUncachedSymbols()
    {
        using var httpTest = new HttpTest();
        httpTest.RespondWith(QuotesJson(("BNB", 1839, "BNB", 650m)));
        httpTest.RespondWith(QuotesJson(("SOL", 5426, "Solana", 180m)));
        var sut = CreateService();

        var first = await sut.GetQuotesBySymbols(["BNB"]);
        _clock.Advance(TimeSpan.FromSeconds(30));
        var second = await sut.GetQuotesBySymbols(["BNB", "SOL"]);

        first.Data["BNB"].Id.Should().Be(1839);
        second.Data.Keys.Should().BeEquivalentTo(["BNB", "SOL"]);
        httpTest.CallLog.Should().HaveCount(2);
        httpTest.CallLog[1].Request.Url.QueryParams.FirstOrDefault("symbol").Should().Be("SOL");
    }

    [Fact]
    public async Task GetQuoteBySymbol_ShouldUseCachePopulatedByGetQuotesBySymbols()
    {
        using var httpTest = new HttpTest();
        httpTest.RespondWith(QuotesJson(("BNB", 1839, "BNB", 650m)));
        var sut = CreateService();

        await sut.GetQuotesBySymbols(["BNB"]);
        var single = await sut.GetQuoteBySymbol("bnb");

        single.Data["BNB"].Id.Should().Be(1839);
        httpTest.CallLog.Should().HaveCount(1);
    }

    [Fact]
    public async Task GetQuotesBySymbols_ShouldCacheUnknownSymbolsToAvoidRepeatedCalls()
    {
        using var httpTest = new HttpTest();
        httpTest.RespondWith("""{"status":{"error_code":0,"error_message":null},"data":{"UNKNOWN":[]}}""");
        var sut = CreateService();

        var first = await sut.GetQuoteBySymbol("UNKNOWN");
        _clock.Advance(TimeSpan.FromMinutes(2));
        var second = await sut.GetQuoteBySymbol("UNKNOWN");

        first.Data.Should().BeEmpty();
        second.Data.Should().BeEmpty();
        httpTest.CallLog.Should().HaveCount(1);
    }

    [Fact]
    public async Task GetQuotesBySymbols_WhenRateLimitedWith429_ShouldRetryWithBackoffAndSucceed()
    {
        using var httpTest = new HttpTest();
        httpTest.RespondWith("""{"status":{"error_code":1008,"error_message":"Rate limit"}}""", status: 429, headers: new { Retry_After = "3" });
        httpTest.RespondWith(QuotesJson(("BNB", 1839, "BNB", 650m)));
        var sut = CreateService();

        var response = await sut.GetQuotesBySymbols(["BNB"]);

        response.Data["BNB"].Id.Should().Be(1839);
        httpTest.CallLog.Should().HaveCount(2);
        _recordedDelays.Should().ContainSingle().Which.Should().Be(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task GetQuotesBySymbols_WhenRateLimitPersists_ShouldThrowAfterBoundedRetries()
    {
        using var httpTest = new HttpTest();
        httpTest.RespondWith("""{"status":{"error_code":1008,"error_message":"Rate limit"}}""", status: 429);
        httpTest.RespondWith("""{"status":{"error_code":1008,"error_message":"Rate limit"}}""", status: 429);
        httpTest.RespondWith("""{"status":{"error_code":1008,"error_message":"Rate limit"}}""", status: 429);
        var sut = CreateService();

        var act = () => sut.GetQuotesBySymbols(["BNB"]);

        await act.Should().ThrowAsync<FlurlHttpException>();
        httpTest.CallLog.Should().HaveCount(3);
        _recordedDelays.Should().HaveCount(2);
    }

    [Fact]
    public async Task GetQuotesBySymbols_WhenEmptyOrAllInvalid_ShouldNotCallCoinMarketCap()
    {
        using var httpTest = new HttpTest();
        var sut = CreateService();

        var response = await sut.GetQuotesBySymbols(["", "   ", "BAD SYMBOL"]);

        response.Data.Should().BeEmpty();
        httpTest.CallLog.Should().BeEmpty();
    }

    private static string QuotesJson(params (string Symbol, int Id, string Name, decimal Price)[] coins)
    {
        var entries = coins.Select(coin =>
            $"\"{coin.Symbol}\":[{{\"id\":{coin.Id},\"name\":\"{coin.Name}\",\"symbol\":\"{coin.Symbol}\",\"last_updated\":\"2026-12-24T12:00:00Z\",\"quote\":{{\"USD\":{{\"price\":{coin.Price.ToString(System.Globalization.CultureInfo.InvariantCulture)},\"last_updated\":\"2026-12-24T12:00:00Z\",\"percent_change_24h\":0}}}}}}]");
        return $"{{\"status\":{{\"error_code\":0,\"error_message\":null}},\"data\":{{{string.Join(",", entries)}}}}}";
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }
}
