using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using Shiny.Net.HttpServer.Grpc;
using Shiny.Net.HttpServer.Mcp;
using Shiny.Net.HttpServer.RateLimiting;
using Shiny.Net.HttpServer.Telemetry;
using Shiny.Net.HttpServer.Tunneling;

namespace Shiny.Net.HttpServer.Tests;

/// <summary>
/// The instruments the feature packages put on the server's meter: rate limiting, gRPC, MCP and tunnels.
/// <para>
/// In the non-parallel collection: meter and activity listeners hear the whole process, and these assert exact counts.
/// </para>
/// </summary>
[Collection(nameof(ProcessWideMeasurements))]
public class InstrumentationTests
{
    static CancellationToken Token => TestContext.Current.CancellationToken;

    // ---- Rate limiting ----

    [Fact]
    public async Task Rate_limiting_counts_acquired_and_rejected_requests_by_policy()
    {
        using var metrics = new Instruments(
            "shiny.rate_limiting.requests",
            "shiny.rate_limiting.active_request_leases",
            "shiny.rate_limiting.request_lease.duration",
            "shiny.rate_limiting.partitions"
        );

        await using var test = await TestServer.StartAsync(
            server =>
            {
                server.UseRateLimiter();
                server.MapGet("/limited", ctx => ctx.Response.WriteTextAsync("ok", cancellationToken: ctx.RequestAborted))
                    .RequireRateLimiting("metrics");
            },
            builder => builder.AddRateLimiter(o => o.AddFixedWindow("metrics", 1, TimeSpan.FromMinutes(5)))
        );

        Assert.Equal(HttpStatusCode.OK, (await test.Client.GetAsync("/limited", Token)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await test.Client.GetAsync("/limited", Token)).StatusCode);

        var requests = metrics.WaitFor("shiny.rate_limiting.requests", 2);
        Assert.All(requests, x => Assert.Equal("metrics", x.Tags["shiny.rate_limiting.policy"]));
        Assert.Equal(["acquired", "rejected"], requests.Select(x => x.Tags["shiny.rate_limiting.result"]).Order());

        // Only the acquired request held a lease, and it gave it back.
        Assert.Single(metrics.WaitFor("shiny.rate_limiting.request_lease.duration", 1));
        Assert.Equal(0, metrics.Of("shiny.rate_limiting.active_request_leases").Sum(x => x.Value));

        metrics.RecordObservable();
        var partitions = metrics.Of("shiny.rate_limiting.partitions").Where(x => Equals(x.Tags["shiny.rate_limiting.policy"], "metrics"));
        Assert.Equal(1, Assert.Single(partitions).Value);
    }

    // ---- gRPC ----

    const string GrpcService = "metrics.Echo";

    static readonly Marshaller<string> Utf8 = Marshallers.Create(Encoding.UTF8.GetBytes, bytes => Encoding.UTF8.GetString(bytes));

    [Fact]
    public async Task Grpc_records_each_call_with_its_status()
    {
        using var metrics = new Instruments("rpc.server.call.duration", "shiny.grpc.server.active_calls");
        using var spans = new Spans();

        await using var test = await TestServer.StartAsync(app => app.MapGrpcService(GrpcService, svc =>
        {
            svc.AddMarshaller<string>(Encoding.UTF8.GetBytes, bytes => Encoding.UTF8.GetString(bytes));
            svc.MapUnary<string, string>("Say", (request, _) => new ValueTask<string>($"hello {request}"));
            svc.MapUnary<string, string>("Missing", (_, _) => throw new GrpcStatusException(GrpcStatusCode.NotFound, "no"));
            svc.MapUnary<string, string>("Broken", (_, _) => throw new InvalidOperationException("boom"));
        }));

        using var channel = GrpcChannel.ForAddress(
            $"http://127.0.0.1:{test.Port}",
            new GrpcChannelOptions { HttpHandler = new SocketsHttpHandler() }
        );
        var invoker = channel.CreateCallInvoker();

        Task<string> Call(string method) => invoker
            .AsyncUnaryCall(new Method<string, string>(MethodType.Unary, GrpcService, method, Utf8, Utf8), null, new CallOptions(cancellationToken: Token), "x")
            .ResponseAsync;

        await Call("Say");
        await Assert.ThrowsAsync<RpcException>(() => Call("Missing"));
        await Assert.ThrowsAsync<RpcException>(() => Call("Broken"));

        var calls = metrics.WaitFor("rpc.server.call.duration", 3);
        Assert.All(calls, x =>
        {
            Assert.Equal("grpc", x.Tags["rpc.system"]);
            Assert.Equal(GrpcService, x.Tags["rpc.service"]);
        });

        var statusByMethod = calls.ToDictionary(x => (string)x.Tags["rpc.method"]!, x => x.Tags["rpc.grpc.status_code"]);
        Assert.Equal(0, statusByMethod["Say"]);
        Assert.Equal((int)GrpcStatusCode.NotFound, statusByMethod["Missing"]);
        Assert.Equal((int)GrpcStatusCode.Unknown, statusByMethod["Broken"]);

        Assert.Equal(0, metrics.Of("shiny.grpc.server.active_calls").Sum(x => x.Value));

        // NotFound is an answer; Unknown is the server's fault.
        var said = spans.WaitFor($"{GrpcService}/Say");
        Assert.Equal(ActivityStatusCode.Unset, said.Status);
        Assert.Equal(ActivityStatusCode.Unset, spans.WaitFor($"{GrpcService}/Missing").Status);
        Assert.Equal(ActivityStatusCode.Error, spans.WaitFor($"{GrpcService}/Broken").Status);
    }

