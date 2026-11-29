using System.Reflection;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shop.Api.Observability;
using Shop.Api.Storage;

namespace Shop.Api.Tests.Unit;

/// <summary>Spec 006 FR-003: exact numbers, or none; never a 0 or an old number for "unknown".</summary>
public class ShopMetricsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A store with only <see cref="IShopStore.GetStatisticsAsync"/>.</summary>
    public class StatisticsOnly : DispatchProxy
    {
        public Func<Task<ShopStatistics>> Answer { get; set; } = null!;

        public int Calls { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name != nameof(IShopStore.GetStatisticsAsync))
            {
                throw new NotSupportedException(targetMethod.Name);
            }

            Calls++;
            return Answer();
        }
    }

    private static (ShopMetrics Metrics, StatisticsOnly Store, FakeTimeProvider Clock) Create(Func<Task<ShopStatistics>> answer)
    {
        var store = DispatchProxy.Create<IShopStore, StatisticsOnly>();
        var proxy = (StatisticsOnly)(object)store;
        proxy.Answer = answer;
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        return (new ShopMetrics(store, clock, NullLogger<ShopMetrics>.Instance), proxy, clock);
    }

    private static async Task<string> TextAsync(ShopMetrics metrics)
    {
        using var stream = new MemoryStream();
        await metrics.WriteAsync(stream, Ct);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static bool HasNumbers(string text) =>
        text.Contains("shop_orders{", StringComparison.Ordinal) || text.Contains("\nshop_database_bytes ", StringComparison.Ordinal);

    [Fact]
    public async Task TheNumbersAreReadOnceInTenSeconds()
    {
        var (metrics, store, clock) = Create(() => Task.FromResult(new ShopStatistics(2, 3, 1, 4096)));
        using var disposing = metrics;

        var text = await TextAsync(metrics);
        await TextAsync(metrics);

        Assert.Contains("shop_orders{state=\"waiting\"} 2\n", text, StringComparison.Ordinal);
        Assert.Contains("shop_orders{state=\"paid\"} 3\n", text, StringComparison.Ordinal);
        Assert.Contains("shop_orders{state=\"expired\"} 1\n", text, StringComparison.Ordinal);
        Assert.Contains("\nshop_database_bytes 4096\n", text, StringComparison.Ordinal);
        Assert.Equal(1, store.Calls);

        clock.Advance(ShopMetrics.CacheFor);
        store.Answer = () => Task.FromResult(new ShopStatistics(0, 5, 1, 4096));
        text = await TextAsync(metrics);
        Assert.Contains("shop_orders{state=\"waiting\"} 0\n", text, StringComparison.Ordinal);
        Assert.Contains("shop_orders{state=\"paid\"} 5\n", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFailingDatabaseGivesNoNumbersAndRecoversAtOnce()
    {
        var (metrics, store, clock) = Create(() => Task.FromResult(new ShopStatistics(2, 3, 1, 4096)));
        using var disposing = metrics;
        Assert.True(HasNumbers(await TextAsync(metrics)));

        clock.Advance(ShopMetrics.CacheFor);
        store.Answer = () => throw new InvalidOperationException("down");
        Assert.False(HasNumbers(await TextAsync(metrics)));

        store.Answer = () => Task.FromResult(new ShopStatistics(2, 3, 1, 4096));
        Assert.True(HasNumbers(await TextAsync(metrics)));
    }

    [Fact]
    public async Task AHangingDatabaseDoesNotBlockTheScrape()
    {
        var (metrics, _, _) = Create(() => new TaskCompletionSource<ShopStatistics>().Task);
        using var disposing = metrics;

        var text = await TextAsync(metrics).WaitAsync(ShopMetrics.QueryTimeout + TimeSpan.FromSeconds(4), Ct);

        Assert.False(HasNumbers(text));
    }
}
