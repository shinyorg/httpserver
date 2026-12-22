using System.Diagnostics;
using System.Diagnostics.Metrics;
using Shiny.Net.HttpServer.Telemetry;

namespace Shiny.Net.HttpServer.RateLimiting;

/// <summary>
/// Rate limiting's instruments, on the server's own meter (<see cref="HttpServerTelemetry.MeterName"/>), shaped like
/// ASP.NET Core's <c>aspnetcore.rate_limiting.*</c> so the same dashboard reads both. Every one is tagged
/// <c>shiny.rate_limiting.policy</c>: the policy's name, or <c>global</c> for the global policy.
/// <list type="bullet">
/// <item><c>shiny.rate_limiting.requests</c>: counter of requests a policy decided, tagged
/// <c>shiny.rate_limiting.result</c> (<c>acquired</c> or <c>rejected</c>). Requests the partitioner exempted are
/// not counted.</item>
/// <item><c>shiny.rate_limiting.active_request_leases</c>: up-down counter of requests holding a permit.</item>
/// <item><c>shiny.rate_limiting.request_lease.duration</c>: histogram, seconds a request held its permit.</item>
/// <item><c>shiny.rate_limiting.partitions</c>: observable up-down counter of a policy's live partitions, the
/// number that grows with every caller and should come back down.</item>
/// </list>
/// </summary>
static class RateLimitMetrics
{
    public const string GlobalPolicyName = "global";

    const string PolicyTag = "shiny.rate_limiting.policy";

    static readonly Counter<long> Requests = HttpServerTelemetry.Meter.CreateCounter<long>(
        "shiny.rate_limiting.requests",
        unit: "{request}",
        description: "Requests a rate limit policy decided, by result."
    );

    static readonly UpDownCounter<long> ActiveLeases = HttpServerTelemetry.Meter.CreateUpDownCounter<long>(
        "shiny.rate_limiting.active_request_leases",
        unit: "{request}",
        description: "Requests holding a rate limit permit."
    );

    static readonly Histogram<double> LeaseDuration = HttpServerTelemetry.Meter.CreateHistogram(
        "shiny.rate_limiting.request_lease.duration",
        unit: "s",
        description: "How long a request held its rate limit permit.",
        advice: new InstrumentAdvice<double>
        {
            HistogramBucketBoundaries = [0.005, 0.01, 0.025, 0.05, 0.075, 0.1, 0.25, 0.5, 0.75, 1, 2.5, 5, 7.5, 10]
        }
    );

    static readonly List<WeakReference<RateLimitMiddleware>> Middlewares = [];

    static RateLimitMetrics()
        => HttpServerTelemetry.Meter.CreateObservableUpDownCounter(
            "shiny.rate_limiting.partitions",
            ObservePartitions,
            unit: "{partition}",
            description: "Live partitions held by a rate limit policy."
        );

    /// <summary>Includes a middleware's policies in <c>shiny.rate_limiting.partitions</c>. Held weakly.</summary>
    public static void Track(RateLimitMiddleware middleware)
    {
        lock (Middlewares)
            Middlewares.Add(new WeakReference<RateLimitMiddleware>(middleware));
    }

    public static void Rejected(string policy)
        => Requests.Add(
            1,
            new KeyValuePair<string, object?>(PolicyTag, policy),
            new KeyValuePair<string, object?>("shiny.rate_limiting.result", "rejected")
        );

    /// <summary>Reports a permit taken. Returns the timestamp to hand back to <see cref="LeaseReleased"/>.</summary>
    public static long LeaseAcquired(string policy)
    {
        var tag = new KeyValuePair<string, object?>(PolicyTag, policy);
        Requests.Add(1, tag, new KeyValuePair<string, object?>("shiny.rate_limiting.result", "acquired"));
        ActiveLeases.Add(1, tag);

        return Stopwatch.GetTimestamp();
    }

    public static void LeaseReleased(string policy, long acquiredAt)
    {
        var tag = new KeyValuePair<string, object?>(PolicyTag, policy);
        ActiveLeases.Add(-1, tag);

        if (LeaseDuration.Enabled)
            LeaseDuration.Record(Stopwatch.GetElapsedTime(acquiredAt).TotalSeconds, tag);
    }

    static IEnumerable<Measurement<long>> ObservePartitions()
    {
        var live = new List<RateLimitMiddleware>();

        lock (Middlewares)
        {
            Middlewares.RemoveAll(entry => !entry.TryGetTarget(out _));

            foreach (var entry in Middlewares)
            {
                if (entry.TryGetTarget(out var middleware))
                    live.Add(middleware);
            }
        }

        // One measurement per policy, however many middlewares share it: a policy registered once and used by two
        // servers is one set of partitions.
        var seen = new HashSet<RateLimitPolicy>(ReferenceEqualityComparer.Instance);
        var measurements = new List<Measurement<long>>();

        foreach (var (name, policy) in live.SelectMany(middleware => middleware.NamedPolicies).Where(entry => seen.Add(entry.Policy)))
            measurements.Add(new Measurement<long>(policy.PartitionCount, new KeyValuePair<string, object?>(PolicyTag, name)));

        return measurements;
    }
}