    // ---- MCP ----

    [Fact]
    public async Task Mcp_counts_sessions_and_refused_requests()
    {
        using var metrics = new Instruments(
            "shiny.mcp.sessions.active",
            "shiny.mcp.sessions.opened",
            "shiny.mcp.sessions.closed",
            "shiny.mcp.requests.rejected"
        );

        await using var test = await TestServer.StartAsync(
            app => app.MapMcp(),
            builder => builder.Services
                .AddMcpServer(o => o.ServerInfo = new Implementation { Name = "metrics", Version = "1.0.0" })
                .WithHttpTransport()
        );

        // An initialize with no session id is what opens a tracked session.
        using var initialize = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(
                """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"raw","version":"1.0.0"}}}""",
                Encoding.UTF8,
                "application/json"
            )
        };
        initialize.Headers.Accept.ParseAdd("application/json, text/event-stream");

        using var initialized = await test.Client.SendAsync(initialize, Token);
        initialized.EnsureSuccessStatusCode();
        var sessionId = initialized.Headers.GetValues(McpHttpHandler.SessionIdHeader).Single();

        Assert.Single(metrics.WaitFor("shiny.mcp.sessions.opened", 1));
        Assert.Equal(1, metrics.Of("shiny.mcp.sessions.active").Sum(x => x.Value));

        using var end = new HttpRequestMessage(HttpMethod.Delete, "/mcp");
        end.Headers.Add(McpHttpHandler.SessionIdHeader, sessionId);
        Assert.Equal(HttpStatusCode.NoContent, (await test.Client.SendAsync(end, Token)).StatusCode);

        Assert.Equal("deleted", Assert.Single(metrics.WaitFor("shiny.mcp.sessions.closed", 1)).Tags["reason"]);
        Assert.Equal(0, metrics.Of("shiny.mcp.sessions.active").Sum(x => x.Value));

        using var foreign = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        foreign.Headers.Add("Origin", "https://evil.example");
        Assert.Equal(HttpStatusCode.Forbidden, (await test.Client.SendAsync(foreign, Token)).StatusCode);

        using var stale = new HttpRequestMessage(HttpMethod.Delete, "/mcp");
        stale.Headers.Add(McpHttpHandler.SessionIdHeader, "no-such-session");
        Assert.Equal(HttpStatusCode.NotFound, (await test.Client.SendAsync(stale, Token)).StatusCode);

