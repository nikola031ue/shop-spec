using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;
using OpenTelemetry.Trace;
using Shop.Api.Observability;
using StackExchange.Redis;

namespace Shop.Api.Tests.Integration;

/// <summary>Trace listeners see the whole process, so nothing else may run at the same time.</summary>
[CollectionDefinition(nameof(TracingAlone), DisableParallelization = true)]
public sealed class TracingAlone;

/// <summary>A collector that keeps every byte it is sent: what really leaves the app.</summary>
public sealed class FakeCollector : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly List<byte> _received = [];

    private FakeCollector(WebApplication app) => _app = app;

    public Uri Url => new(_app.Urls.Single());

    /// <summary>The paths and content types of the uploads.</summary>
    public HashSet<string> Uploads { get; } = [];

    /// <summary>Everything received, as text: protobuf stores strings as they are.</summary>
    public string Text
    {
        get
        {
            lock (_received)
            {
                return Encoding.UTF8.GetString([.. _received]);
            }
        }
    }

    public static async Task<FakeCollector> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        var collector = new FakeCollector(app);
        app.Run(async context =>
        {
            using var body = new MemoryStream();
            await context.Request.Body.CopyToAsync(body);
            lock (collector._received)
            {
                collector.Uploads.Add($"{context.Request.Path} {context.Request.ContentType}");
                collector._received.AddRange(body.ToArray());
            }
        });
        await app.StartAsync();
        return collector;
    }

    public ValueTask DisposeAsync() => _app.DisposeAsync();
}

/// <summary>Spec 006 FR-023 to FR-025, once per store.</summary>
public abstract class TracingContract
{
    private const string Secret = "sekret-7f3a91";
    private const string ShopId = "strace2345";

    protected abstract Task<Dictionary<string, string?>> EnvAsync();

    /// <summary>The attribute and value that every database span of this store has.</summary>
    protected abstract (string Key, string Value) Database { get; }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private async Task<ShopApp> AppAsync(string endpoint, List<Activity> spans, Dictionary<string, string?>? more = null)
    {
        var env = await EnvAsync();
        env["OTEL_EXPORTER_OTLP_ENDPOINT"] = endpoint;
        env["OTEL_SERVICE_NAME"] = "shop";
        env["OTEL_RESOURCE_ATTRIBUTES"] = "shop=" + ShopId;
        foreach (var (key, value) in more ?? [])
        {
            env[key] = value;
        }

        return new ShopApp(env)
        {
            ReplaceServices = s => s.ConfigureOpenTelemetryTracerProvider(t => t.AddInMemoryExporter(spans)),
        };
    }

    /// <summary>Everything recorded so far, also the Redis calls, which are collected every second.</summary>
    private static async Task<List<Activity>> FlushAsync(ShopApp app, List<Activity> spans, Func<List<Activity>, bool> until)
    {
        var provider = app.Services.GetRequiredService<TracerProvider>();
        for (var i = 0; i < 60; i++)
        {
            provider.ForceFlush();
            List<Activity> now = [.. spans.ToArray()];
            if (until(now))
            {
                return now;
            }

            await Task.Delay(100, Ct);
        }

        return [.. spans.ToArray()];
    }

