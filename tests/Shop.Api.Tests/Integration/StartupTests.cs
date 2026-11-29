using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shop.Api;
using Shop.Api.Auth;
using Shop.Api.Storage;

namespace Shop.Api.Tests.Integration;

/// <summary>
/// The app with the operator's environment variables set, as a pod would get them. All log output
/// (Debug and up) goes to <paramref name="logs"/> when given, for the FR-024 leak checks.
/// </summary>
public sealed class ShopApp : WebApplicationFactory<Program>
{
    public const string AdminPassword = "generated-admin-password";

    private readonly IReadOnlyDictionary<string, string?> env;
    private readonly LogSink? logs;
    private readonly TimeSpan? startupTimeout;
    private readonly IHostResolver? resolver;

    /// <param name="resolver">Replaces DNS for <c>TRUSTED_PROXY_HOST</c> (spec 004 FR-022 tests).</param>
    public ShopApp(
        IReadOnlyDictionary<string, string?> env,
        LogSink? logs = null,
        TimeSpan? startupTimeout = null,
        IHostResolver? resolver = null)
    {
        this.env = env;
        this.logs = logs;
        this.startupTimeout = startupTimeout;
        this.resolver = resolver;

        // Cookies are always Secure (spec 004 FR-025); the client talks HTTPS like a browser
        // behind the entry point, so its cookie jar sends them back.
        ClientOptions.BaseAddress = new Uri("https://localhost");
    }

    public static Dictionary<string, string?> BaseEnv() => new()
    {
        ["SHOP_NAME"] = "Acme",
        ["WALLET_ADDRESS"] = "0x5aAeb6053F3E94C9b9A09f33669435E7Ef1BeAed",
        ["ADMIN_PASSWORD"] = AdminPassword,
        ["TOKEN_ADDRESS"] = TestAccounts.Token,
    };

    /// <summary>Changes the app's services after its own registrations; set before the app starts.</summary>
    public Action<IServiceCollection>? ReplaceServices { get; init; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        if (ReplaceServices is not null)
        {
            builder.ConfigureTestServices(ReplaceServices);
        }

        foreach (var (key, value) in env)
        {
            builder.UseSetting(key, value);
        }

        if (logs is not null)
        {
            builder.ConfigureLogging(l => l.SetMinimumLevel(LogLevel.Debug).AddProvider(logs));
        }

        if (startupTimeout is { } timeout)
        {
            builder.ConfigureServices(s => s.Configure<HostOptions>(o => o.StartupTimeout = timeout));
        }

        if (resolver is not null)
        {
            builder.ConfigureServices(s => s.AddSingleton(resolver));
        }

        // TestServer has no peer address; this test-only header simulates the TCP peer.
        builder.ConfigureServices(s => s.AddSingleton<IStartupFilter, TestClientIpFilter>());
    }

    public const string ClientIpHeader = "X-Test-Client-IP";

    private sealed class TestClientIpFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                if (IPAddress.TryParse(context.Request.Headers[ClientIpHeader], out var ip))
                {
                    context.Connection.RemoteIpAddress = ip;
                }

                return nextMiddleware(context);
            });
            next(app);
        };
    }
}

/// <summary>Collects every log message and exception text written by the app.</summary>
public sealed class LogSink : ILoggerProvider
{
    private readonly List<string> _lines = [];

    public IReadOnlyList<string> Lines
    {
        get
        {
            lock (_lines)
            {
                return [.. _lines];
            }
        }
    }

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void Dispose()
    {
    }

    private void Add(string line)
    {
        lock (_lines)
        {
            _lines.Add(line);
        }
    }

    private sealed class Logger(LogSink sink, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            sink.Add($"{logLevel} {category}: {formatter(state, exception)} {exception}");
    }
}

/// <summary>Checkpoint for Phase 3: the app initialises its store and starts on either database.</summary>
public abstract class StartupContract
{
    protected abstract Task<Dictionary<string, string?>> EnvAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task StartsInitialisesAndAnswersHealth()
    {
        await using var app = new ShopApp(await EnvAsync());
        using var client = app.CreateClient();

        using var health = await client.GetAsync(new Uri("/healthz", UriKind.Relative), Ct);
        using var unknownApi = await client.GetAsync(new Uri("/api/nope", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknownApi.StatusCode);
        Assert.Equal("application/problem+json", unknownApi.Content.Headers.ContentType?.MediaType);

        var store = app.Services.GetRequiredService<IShopStore>();
        var admin = await store.GetAdminAsync(Ct);
        Assert.NotNull(admin);
        Assert.True(admin.Initial);
        var hasher = app.Services.GetRequiredService<IPasswordHasher<AdminUser>>();
        Assert.NotEqual(PasswordVerificationResult.Failed,
            hasher.VerifyHashedPassword(AdminUser.Instance, admin.PasswordHash, ShopApp.AdminPassword));
    }

    [Fact]
    public async Task SecondReplicaSharesTheStore()
    {
        var env = await EnvAsync();
        await using var first = new ShopApp(env);
        await using var second = new ShopApp(env);
        first.CreateClient().Dispose();
        second.CreateClient().Dispose();

        var a = await first.Services.GetRequiredService<IShopStore>().GetAdminAsync(Ct);
        var b = await second.Services.GetRequiredService<IShopStore>().GetAdminAsync(Ct);

        Assert.Equal(a, b);
    }
}

public sealed class PostgresStartupTests(PostgresContainer db) : StartupContract, IClassFixture<PostgresContainer>
{
    protected override async Task<Dictionary<string, string?>> EnvAsync()
    {
        var env = ShopApp.BaseEnv();
        env["DATABASE_URL"] = await db.CreateDatabaseAsync("shop_" + Guid.NewGuid().ToString("N"));
        return env;
    }
}

public sealed class RedisStartupTests(RedisContainer redis) : StartupContract, IClassFixture<RedisContainer>
{
    protected override Task<Dictionary<string, string?>> EnvAsync()
    {
        var env = ShopApp.BaseEnv();
        env["REDIS_URL"] = redis.Url;
        env["REDIS_PASSWORD"] = redis.Password;
        return Task.FromResult(env);
    }
}

public sealed class InvalidConfigurationTests
{
    [Fact]
    public void MissingConfigurationStopsTheStartAndNamesTheVariables()
    {
        var env = ShopApp.BaseEnv();
        env.Remove("WALLET_ADDRESS");
        using var app = new ShopApp(env);

        var ex = Assert.Throws<SettingsException>(() => app.CreateClient());

        Assert.Contains("WALLET_ADDRESS", ex.Message, StringComparison.Ordinal);
        Assert.Contains("exactly one of DATABASE_URL or REDIS_URL", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(ShopApp.AdminPassword, ex.Message, StringComparison.Ordinal);
    }
}
