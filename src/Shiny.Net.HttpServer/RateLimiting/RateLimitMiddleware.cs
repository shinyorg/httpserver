using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shiny.Net.HttpServer.Internal;
using Shiny.Net.HttpServer.Routing;

namespace Shiny.Net.HttpServer.RateLimiting;

/// <summary>
/// Turns away requests that are arriving too fast, before they cost anything.
/// <para>
/// Ahead of routing, deliberately: a limiter that only covered mapped routes would leave a flood of
/// 404s costing full price, and 404s are exactly what a scanner produces. Endpoint-specific policies
/// still work — the middleware asks the router which endpoint the request would have reached.
/// </para>
/// <para>
/// The lease is held for the whole request and released when it completes, which is what makes
/// <see cref="ConcurrencyRateLimitPolicy"/> mean anything. The window and bucket limiters do not
/// care when the lease goes away.
/// </para>
/// </summary>
public sealed class RateLimitMiddleware : IHttpMiddleware
{
    readonly Router router;
    readonly RateLimitOptions options;
    readonly RateLimitPolicy? globalPolicy;
    readonly ILogger logger;

    public RateLimitMiddleware(
        Router router,
        RateLimitOptions options,
        RateLimitPolicy? globalPolicy = null,
        ILogger<RateLimitMiddleware>? logger = null
    )
    {
        this.router = router;
        this.options = options;
        this.globalPolicy = globalPolicy;
        this.logger = logger ?? NullLogger<RateLimitMiddleware>.Instance;

        RateLimitMetrics.Track(this);
    }

    /// <summary>Every policy this middleware can apply, by the name its metrics carry.</summary>
    internal IEnumerable<(string Name, RateLimitPolicy Policy)> NamedPolicies
    {
        get
        {
            if ((this.globalPolicy ?? this.options.GlobalPolicy) is { } global)
                yield return (RateLimitMetrics.GlobalPolicyName, global);

            foreach (var (name, policy) in this.options.Policies)
                yield return (name, policy);
        }
    }

    public async ValueTask InvokeAsync(HttpContext context, RequestDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);

        var (policy, policyName, endpoint) = this.PolicyFor(context);
        if (policy is null)
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        // Handed to the partitioner, which runs before routing has set ctx.Endpoint: keying on the
        // route rather than the raw path is what stops a respelt path getting its own allowance.
        if (endpoint is not null)
            context.Items[RateLimitPartitioners.ResolvedEndpointKey] = endpoint;

        // A null partition key is the partitioner saying this request is none of its business.
        var partitionKey = policy.Partitioner(context);
        if (partitionKey is null)
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        using var lease = policy.Acquire(partitionKey);

        if (!lease.IsAcquired)
        {
            RateLimitMetrics.Rejected(policyName);
            // Onto the request's span, when the server's telemetry started one, so a 429 in a trace says which
            // policy sent it.
            if (System.Diagnostics.Activity.Current is { Source.Name: Telemetry.HttpServerTelemetry.ActivitySourceName } span)
            {
                span.SetTag("shiny.rate_limiting.policy", policyName);
                span.SetTag("shiny.rate_limiting.result", "rejected");
            }

            await this.RejectAsync(context, lease, partitionKey).ConfigureAwait(false);
            return;
        }

        if (this.options.IncludeRateLimitHeaders)
            AddLimitHeaders(context.Response, lease);

        var acquiredAt = RateLimitMetrics.LeaseAcquired(policyName);
        try
        {
            await next(context).ConfigureAwait(false);
        }
        finally
        {
            RateLimitMetrics.LeaseReleased(policyName, acquiredAt);
        }
    }

    async ValueTask RejectAsync(HttpContext context, RateLimitLease lease, string partitionKey)
    {
        this.logger.LogInformation(
            "Rate limited {Method} {Path} for partition {Partition}",
            context.Request.Method,
            context.Request.Path,
            partitionKey
        );

        if (this.options.OnRejected is { } onRejected)
        {
            await onRejected(context, lease).ConfigureAwait(false);
            return;
        }

        var response = context.Response;
        response.StatusCode = this.options.RejectionStatusCode;

        if (this.options.IncludeRateLimitHeaders)
            AddLimitHeaders(response, lease);

        if (this.options.IncludeRetryAfterHeader && lease.RetryAfter is { } retryAfter)
        {
            // Seconds, rounded up: rounding down tells a client to come back while it would still
            // be refused, which produces exactly the retry storm the header exists to prevent.
            var seconds = Math.Max(1, (long)Math.Ceiling(retryAfter.TotalSeconds));
            response.Headers.Set(HeaderNames.RetryAfter, seconds.ToString(CultureInfo.InvariantCulture));
        }

        response.ContentLength = 0;
        await response.StartAsync(context.RequestAborted).ConfigureAwait(false);
    }

    static void AddLimitHeaders(HttpResponse response, RateLimitLease lease)
    {
        if (lease.Limit is { } limit)
            response.Headers.Set("X-RateLimit-Limit", limit.ToString(CultureInfo.InvariantCulture));

        if (lease.Remaining is { } remaining)
            response.Headers.Set("X-RateLimit-Remaining", remaining.ToString(CultureInfo.InvariantCulture));
    }

    (RateLimitPolicy? Policy, string Name, Endpoint? Endpoint) PolicyFor(HttpContext context)
    {
        var endpoint = EndpointResolver.Resolve(this.router, context);
        var metadata = endpoint?.GetMetadata<RateLimitMetadata>();

        if (metadata is { Disabled: true })
            return (null, RateLimitMetrics.GlobalPolicyName, endpoint);

        if (metadata?.PolicyName is { } name)
            return (this.options.GetPolicy(name), name, endpoint);

        return (this.globalPolicy ?? this.options.GlobalPolicy, RateLimitMetrics.GlobalPolicyName, endpoint);
    }
}
