using System.Diagnostics.Metrics;
using Shiny.Net.HttpServer.Telemetry;

namespace Shiny.Net.HttpServer.Mcp;

/// <summary>
/// The MCP transport's instruments, on the server's own meter (<see cref="HttpServerTelemetry.MeterName"/>).
/// <para>
/// These cover the HTTP transport only: sessions and the requests refused before they reach one. What happens inside a
/// session (each tool call, its duration, its span) the MCP SDK reports itself, on the source and meter named
/// <c>Experimental.ModelContextProtocol</c> (<c>mcp.server.operation.duration</c>, <c>mcp.server.session.duration</c>);
/// subscribe to that name as well to see them.
/// </para>
/// <list type="bullet">
/// <item><c>shiny.mcp.sessions.active</c>: up-down counter of open sessions. Stateless and one-off sessions are not
/// counted.</item>
/// <item><c>shiny.mcp.sessions.opened</c>: counter of sessions created by an initialize.</item>
/// <item><c>shiny.mcp.sessions.closed</c>: counter, tagged <c>reason</c>: <c>deleted</c> (the client sent DELETE),
/// <c>idle</c> (reclaimed after <see cref="McpHttpOptions.IdleSessionTimeout"/>) or <c>shutdown</c>.</item>
/// <item><c>shiny.mcp.requests.rejected</c>: counter of requests refused before reaching a session, tagged
/// <c>reason</c>: <c>origin</c>, <c>not_acceptable</c>, <c>parse_error</c>, <c>unknown_session</c> or
/// <c>session_limit</c>.</item>
/// </list>
/// </summary>
static class McpMetrics
{
    static readonly UpDownCounter<long> Active = HttpServerTelemetry.Meter.CreateUpDownCounter<long>(
        "shiny.mcp.sessions.active",
        unit: "{session}",
        description: "Open MCP sessions."
    );

    static readonly Counter<long> Opened = HttpServerTelemetry.Meter.CreateCounter<long>(
        "shiny.mcp.sessions.opened",
        unit: "{session}",
        description: "MCP sessions opened."
    );

    static readonly Counter<long> Closed = HttpServerTelemetry.Meter.CreateCounter<long>(
        "shiny.mcp.sessions.closed",
        unit: "{session}",
        description: "MCP sessions closed, by reason."
    );

    static readonly Counter<long> Rejected = HttpServerTelemetry.Meter.CreateCounter<long>(
        "shiny.mcp.requests.rejected",
        unit: "{request}",
        description: "MCP requests refused before reaching a session, by reason."
    );

    public static void SessionOpened()
    {
        Opened.Add(1);
        Active.Add(1);
    }

    public static void SessionClosed(string reason)
    {
        Active.Add(-1);
        Closed.Add(1, new KeyValuePair<string, object?>("reason", reason));
    }

    public static void RequestRejected(string reason)
        => Rejected.Add(1, new KeyValuePair<string, object?>("reason", reason));
}
