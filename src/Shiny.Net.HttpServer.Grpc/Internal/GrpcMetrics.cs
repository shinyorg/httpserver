using System.Diagnostics;
using System.Diagnostics.Metrics;
using Shiny.Net.HttpServer.Telemetry;

namespace Shiny.Net.HttpServer.Grpc.Internal;

/// <summary>
/// gRPC's instruments, on the server's own meter and source (<see cref="HttpServerTelemetry.MeterName"/>), named by
/// the OpenTelemetry RPC semantic conventions so a dashboard built for gRPC reads these without being told about them.
/// <list type="bullet">
/// <item><c>rpc.server.call.duration</c>: histogram, seconds from the call starting to its status being written,
/// tagged <c>rpc.system</c> (<c>grpc</c>), <c>rpc.service</c>, <c>rpc.method</c> and <c>rpc.grpc.status_code</c>.</item>
/// <item><c>shiny.grpc.server.active_calls</c>: up-down counter of calls running, tagged <c>rpc.service</c> and
/// <c>rpc.method</c>.</item>
/// </list>
/// Each call also gets a span named <c>{service}/{method}</c> carrying the same tags. Under the server's telemetry
/// middleware it is a child of the request's span; without it, a root.
/// </summary>
static class GrpcMetrics
{
    static readonly Histogram<double> Duration = HttpServerTelemetry.Meter.CreateHistogram(
        "rpc.server.call.duration",
        unit: "s",
        description: "Duration of gRPC calls.",
        advice: new InstrumentAdvice<double>
        {
            HistogramBucketBoundaries = [0.005, 0.01, 0.025, 0.05, 0.075, 0.1, 0.25, 0.5, 0.75, 1, 2.5, 5, 7.5, 10]
        }
    );

    static readonly UpDownCounter<long> Active = HttpServerTelemetry.Meter.CreateUpDownCounter<long>(
        "shiny.grpc.server.active_calls",
        unit: "{call}",
        description: "gRPC calls running."
    );

    public static Activity? CallStarted(string service, string method)
    {
        Active.Add(1, new("rpc.service", service), new("rpc.method", method));

        var activity = HttpServerTelemetry.ActivitySource.StartActivity($"{service}/{method}");
        activity?.SetTag("rpc.system", "grpc");
        activity?.SetTag("rpc.service", service);
        activity?.SetTag("rpc.method", method);

        return activity;
    }

    public static void CallStopped(Activity? activity, string service, string method, GrpcStatusCode status, double seconds)
    {
        Active.Add(-1, new("rpc.service", service), new("rpc.method", method));

        if (Duration.Enabled)
        {
            Duration.Record(
                seconds,
                new("rpc.system", "grpc"),
                new("rpc.service", service),
                new("rpc.method", method),
                new("rpc.grpc.status_code", (int)status)
            );
        }

        if (activity is null)
            return;

        activity.SetTag("rpc.grpc.status_code", (int)status);

        if (IsServerError(status))
        {
            activity.SetStatus(ActivityStatusCode.Error);
            activity.SetTag("error.type", status.ToString());
        }

        activity.Dispose();
    }

    // The convention's list of codes that are the server's fault. The rest (NotFound, InvalidArgument, a caller's
    // own cancellation) are answers, and a dashboard full of them says nothing about the server's health.
    static bool IsServerError(GrpcStatusCode status) => status
        is GrpcStatusCode.Unknown
        or GrpcStatusCode.DeadlineExceeded
        or GrpcStatusCode.Unimplemented
        or GrpcStatusCode.Internal
        or GrpcStatusCode.Unavailable
        or GrpcStatusCode.DataLoss;
}
