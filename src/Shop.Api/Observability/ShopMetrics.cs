using System.Diagnostics;
using System.Globalization;
using Microsoft.AspNetCore.Connections.Features;
using Prometheus;
using Shop.Api.Storage;

namespace Shop.Api.Observability;

/// <summary>
/// The shop's metrics (spec 006 contracts/monitoring.md): orders by state, the database's size and
/// the duration of requests. Orders are read from the database, so every copy reports the same.
/// </summary>
public sealed partial class ShopMetrics : IDisposable
{
    /// <summary>How long the numbers from the database are reused, so scrapes can't load it.</summary>
    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(10);

    /// <summary>Below Prometheus' scrape timeout (10 s): a hanging database must not hide the rest.</summary>
    public static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(4);

    /// <summary>Methods that get their own label value. Anything else is "OTHER": the label must stay
    /// bounded, whatever a client sends.</summary>
    private static readonly HashSet<string> KnownMethods = ["GET", "HEAD", "POST", "PUT", "PATCH", "DELETE", "OPTIONS"];

    private readonly CollectorRegistry _registry = Metrics.NewCustomRegistry();
    private readonly IShopStore _store;
    private readonly TimeProvider _time;
    private readonly ILogger<ShopMetrics> _logger;
    private readonly Gauge _orders;
    private readonly Gauge _databaseBytes;
    private readonly Histogram _requests;
    private readonly SemaphoreSlim _refresh = new(1, 1);
    private DateTimeOffset _readAt = DateTimeOffset.MinValue;

    public ShopMetrics(IShopStore store, TimeProvider time, ILogger<ShopMetrics> logger)
    {
        (_store, _time, _logger) = (store, time, logger);
        var metrics = Metrics.WithCustomRegistry(_registry);
        _orders = metrics.CreateGauge("shop_orders", "Orders of the shop by state, the same on every copy.",
            new GaugeConfiguration { LabelNames = ["state"], SuppressInitialValue = true });
        _databaseBytes = metrics.CreateGauge("shop_database_bytes", "Size of the shop's database.",
            new GaugeConfiguration { SuppressInitialValue = true });
        _requests = metrics.CreateHistogram("http_request_duration_seconds", "Duration of HTTP requests of this copy.",
            new HistogramConfiguration
            {
                LabelNames = ["method", "code", "endpoint"],
                Buckets = [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10],
            });
        _registry.AddBeforeCollectCallback(RefreshAsync);
    }

    /// <summary>The metrics in Prometheus' text format.</summary>
    public Task WriteAsync(Stream to, CancellationToken ct) => _registry.CollectAndExportAsTextAsync(to, ct);

    /// <summary>
    /// Numbers that can't be read are left out, never 0: "no orders" and "unknown" must not look the
    /// same. The metrics that don't need the database are served all the same.
    /// </summary>
    private async Task RefreshAsync(CancellationToken ct)
    {
        await _refresh.WaitAsync(ct);
        try
        {
            if (_time.GetUtcNow() - _readAt < CacheFor)
            {
                return;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(QueryTimeout);
            var s = await _store.GetStatisticsAsync(timeout.Token).WaitAsync(timeout.Token);
            Orders("waiting").Set(s.Waiting);
            Orders("paid").Set(s.Paid);
            Orders("expired").Set(s.Expired);
            _databaseBytes.Set(s.DatabaseBytes);
            _readAt = _time.GetUtcNow();
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            foreach (var state in new[] { "waiting", "paid", "expired" })
            {
                Orders(state).Unpublish();
            }

            _databaseBytes.Unpublish();
            _readAt = DateTimeOffset.MinValue;
            LogFailed(_logger, e.GetType().Name);
        }
        finally
        {
            _refresh.Release();
        }
    }

    public void Dispose() => _refresh.Dispose();

    private Gauge.Child Orders(string state) => _orders.WithLabels(state);

    /// <summary>The route's template is the label, never the path: paths hold order references and are unbounded.</summary>
    internal async Task ObserveAsync(HttpContext context, RequestDelegate next)
    {
        var started = Stopwatch.GetTimestamp();
        var method = KnownMethods.Contains(context.Request.Method) ? context.Request.Method : "OTHER";
        try
        {
            await next(context);
        }
        finally
        {
            var endpoint = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "";
            _requests.WithLabels(method, context.Response.StatusCode.ToString(CultureInfo.InvariantCulture), endpoint)
                .Observe(Stopwatch.GetElapsedTime(started).TotalSeconds);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Reading the order numbers for the metrics failed ({Error})")]
    private static partial void LogFailed(ILogger logger, string error);
}

/// <summary>
/// The metrics' own listener (<c>METRICS_PORT</c>, spec 006 FR-006): it serves <c>GET /metrics</c> and
/// nothing else, and no other listener serves it. The NetworkPolicy admits the port only from Prometheus.
/// </summary>
public static class MetricsListener
{
    /// <summary>Connection item set by the metrics listener; nothing else can set it.</summary>
    public const string ConnectionMark = "shop.metrics";

    public static bool IsMetricsConnection(HttpContext context) =>
        context.Features.Get<IConnectionItemsFeature>()?.Items.ContainsKey(ConnectionMark) == true;

    public static IApplicationBuilder UseShopMetrics(this IApplicationBuilder app)
    {
        var metrics = app.ApplicationServices.GetRequiredService<ShopMetrics>();
        return app.Use(async (context, next) =>
        {
            var isMetricsPath = context.Request.Path.StartsWithSegments("/metrics");
            if (!IsMetricsConnection(context))
            {
                if (isMetricsPath)
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }

                await metrics.ObserveAsync(context, next);
                return;
            }

            if (context.Request.Path != "/metrics" || !HttpMethods.IsGet(context.Request.Method))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            context.Response.ContentType = "text/plain; version=0.0.4; charset=utf-8";
            await metrics.WriteAsync(context.Response.Body, context.RequestAborted);
        });
    }
}
