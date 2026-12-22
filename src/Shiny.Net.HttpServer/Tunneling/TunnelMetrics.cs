using System.Diagnostics;
using System.Diagnostics.Metrics;
using Shiny.Net.HttpServer.Telemetry;

namespace Shiny.Net.HttpServer.Tunneling;

/// <summary>
/// Tunnel instruments, on the server's own meter (<see cref="HttpServerTelemetry.MeterName"/>), so an
/// app already exporting the server's metrics gets these without subscribing to anything else.
/// <para>On the app's side of a tunnel, tagged <c>shiny.tunnel.provider</c> (the provider's or agent's <c>Name</c>):</para>
/// <list type="bullet">
/// <item><c>shiny.tunnel.connections.active</c>: up-down counter of connections the tunnel delivered that the
/// server is still serving.</item>
/// <item><c>shiny.tunnel.connections</c>: counter of connections the tunnel delivered.</item>
/// <item><c>shiny.tunnel.connection.duration</c>: histogram, seconds a delivered connection was served.</item>
/// <item><c>shiny.tunnel.link.drops</c>: counter of times the tunnel's own link (to the relay, the SSH
/// server, Azure Relay, or the agent process) was lost while it was meant to be up.</item>
/// <item><c>shiny.tunnel.link.reconnects</c>: counter of attempts to bring a dropped link back, tagged
/// <c>outcome</c> (<c>success</c> or <c>failure</c>).</item>
/// </list>
/// <para>On a <see cref="RelayServer"/>:</para>
/// <list type="bullet">
/// <item><c>shiny.relay.tunnels.active</c>: up-down counter of registered tunnels.</item>
/// <item><c>shiny.relay.tunnels.closed</c>: counter, tagged <c>reason</c> (the <see cref="RelayTunnelCloseReason"/>).</item>
/// <item><c>shiny.relay.registrations.rejected</c>: counter, tagged <c>reason</c>: <c>invalid</c>,
/// <c>unauthorized</c>, <c>capacity</c>, <c>duplicate</c> or <c>stopping</c>.</item>
/// <item><c>shiny.relay.streams.active</c>: up-down counter of public connections being forwarded down a tunnel.</item>
/// <item><c>shiny.relay.streams.rejected</c>: counter, tagged <c>reason</c>: <c>no_tunnel</c> (404),
/// <c>stream_limit</c> (503) or <c>misdirected</c> (421).</item>
/// </list>
/// </summary>
public static class TunnelMetrics
{
    const string ProviderTag = "shiny.tunnel.provider";

    static readonly InstrumentAdvice<double> DurationAdvice = new()
    {
        HistogramBucketBoundaries = [0.01, 0.05, 0.1, 0.5, 1, 5, 10, 30, 60, 300, 900, 3600]
    };

    static readonly UpDownCounter<long> ActiveConnections = HttpServerTelemetry.Meter.CreateUpDownCounter<long>(
        "shiny.tunnel.connections.active",
        unit: "{connection}",
        description: "Connections a tunnel delivered that are still being served."
    );

    static readonly Counter<long> Connections = HttpServerTelemetry.Meter.CreateCounter<long>(
        "shiny.tunnel.connections",
        unit: "{connection}",
        description: "Connections a tunnel delivered."
    );

    static readonly Histogram<double> ConnectionDuration = HttpServerTelemetry.Meter.CreateHistogram(
        "shiny.tunnel.connection.duration",
        unit: "s",
        description: "How long a connection a tunnel delivered was served.",
        advice: DurationAdvice
    );

    static readonly Counter<long> LinkDrops = HttpServerTelemetry.Meter.CreateCounter<long>(
        "shiny.tunnel.link.drops",
        unit: "{drop}",
        description: "Times a tunnel's link was lost while it was meant to be up."
    );

    static readonly Counter<long> LinkReconnects = HttpServerTelemetry.Meter.CreateCounter<long>(
        "shiny.tunnel.link.reconnects",
        unit: "{attempt}",
        description: "Attempts to bring a dropped tunnel link back, by outcome."
    );

    static readonly UpDownCounter<long> RelayTunnels = HttpServerTelemetry.Meter.CreateUpDownCounter<long>(
        "shiny.relay.tunnels.active",
        unit: "{tunnel}",
        description: "Tunnels registered with the relay."
    );

    static readonly Counter<long> RelayTunnelsClosed = HttpServerTelemetry.Meter.CreateCounter<long>(
        "shiny.relay.tunnels.closed",
        unit: "{tunnel}",
        description: "Tunnels that stopped being registered, by reason."
    );

    static readonly Counter<long> RelayRejections = HttpServerTelemetry.Meter.CreateCounter<long>(
        "shiny.relay.registrations.rejected",
        unit: "{registration}",
        description: "Tunnel registrations the relay refused, by reason."
    );

    static readonly UpDownCounter<long> RelayStreams = HttpServerTelemetry.Meter.CreateUpDownCounter<long>(
        "shiny.relay.streams.active",
        unit: "{stream}",
        description: "Public connections being forwarded down a tunnel."
    );

    static readonly Counter<long> RelayStreamRejections = HttpServerTelemetry.Meter.CreateCounter<long>(
        "shiny.relay.streams.rejected",
        unit: "{connection}",
        description: "Public connections the relay could not forward, by reason."
    );

    /// <summary>
    /// Records that a tunnel's link was lost while it was meant to be up. For an <see cref="ITunnelProvider"/>
    /// or tunnel agent outside this package; the built-in ones report their own.
    /// </summary>
    public static void LinkDropped(string provider)
        => LinkDrops.Add(1, new KeyValuePair<string, object?>(ProviderTag, provider));

    /// <summary>Records an attempt to bring a dropped link back.</summary>
    public static void LinkReconnected(string provider, bool succeeded)
        => LinkReconnects.Add(
            1,
            new KeyValuePair<string, object?>(ProviderTag, provider),
            new KeyValuePair<string, object?>("outcome", succeeded ? "success" : "failure")
        );

    internal static long ConnectionOpened(string provider)
    {
        var tag = new KeyValuePair<string, object?>(ProviderTag, provider);
        Connections.Add(1, tag);
        ActiveConnections.Add(1, tag);

        return Stopwatch.GetTimestamp();
    }

    internal static void ConnectionClosed(string provider, long openedAt)
    {
        var tag = new KeyValuePair<string, object?>(ProviderTag, provider);
        ActiveConnections.Add(-1, tag);

        if (ConnectionDuration.Enabled)
            ConnectionDuration.Record(Stopwatch.GetElapsedTime(openedAt).TotalSeconds, tag);
    }

    internal static void RelayTunnelOpened() => RelayTunnels.Add(1);

    internal static void RelayTunnelClosed(RelayTunnelCloseReason reason)
    {
        RelayTunnels.Add(-1);
        RelayTunnelsClosed.Add(1, new KeyValuePair<string, object?>("reason", reason switch
        {
            RelayTunnelCloseReason.ConnectionClosed => "connection_closed",
            RelayTunnelCloseReason.Disconnected => "disconnected",
            RelayTunnelCloseReason.RelayStopped => "relay_stopped",
            _ => "other"
        }));
    }

    internal static void RelayRegistrationRejected(string reason)
        => RelayRejections.Add(1, new KeyValuePair<string, object?>("reason", reason));

    internal static void RelayStreamOpened() => RelayStreams.Add(1);

    internal static void RelayStreamClosed() => RelayStreams.Add(-1);

    internal static void RelayStreamRejected(string reason)
        => RelayStreamRejections.Add(1, new KeyValuePair<string, object?>("reason", reason));
}
