using api.Models.Cryptos;
using System.Text;
using System.Threading.RateLimiting;
using api.Authentication;
using api.AzureKeyVault;
using api.AzureStorage;
using api.AzureStorage.Blob;
using api.AzureStorage.Queue;
using api.CoinMarketCap;
using api.CoinMarketCap.Service;
using api.Cryptos.Repositories;
using api.Cryptos.TransactionStrategies;
using api.Cryptos.TransactionStrategies.Contracts;
using api.Cryptos.TransactionStrategies.Transactions;
using api.Data;
using api.Data.Repositories;
using api.Exchanges.Bybit;
using api.Exchanges.Services;
using api.Shared.Interfaces;
using api.RateLimiterPolicies;
using api.Users.Repositories;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using api.Cache;
using api.Email;
using api.Services;
using api.Services.Contracts;
using api.HealthCheck;

namespace api.Shared;

public static class ServiceExtensions
{
    public const string DefaultPolicy = "DefaultPolicy";
    public static IServiceCollection ConfigureJwt(this IServiceCollection services, IConfiguration config, IWebHostEnvironment env)
    {
        var jwtSettings = config.GetSection(nameof(JWTSettings)).Get<JWTSettings>();
        var key = Encoding.ASCII.GetBytes(jwtSettings.Secret);
        services.AddAuthentication(x =>
            {
                x.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
                x.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
            })
            .AddJwtBearer(x =>
            {
                x.RequireHttpsMetadata = !env.IsDevelopment();
                x.SaveToken = true;
                x.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuerSigningKey = true,
                    ValidateIssuer = true,
                    ValidateAudience = false,
                    ValidateLifetime = true,
                    ClockSkew = TimeSpan.Zero,
                    ValidIssuer = jwtSettings.Issuer,
                    IssuerSigningKey = new SymmetricSecurityKey(key)
                };
            });
        return services;
    }
    public static IServiceCollection ConfigureOptions(this IServiceCollection services, IConfiguration config)
    {
        services.Configure<JWTSettings>(config.GetSection(nameof(JWTSettings)));
        services.Configure<CoinMarketCapSettings>(config.GetSection(nameof(CoinMarketCapSettings)));
        services.Configure<AzureStorageSettings>(config.GetSection(nameof(AzureStorageSettings)));
        services.Configure<RateLimiterSettings>(config.GetSection(nameof(RateLimiterSettings)));
        services.Configure<MailtrapSettings>(config.GetSection(nameof(MailtrapSettings)));
        services.Configure<DatabaseHealthCheckOptions>(config.GetSection(nameof(DatabaseHealthCheckOptions)));
        services.Configure<HealthAlertRecipientsOptions>(config.GetSection(nameof(HealthAlertRecipientsOptions)));
        services.Configure<HealthPingOptions>(config.GetSection(nameof(HealthPingOptions)));
        services.Configure<RecalculationSettings>(config.GetSection(nameof(RecalculationSettings)));
        services.Configure<KeyVaultSettings>(config.GetSection(nameof(KeyVaultSettings)));
        services.Configure<BybitKeyVaultSettings>(config.GetSection(nameof(BybitKeyVaultSettings)));
        services.Configure<BybitSettings>(config.GetSection(nameof(BybitSettings)));
        services.Configure<MigrationsSettings>(config.GetSection("Migrations"));
        services.Configure<CostBasisSettings>(config.GetSection(nameof(CostBasisSettings)));
        return services;
    }
    public static IServiceCollection ConfigureServices(this IServiceCollection services)
    {
        services.AddScoped<IPasswordHelper, PasswordHelper>();
        services.AddScoped<ICoinMarketCapService, CoinMarketCapService>();
        services.AddSingleton(TimeProvider.System);
        services.AddScoped<IPriceService, PriceService>();
        services.AddScoped<IQueueService, QueueService>();
        services.AddSingleton<IJWTService, JWTService>();
        services.AddSingleton<IEmailService, MailtrapEmailService>();

        services.AddScoped(typeof(IBaseRepository<>), typeof(RepositoryBase<>));
        services.AddScoped<IUserRepository, UserRepository>();
        services.AddScoped<IUserPortfolioSnapshotsRepository, UserPortfolioSnapshots>();
        services.AddScoped<ICryptoRepository, CryptoRepository>();
        services.AddScoped<ICryptoAssetRepository, CryptoAssetRepository>();
        services.AddScoped<ITimeframeCalculator, TimeframeCalculator>();
        services.AddScoped<IHealthCheckService, HealthCheckService>();
        services.AddScoped<IHealthAlertService, HealthAlertService>();

        services.AddScoped<ITransactionService, TransactionService>();
        services.AddScoped<ITransactionStrategy, BuyTransaction>();
        services.AddScoped<ITransactionStrategy, SellTransaction>();
        services.AddScoped<ITransactionStrategy, FiatDepositTransaction>();
        services.AddScoped<ITransactionStrategy, WithdrawDepositTransaction>();
        services.AddScoped<ITransactionStrategy, CryptoDepositTransaction>();
        services.AddScoped<ITransactionStrategy, WithdrawCryptoTransaction>();
        services.AddScoped<ITransactionStrategy, TransferInTransaction>();
        services.AddScoped<ITransactionStrategy, TransferOutTransaction>();

        services.AddScoped<ICacheService, MemoryCacheService>();

        services.AddSingleton<IKeyVaultService, KeyVaultService>();
        services.AddScoped<IBybitService, BybitService>();
        services.AddScoped<IBlobStorageService, BlobStorageService>();
        services.AddScoped<IBybitOrderSyncService, BybitOrderSyncService>();
        services.AddScoped<IBybitAccountSyncService, BybitAccountSyncService>();
        services.AddScoped<IBybitCredentialSetService, BybitCredentialSetService>();

        return services;
    }

    public static IServiceCollection ConfigureFunctionServices(this IServiceCollection services, IConfiguration config)
    {
        services.AddTransient<IMarketDataService, MarketDataService>();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<ICoinMarketCapService, CoinMarketCapService>();
        services.AddSingleton<IEmailService, MailtrapEmailService>();
        services.AddScoped<IHealthAlertService, HealthAlertService>();
        services.AddScoped<IHealthCheckService, HealthCheckService>();
        services.AddScoped<IBybitService, BybitService>();
        services.AddScoped<IBlobStorageService, BlobStorageService>();
        services.AddScoped<IBybitOrderSyncService, BybitOrderSyncService>();
        services.AddScoped<IBybitAccountSyncService, BybitAccountSyncService>();
        services.AddScoped<ITransactionService, TransactionService>();
        services.AddScoped<ITransactionStrategy, BuyTransaction>();
        services.AddScoped<ITransactionStrategy, SellTransaction>();
        services.AddScoped<ITransactionStrategy, FiatDepositTransaction>();
        services.AddScoped<ITransactionStrategy, WithdrawDepositTransaction>();
        services.AddScoped<ITransactionStrategy, CryptoDepositTransaction>();
        services.AddScoped<ITransactionStrategy, WithdrawCryptoTransaction>();
        services.AddScoped<ITransactionStrategy, TransferInTransaction>();
        services.AddScoped<ITransactionStrategy, TransferOutTransaction>();
        services.AddSingleton<IJWTService, JWTService>();
        services.AddMemoryCache();
        services.AddScoped<ICacheService, MemoryCacheService>();
        services.AddScoped<IKeyVaultService, KeyVaultService>();
        services.Configure<HealthPingOptions>(config.GetSection(nameof(HealthPingOptions)));
        services.Configure<DatabaseHealthCheckOptions>(config.GetSection(nameof(DatabaseHealthCheckOptions)));
        services.Configure<HealthAlertRecipientsOptions>(config.GetSection(nameof(HealthAlertRecipientsOptions)));
        services.Configure<MailtrapSettings>(config.GetSection(nameof(MailtrapSettings)));
        services.Configure<CoinMarketCapSettings>(config.GetSection(nameof(CoinMarketCapSettings)));
        services.Configure<AzureStorageSettings>(config.GetSection(nameof(AzureStorageSettings)));
        services.Configure<BybitSettings>(config.GetSection(nameof(BybitSettings)));
        services.Configure<CostBasisSettings>(config.GetSection(nameof(CostBasisSettings)));
        services.Configure<RecalculationSettings>(config.GetSection(nameof(RecalculationSettings)));
        services.Configure<KeyVaultSettings>(config.GetSection(nameof(KeyVaultSettings)));
        services.Configure<BybitKeyVaultSettings>(config.GetSection(nameof(BybitKeyVaultSettings)));

        var connectionString = config.GetValue<string>("DefaultConnection");
        if (string.IsNullOrEmpty(connectionString))
            throw new InvalidOperationException("Connection string 'DefaultConnection' is missing.");

        services.AddDbContext<DataContext>(options =>
        {
            options.UseSqlServer(connectionString, x => x.EnableRetryOnFailure());
        });

        return services;
    }

    public static IServiceCollection ConfigureDatabase(this IServiceCollection services, IConfiguration config)
    {
        services.AddDbContext<DataContext>(options =>
        {
            options.UseSqlServer(config.GetConnectionString("DefaultConnection"),
            x => x.EnableRetryOnFailure());
        });
        return services;
    }
    public static IServiceCollection ConfigureCORS(this IServiceCollection services, IConfiguration config)
    {
        var allowedOrigins = config.GetSection("AllowedOrigins").Get<string[]>() ?? [];
        services.AddCors(options =>
        {
            options.AddPolicy("Policy",
                policy =>
                {
                    policy.WithOrigins(allowedOrigins)
                          .AllowAnyHeader()
                          .AllowAnyMethod()
                          .AllowCredentials();
                });
        });
        return services;
    }
    public static IServiceCollection ConfigureCustomRateLimiter(this IServiceCollection services, IConfiguration config)
    {
        var rateLimiterSettings = config.GetSection(nameof(RateLimiterSettings)).Get<RateLimiterSettings>();

        if (!int.TryParse(rateLimiterSettings.RequestsPermitLimit, out var permitLimit))
        {
            permitLimit = 320;
        }

        if (!int.TryParse(rateLimiterSettings.WindowLimitInMinutes, out var windowLimitInMinutes))
        {
            windowLimitInMinutes = 1440;
        }

        services.AddRateLimiter(options =>
        {
            options.AddFixedWindowLimiter(policyName: DefaultPolicy, options =>
            {
                options.PermitLimit = permitLimit;
                options.Window = TimeSpan.FromMinutes(windowLimitInMinutes);
                options.QueueProcessingOrder = QueueProcessingOrder.OldestFirst;
                options.QueueLimit = 0;
            });
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        });
        return services;
    }
    public static IServiceCollection ConfiguraMemoryCache(this IServiceCollection services)
    {
        services.AddMemoryCache();
        return services;
    }
}