        var rejected = metrics.WaitFor("shiny.mcp.requests.rejected", 2).Select(x => x.Tags["reason"]).Order();
        Assert.Equal(["origin", "unknown_session"], rejected);
    }

    // ---- Tunnels ----

    [Fact]
    public async Task Tunnel_connections_and_relay_streams_are_counted_through_the_relay()
    {
        using var metrics = new Instruments(
            "shiny.tunnel.connections",
            "shiny.tunnel.connections.active",
            "shiny.tunnel.connection.duration",
            "shiny.relay.tunnels.active",
            "shiny.relay.tunnels.closed",
            "shiny.relay.streams.active",
            "shiny.relay.streams.rejected"
        );

        var app = HttpServer.CreateBuilder().Build();
        app.MapGet("/ping", ctx => ctx.Response.WriteTextAsync("pong", cancellationToken: ctx.RequestAborted));

        await using (var relay = await RelayHarness.StartAsync(app, "metrics"))
        {
            using var routed = relay.Route(new HttpRequestMessage(HttpMethod.Get, "/ping"));
            Assert.Equal("pong", await (await relay.Client.SendAsync(routed, Token)).Content.ReadAsStringAsync(Token));

            // On a connection of its own: the client's kept-alive one is pinned to the tunnel and would get a 421.
            using var fresh = new HttpClient { BaseAddress = relay.Client.BaseAddress };
            using var unknown = new HttpRequestMessage(HttpMethod.Get, "/ping");
            unknown.Headers.Host = "nobody.localhost";
            Assert.Equal(HttpStatusCode.NotFound, (await fresh.SendAsync(unknown, Token)).StatusCode);

            var delivered = Assert.Single(metrics.WaitFor("shiny.tunnel.connections", 1));
            Assert.Equal("shiny-relay", delivered.Tags["shiny.tunnel.provider"]);
            Assert.Equal("no_tunnel", Assert.Single(metrics.WaitFor("shiny.relay.streams.rejected", 1)).Tags["reason"]);
            Assert.Equal(1, metrics.Of("shiny.relay.tunnels.active").Sum(x => x.Value));
        }

        // Everything the tunnel and the relay opened is closed again once both are gone.
        metrics.WaitFor("shiny.relay.tunnels.closed", 1);
        metrics.WaitFor("shiny.tunnel.connection.duration", 1);
        Assert.Equal(0, metrics.Of("shiny.relay.tunnels.active").Sum(x => x.Value));
        Assert.Equal(0, metrics.Of("shiny.relay.streams.active").Sum(x => x.Value));
        Assert.Equal(0, metrics.Of("shiny.tunnel.connections.active").Sum(x => x.Value));
    }

    [Fact]
    public async Task A_relay_going_away_is_one_link_drop_and_reconnect_attempts_are_counted()
    {
        using var metrics = new Instruments("shiny.tunnel.link.drops", "shiny.tunnel.link.reconnects");

        var relay = new RelayServer(new RelayServerOptions
        {
            Address = IPAddress.Loopback,
            ControlPort = 0,
            PublicPort = 0,
            Domain = "localhost",
            Token = "secret"
        });
        await relay.StartAsync(Token);

        await using var provider = new RelayTunnelProvider(new RelayTunnelOptions
        {
            Host = "127.0.0.1",
            Port = relay.ControlPort,
            Subdomain = "drops",
            Token = "secret",
            UseTls = false,
            ReconnectDelay = TimeSpan.FromMilliseconds(50)
        });

        var app = HttpServer.CreateBuilder().Build();
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var running = app.RunTunnelAsync(provider, cancellationToken: stopping.Token);

        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (provider.PublicUrl is null && DateTime.UtcNow < deadline)
            await Task.Delay(25, Token);

        // The relay goes away and stays away: one drop, then a run of failed attempts.
        await relay.DisposeAsync();

        var attempts = metrics.WaitFor("shiny.tunnel.link.reconnects", 2);
        Assert.All(attempts, x => Assert.Equal("failure", x.Tags["outcome"]));

        var drop = Assert.Single(metrics.Of("shiny.tunnel.link.drops"));
        Assert.Equal("shiny-relay", drop.Tags["shiny.tunnel.provider"]);

        await stopping.CancelAsync();
        await running.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
    }

    // ---- Collectors ----

    sealed class Instruments : IDisposable
    {
        readonly HashSet<string> names;
        readonly List<(string Name, double Value, IReadOnlyDictionary<string, object?> Tags)> recorded = [];
        readonly MeterListener listener;

        public Instruments(params string[] instrumentNames)
        {
            this.names = [.. instrumentNames];
            this.listener = new MeterListener
            {
                InstrumentPublished = (instrument, l) =>
                {
                    if (instrument.Meter.Name == HttpServerTelemetry.MeterName && this.names.Contains(instrument.Name))
                        l.EnableMeasurementEvents(instrument);
                }
            };

            this.listener.SetMeasurementEventCallback<double>((i, value, tags, _) => this.Record(i.Name, value, tags));
            this.listener.SetMeasurementEventCallback<long>((i, value, tags, _) => this.Record(i.Name, value, tags));
            this.listener.Start();
        }

        public void RecordObservable() => this.listener.RecordObservableInstruments();

        void Record(string name, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var copy = new Dictionary<string, object?>(tags.Length);
            foreach (var tag in tags)
                copy[tag.Key] = tag.Value;

            lock (this.recorded)
                this.recorded.Add((name, value, copy));
        }

        public List<(double Value, IReadOnlyDictionary<string, object?> Tags)> Of(string name)
        {
            lock (this.recorded)
                return this.recorded.Where(x => x.Name == name).Select(x => (x.Value, x.Tags)).ToList();
        }

        /// <summary>
        /// Waits for a number of measurements of one instrument; they land as the work unwinds, not as the client
        /// returns.
        /// </summary>
        public List<(double Value, IReadOnlyDictionary<string, object?> Tags)> WaitFor(string name, int count)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);

            while (DateTime.UtcNow < deadline && this.Of(name).Count < count)
                Thread.Sleep(10);

            var found = this.Of(name);
            Assert.True(found.Count >= count, $"Expected {count} measurements of {name}, saw {found.Count}.");

            return found;
        }

        public void Dispose() => this.listener.Dispose();
    }

    sealed class Spans : IDisposable
    {
        readonly List<Activity> stopped = [];
        readonly ActivityListener listener;

        public Spans()
        {
            this.listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == HttpServerTelemetry.ActivitySourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activity =>
                {
                    lock (this.stopped)
                        this.stopped.Add(activity);
                }
            };

            ActivitySource.AddActivityListener(this.listener);
        }

        public Activity WaitFor(string displayName)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);

            while (DateTime.UtcNow < deadline && this.Find(displayName) is null)
                Thread.Sleep(10);

            return this.Find(displayName) ?? throw new Xunit.Sdk.XunitException($"No span named {displayName}.");
        }

        Activity? Find(string displayName)
        {
            lock (this.stopped)
                return this.stopped.FirstOrDefault(x => x.DisplayName == displayName);
        }

        public void Dispose() => this.listener.Dispose();
    }
}