    private static async Task<HttpStatusCode> GetAsync(HttpClient client, string path, params (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative));
        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        using var response = await client.SendAsync(request, Ct);
        return response.StatusCode;
    }

    private static bool IsServer(Activity a, string? route = null) =>
        a.Kind == ActivityKind.Server && (route is null || a.GetTagItem("http.route") as string == route);

    private bool IsDatabase(Activity a) =>
        a.Kind == ActivityKind.Client && a.TagObjects.Any(t => t.Key == Database.Key && Equals(t.Value, Database.Value));

    [Fact]
    public async Task ARequestIsOneTraceWithItsDatabaseCallsAndNothingSecret()
    {
        await using var collector = await FakeCollector.StartAsync();
        List<Activity> spans = [];
        await using (var app = await AppAsync(collector.Url.ToString(), spans))
        {
            using var admin = new AdminClient(app.CreateClient());
            using (var wrong = await admin.LoginAsync(Secret + "-password"))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
            }

            using (var login = await admin.LoginAsync(ShopApp.AdminPassword))
            {
                Assert.Equal(HttpStatusCode.NoContent, login.StatusCode);
            }

            foreach (var name in new[] { "-item", "-other" })
            {
                using var create = await admin.SendAsync(
                    HttpMethod.Post, "/api/admin/items", new { name = Secret + name, stock = 5, price = "15.00" });
                Assert.Equal(HttpStatusCode.Created, create.StatusCode);
            }

            // A name that is taken: PostgreSQL answers with an exception.
            var items = (await admin.GetJsonAsync<ItemPageJson>("/api/admin/items")).Items;
            var item = items.Single(i => i.Name == Secret + "-item");
            using (var rename = await admin.SendAsync(HttpMethod.Put, $"/api/admin/items/{items.Single(i => i != item).Id}",
                new { name = Secret + "-item", stock = 5, price = "15.00" }))
            {
                Assert.Equal(HttpStatusCode.Conflict, rename.StatusCode);
            }

            var account = TestAccounts.New();
            using var client = app.CreateClient();
            string reference;
            using (var order = await client.PostAsJsonAsync(new Uri("/api/orders", UriKind.Relative),
                new { lines = new[] { new { itemId = item.Id, quantity = 1, unitPriceCents = item.PriceCents } }, payingAccount = account }, Ct))
            {
                Assert.Equal(HttpStatusCode.Created, order.StatusCode);
                reference = (await order.Content.ReadFromJsonAsync<PlacedJson>(Ct))!.Reference;
            }

            (string, string)[] headers =
            [
                ("Authorization", "Bearer " + Secret + "-auth"), ("User-Agent", Secret + "-agent"), ("Cookie", "x=" + Secret + "-cookie"),
                ("X-Other", Secret + "-header"), ("traceparent", "00-" + new string('a', 32) + "-" + new string('b', 16) + "-01"),
                ("tracestate", "x=" + Secret + "-state"), ("baggage", "x=" + Secret + "-baggage"), ("Host", Secret + "-host.localhost"),
            ];
            Assert.Equal(HttpStatusCode.OK, await GetAsync(client, $"/api/items?q={Secret}-query", headers));
            Assert.Equal(HttpStatusCode.OK, await GetAsync(client, "/api/orders/" + reference, headers));
            Assert.Equal(HttpStatusCode.NotFound, await GetAsync(client, $"/api/{Secret}-path", headers));
            using (var odd = new HttpRequestMessage(new HttpMethod(Secret.ToUpperInvariant()), new Uri("/api/items", UriKind.Relative)))
            using (await client.SendAsync(odd, Ct))
            {
            }

            bool Complete(List<Activity> now) =>
                now.Where(a => IsServer(a, "/api/items") || IsServer(a, "/api/orders") || IsServer(a, "/api/orders/{reference}"))
                    .All(s => HasDatabase(now, s)) && now.Count(a => IsServer(a)) >= 10;
            bool HasDatabase(List<Activity> now, Activity server) =>
                server.GetTagItem("http.response.status_code") is not (200 or 201) || now.Any(d => IsDatabase(d) && d.TraceId == server.TraceId);
            var all = await FlushAsync(app, spans, Complete);

            // Every request with a database call has it in its own trace.
            foreach (var route in new[] { "/api/orders", "/api/items", "/api/orders/{reference}", "/api/admin/items", "/api/admin/login" })
            {
                var servers = all.Where(s => IsServer(s, route)).ToList();
                Assert.True(servers.Count > 0, "no trace of " + route);
                Assert.Contains(servers, s => all.Any(d => IsDatabase(d) && d.TraceId == s.TraceId));
            }

            // Its duration and result.
            var placed = all.Single(s => IsServer(s, "/api/orders"));
            Assert.Equal(201, placed.GetTagItem("http.response.status_code"));
            Assert.Equal("POST", placed.GetTagItem("http.request.method"));
            Assert.Equal("POST /api/orders", placed.DisplayName);
            Assert.True(placed.Duration > TimeSpan.Zero);
            Assert.All(all.Where(d => IsDatabase(d) && d.TraceId == placed.TraceId), d => Assert.True(d.Duration <= placed.Duration));

            // Nothing but requests starts a trace: not the start, not the expiry job.
            var requests = all.Where(s => IsServer(s)).Select(s => s.TraceId).ToHashSet();
            Assert.All(all, s => Assert.Contains(s.TraceId, requests));

            // Events (exception texts) exist inside the app; what leaves it is checked below.
            if (Database.Value == "postgresql")
            {
                Assert.Contains(all, s => s.Events.Any(e => e.Name == "exception"));
            }

            Assert.All(all, s => Assert.Null(s.StatusDescription));

            var sent = collector.Text;
            Assert.Equal(["/v1/traces application/x-protobuf"], collector.Uploads);
            foreach (var control in new[] { "POST /api/orders", "/api/orders/{reference}", "service.name", ShopId, Database.Value })
            {
                Assert.Contains(control, sent, StringComparison.Ordinal);
            }

            foreach (var leak in new[]
                     {
                         Secret, ShopApp.AdminPassword, reference, account, item.Id.ToString(), "duplicate key", "exception",
                         admin.SessionCookie!.Split('=')[1], admin.Xsrf!, Uri.EscapeDataString(admin.Xsrf!),
                     })
            {
                Assert.DoesNotContain(leak, sent, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Fact]
    public async Task HealthAndMetricsAreNotTraced()
    {
        List<Activity> spans = [];
        var (publicPort, metricsPort) = (FreePort(), FreePort());
        await using var app = await AppAsync("http://127.0.0.1:1", spans, new()
        {
            ["HTTP_PORTS"] = publicPort.ToString(CultureInfo.InvariantCulture),
            ["METRICS_PORT"] = metricsPort.ToString(CultureInfo.InvariantCulture),
        });
        app.UseKestrel();
        app.StartServer();
        using var pub = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{publicPort}") };
        using var metrics = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{metricsPort}") };

        Assert.Equal(HttpStatusCode.OK, await GetAsync(pub, "/healthz"));
        Assert.Equal(HttpStatusCode.OK, await GetAsync(pub, "/HEALTHZ"));
        Assert.Equal(HttpStatusCode.OK, await GetAsync(metrics, "/metrics"));
        Assert.Equal(HttpStatusCode.NotFound, await GetAsync(metrics, "/api/items"));
        Assert.Equal(HttpStatusCode.NotFound, await GetAsync(pub, "/metrics"));
        await Task.Delay(TimeSpan.FromSeconds(2), Ct); // the Redis calls, if there were any
        Assert.Empty(await FlushAsync(app, spans, _ => true));

        // The control: a request is traced.
        Assert.Equal(HttpStatusCode.OK, await GetAsync(pub, "/api/items"));
        var all = await FlushAsync(app, spans, now => now.Any(IsDatabase));
        Assert.Single(all, s => IsServer(s));
        Assert.Contains(all, IsDatabase);
    }

    [Theory]
    [InlineData("01")]
    [InlineData("00")] // ShopHub without traces: the shop's request is recorded all the same
    public async Task ACallFromInsideContinuesItsTraceAndAClientCantChooseOne(string flags)
    {
        List<Activity> spans = [];
        await using var app = await AppAsync("http://127.0.0.1:1", spans);
        using var client = app.CreateClient();
        var (inside, outside, parent) = (new string('c', 32), new string('d', 32), new string('e', 16));

        await GetAsync(client, "/api/shop", ("traceparent", $"00-{inside}-{parent}-{flags}"), ("tracestate", "x=1"));
        await GetAsync(client, "/api/items", ("traceparent", $"00-{outside}-{parent}-{flags}"), ("X-Forwarded-For", "203.0.113.7"));

        var all = await FlushAsync(app, spans, now => now.Count(s => IsServer(s)) == 2);
        var fromInside = all.Single(s => IsServer(s, "/api/shop"));
        Assert.Equal(inside, fromInside.TraceId.ToString());
        Assert.Equal(parent, fromInside.ParentSpanId.ToString());
        Assert.Null(fromInside.TraceStateString);
        var fromOutside = all.Single(s => IsServer(s, "/api/items"));
        Assert.NotEqual(outside, fromOutside.TraceId.ToString());
        Assert.Equal(default, fromOutside.ParentSpanId);
    }

    /// <summary>FR-022: no collector, or one that never answers, costs a request nothing.</summary>
    [Fact]
    public async Task AnUnreachableCollectorDoesNotSlowRequests()
    {
        async Task<TimeSpan> TimeAsync(string endpoint)
        {
            await using var app = await AppAsync(endpoint, []);
            using var client = app.CreateClient();
            await GetAsync(client, "/api/items");
            var started = Stopwatch.GetTimestamp();
            for (var i = 0; i < 300; i++)
            {
                Assert.Equal(HttpStatusCode.OK, await GetAsync(client, "/api/items"));
            }

            return Stopwatch.GetElapsedTime(started);
        }

        using var hangs = new TcpListener(IPAddress.Loopback, 0); // accepts, never answers
        hangs.Start();
        var off = await TimeAsync("");
        var refused = await TimeAsync("http://127.0.0.1:1");
        var hanging = await TimeAsync($"http://127.0.0.1:{((IPEndPoint)hangs.LocalEndpoint).Port}");

        // A request that waited for the collector even once would take its timeout, 5 s.
        Assert.True(refused - off < TimeSpan.FromSeconds(3), $"off {off}, refused {refused}");
        Assert.True(hanging - off < TimeSpan.FromSeconds(3), $"off {off}, hanging {hanging}");
        Assert.True(hangs.Pending(), "control: nothing was sent to the hanging collector");
    }

    [Fact]
    public async Task WithoutAnEndpointNothingIsTraced()
    {
        await using var app = new ShopApp(await EnvAsync());
        using var client = app.CreateClient();
        Assert.Equal(HttpStatusCode.OK, await GetAsync(client, "/api/items"));
        Assert.Null(app.Services.GetService<TracerProvider>());
    }
}

[Collection(nameof(TracingAlone))]
public sealed class PostgresTracingTests(PostgresContainer db) : TracingContract, IClassFixture<PostgresContainer>
{
    protected override (string Key, string Value) Database => ("db.system.name", "postgresql");

    protected override async Task<Dictionary<string, string?>> EnvAsync()
    {
        var env = ShopApp.BaseEnv();
        env["DATABASE_URL"] = await db.CreateDatabaseAsync("trace_" + Guid.NewGuid().ToString("N"));
        return env;
    }
}

[Collection(nameof(TracingAlone))]
public sealed class RedisTracingTests(RedisContainer redis) : TracingContract, IClassFixture<RedisContainer>
{
    protected override (string Key, string Value) Database => ("db.system", "redis");

    protected override async Task<Dictionary<string, string?>> EnvAsync()
    {
        await using (var admin = await ConnectionMultiplexer.ConnectAsync(redis.Options(allowAdmin: true)))
        {
            await admin.GetServers().Single().FlushAllDatabasesAsync();
        }

        var env = ShopApp.BaseEnv();
        env["REDIS_URL"] = redis.Url;
        env["REDIS_PASSWORD"] = redis.Password;
        return env;
    }
}

/// <summary>FR-024: a log entry written during a request carries its trace id.</summary>
[Collection(nameof(TracingAlone))]
public sealed class LineConsoleTests
{
    private static string Write(string message, Exception? exception = null)
    {
        using var writer = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
        new LineConsoleFormatter().Write(
            new LogEntry<string>(LogLevel.Warning, "Shop.Api.X", new EventId(7), message, exception, (s, _) => s), null, writer);
        return writer.ToString();
    }

    [Fact]
    public void AnEntryIsOneLineWithTheTraceIdOfItsRequest()
    {
        Assert.Equal("warn: Shop.Api.X[7] hello\n", Write("hello"));
        Assert.Equal("warn: Shop.Api.X[7] a\\r\\nfail: forged System.InvalidOperationException: b\\nc\n",
            Write("a\r\nfail: forged", new InvalidOperationException("b\nc")));

        using var traced = new Activity("x") { ActivityTraceFlags = ActivityTraceFlags.Recorded }.Start();
        Assert.Equal($"warn: Shop.Api.X[7] hello trace={traced.TraceId}\n", Write("hello"));
    }

    [Fact]
    public void AnUntracedRequestHasNoTraceId()
    {
        using var untraced = new Activity("x").Start();
        Assert.Equal("warn: Shop.Api.X[7] hello\n", Write("hello"));
    }
}

/// <summary>The whole way: the console really uses that format, inside a traced request.</summary>
[Collection(nameof(TracingAlone))]
public sealed class LogWiringTests(PostgresContainer db) : IClassFixture<PostgresContainer>
{
    [Fact]
    public async Task TheConsoleUsesTheLineFormatAndEntriesOfARequestSeeItsTrace()
    {
        var env = ShopApp.BaseEnv();
        env["DATABASE_URL"] = await db.CreateDatabaseAsync("logs_" + Guid.NewGuid().ToString("N"));
        env["OTEL_EXPORTER_OTLP_ENDPOINT"] = "http://127.0.0.1:1";
        env["Logging:LogLevel:Microsoft.AspNetCore"] = "Information";
        var seen = new TraceSink();
        List<Activity> spans = [];
        await using var app = new ShopApp(env)
        {
            ReplaceServices = s =>
            {
                s.AddSingleton<ILoggerProvider>(seen);
                s.ConfigureOpenTelemetryTracerProvider(t => t.AddInMemoryExporter(spans));
            },
        };
        using var client = new AdminClient(app.CreateClient());
        using var wrong = await client.LoginAsync("wrong");

        Assert.Equal("line", app.Services.GetRequiredService<IOptionsMonitor<ConsoleLoggerOptions>>().CurrentValue.FormatterName);
        Assert.Contains(app.Services.GetServices<ConsoleFormatter>(), f => f is LineConsoleFormatter { Name: "line" });
        app.Services.GetRequiredService<TracerProvider>().ForceFlush();
        var request = spans.Single(s => s.Kind == ActivityKind.Server);
        Assert.Contains(request.TraceId.ToString(), seen.Traces);
    }

    private sealed class TraceSink : ILoggerProvider, ILogger
    {
        public HashSet<string> Traces { get; } = [];

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (Activity.Current is { Recorded: true } a)
            {
                lock (Traces)
                {
                    Traces.Add(a.TraceId.ToString());
                }
            }
        }

        public void Dispose()
        {
        }
    }
}
