using System.Diagnostics;
using Npgsql;
using OpenTelemetry;
using OpenTelemetry.Context.Propagation;
using OpenTelemetry.Exporter;
using OpenTelemetry.Instrumentation.StackExchangeRedis;
using OpenTelemetry.Trace;
using StackExchange.Redis;

namespace Shop.Api.Observability;

/// <summary>
/// Traces (spec 006 FR-023 to FR-025, research R10): one per answered request, with its database calls,
/// sent to <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> (unset: no traces). Service name and shop come from
/// <c>OTEL_SERVICE_NAME</c> and <c>OTEL_RESOURCE_ATTRIBUTES</c>, which the operator sets.
/// </summary>
public static class Tracing
{
    public static IServiceCollection AddTracing(this IServiceCollection services, ConfigurationManager configuration)
    {
        if (!Settings.TryTraceEndpoint(key => configuration[key], out var endpoint) || endpoint is null)
        {
            return services; // a wrong value stops the start in Settings.Load
        }

        // Events hold exception texts, which can quote values. The exporter leaves all events out.
        configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["OTEL_SPAN_EVENT_COUNT_LIMIT"] = "0" });

        // No baggage, and no trace chosen by a client (EntryPointPropagator).
        Sdk.SetDefaultTextMapPropagator(new TraceContextPropagator());
        services.AddSingleton<DistributedContextPropagator>(new EntryPointPropagator());

        services.AddOpenTelemetry().WithTracing(traces => traces
            .SetSampler(new ParentBasedSampler(
                new RequestsOnlySampler(), new AlwaysOnSampler(), remoteParentNotSampled: new AlwaysOnSampler()))
            .AddAspNetCoreInstrumentation(o => o.Filter = IsTraced)
            .AddNpgsql()
            .AddRedisInstrumentation(o => o.FlushInterval = TimeSpan.FromSeconds(1))
            .AddProcessor(new AllowedOnly())
            .AddOtlpExporter(o =>
            {
                o.Protocol = OtlpExportProtocol.HttpProtobuf;
                o.Endpoint = endpoint;
                o.TimeoutMilliseconds = 5000;
            }));
        return services;
    }

    /// <summary>Redis calls are traced per connection; without tracing nothing happens.</summary>
    public static void TraceRedis(this IServiceProvider services, IConnectionMultiplexer connection) =>
        services.GetService<StackExchangeRedisInstrumentation>()?.AddConnection(connection);

    /// <summary>Health checks and scrapes would be most of the traces.</summary>
    private static bool IsTraced(HttpContext context) =>
        context.Request.Path != "/healthz" && context.Request.Path != "/metrics" && !MetricsListener.IsMetricsConnection(context);
}

/// <summary>A trace starts with a request: periodic work and the start itself make no traces of their own.</summary>
public sealed class RequestsOnlySampler : Sampler
{
    public override SamplingResult ShouldSample(in SamplingParameters samplingParameters) =>
        new(samplingParameters.Kind == ActivityKind.Server ? SamplingDecision.RecordAndSample : SamplingDecision.Drop);
}

/// <summary>
/// Continues the trace of a caller inside the cluster (ShopHub). Requests through the entry point carry
/// <c>X-Forwarded-For</c>, which a client can't prevent: there a client would choose the trace, so it is
/// ignored.
/// </summary>
public sealed class EntryPointPropagator : DistributedContextPropagator
{
    private readonly DistributedContextPropagator _inner = CreateW3CPropagator();

    public override IReadOnlyCollection<string> Fields => _inner.Fields;

    public override void Inject(Activity? activity, object? carrier, PropagatorSetterCallback? setter) =>
        _inner.Inject(activity, carrier, setter);

    public override void ExtractTraceIdAndState(
        object? carrier, PropagatorGetterCallback? getter, out string? traceId, out string? traceState)
    {
        (traceId, traceState) = (null, null);
        if (getter is null)
        {
            return;
        }

        getter(carrier, "X-Forwarded-For", out var forwarded, out var many);
        if (forwarded is null && many is null)
        {
            _inner.ExtractTraceIdAndState(carrier, getter, out traceId, out _);
        }
    }

    public override IEnumerable<KeyValuePair<string, string?>>? ExtractBaggage(object? carrier, PropagatorGetterCallback? getter) => null;
}

/// <summary>
/// Only these attributes leave the app (FR-025): no path (it can hold anything a client types), query,
/// header, body, address or database value. A new library version can't add one unnoticed.
/// </summary>
public sealed class AllowedOnly : BaseProcessor<Activity>
{
    private static readonly HashSet<string> Allowed =
    [
        "http.request.method", "http.response.status_code", "http.route", "error.type",
        "db.system.name", "db.system", "db.namespace", "db.name", "db.operation.name", "db.query.text", "db.statement",
        "db.response.status_code",
    ];

    public override void OnEnd(Activity data)
    {
        foreach (var (key, _) in data.TagObjects.ToArray())
        {
            if (!Allowed.Contains(key))
            {
                data.SetTag(key, null);
            }
        }

        data.TraceStateString = null;
        if (data.Status == ActivityStatusCode.Error)
        {
            data.SetStatus(ActivityStatusCode.Error, null); // the description can be an exception's text
        }
    }
}
