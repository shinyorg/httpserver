using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shiny.Mediator;
using Shiny.Net.HttpServer.Mediator;
using Shiny.Net.HttpServer.OpenApi;
using Shiny.Net.HttpServer.Security;

namespace Shiny.Net.HttpServer.Tests;

// ---------------------------------------------------------------------------
// These compile against the mediator generator's real output. The handlers below
// are turned into route registrations and binders at build time, and every
// assertion goes through a real socket — so a regression in the emitted binding
// shows up as a failing HTTP response rather than a string comparison against
// expected source.
// ---------------------------------------------------------------------------

public record Gadget(int Id, string Name);

public record GetGadget(int Id) : IRequest<Gadget>;

public record ListGadgets(string? Search, int Take = 10) : IRequest<IReadOnlyList<Gadget>>;

public record CreateGadget(string Name) : IRequest<Gadget>;

public record RenameGadget : IRequest<Gadget>
{
    public int Id { get; set; }

    public string Name { get; set; } = "";
}

public record DeleteGadget(int Id) : ICommand;

public record ArchiveGadget(int Id) : ICommand;

public record WatchGadgets(int Count) : IStreamRequest<Gadget>;

public enum Sharpness { Blunt, Keen }

public record MeasureGadget(Sharpness Sharpness, int? Depth, string[] Tags) : IRequest<string>;

public record GadgetReview(int Stars, string Text);

// The shape a Shiny.Mediator HTTP client contract has: only [Body] travels in the body, the
// rest on the URL and in headers.
public class ReviewGadget : IRequest<string>
{
    public int Id { get; set; }

    [Shiny.Mediator.Http.Query]
    public string? Source { get; set; }

    [Shiny.Mediator.Http.Header("X-Reviewer")]
    public string? Reviewer { get; set; }

    [Shiny.Mediator.Http.Body]
    public GadgetReview Review { get; set; } = null!;
}

// The same shape as a positional record: the body, route token and header come in through the
// constructor, a [Query] property through an initializer, and Note is never sent so it keeps its default.
public record RateGadget(
    int Id,
    [property: Shiny.Mediator.Http.Header("X-Reviewer")] string Reviewer,
    [property: Shiny.Mediator.Http.Body] GadgetReview Review,
    string? Note = null
) : IRequest<string>
{
    [Shiny.Mediator.Http.Query]
    public string? Source { get; init; }
}

// A form-encoded [Body]: read from form fields when the request is a form, from JSON otherwise.
public record GadgetNote(string Text, int Priority, [property: JsonPropertyName("tag_list")] string[]? Tags = null)
{
    public bool? Pinned { get; init; }
}

public class NoteGadget : IRequest<string>
{
    public int Id { get; set; }

    [Shiny.Mediator.Http.Body(Shiny.Mediator.Http.BodySerialization.FormUrlEncoded)]
    public GadgetNote Note { get; set; } = null!;
}

// A [Body] that is the contract itself still reads the whole contract.
public class TagGadget : IRequest<string>
{
    public string Tag { get; set; } = "";

    [Shiny.Mediator.Http.Body, JsonIgnore]
    public TagGadget Self => this;
}

[MediatorHttpGroup("/api/gadgets", Tags = ["Gadgets"], Summary = "Gadget operations")]
public class GadgetHandlers :
    IRequestHandler<GetGadget, Gadget>,
    IRequestHandler<ListGadgets, IReadOnlyList<Gadget>>,
    IRequestHandler<CreateGadget, Gadget>,
    IRequestHandler<RenameGadget, Gadget>,
    IRequestHandler<MeasureGadget, string>,
    IRequestHandler<ReviewGadget, string>,
    IRequestHandler<RateGadget, string>,
    IRequestHandler<NoteGadget, string>,
    IRequestHandler<TagGadget, string>,
    ICommandHandler<DeleteGadget>,
    ICommandHandler<ArchiveGadget>,
    IStreamRequestHandler<WatchGadgets, Gadget>
{
    public static readonly List<string> Sent = [];

    [MediatorHttpGet("/{id:int}", OperationId = "GetGadget", Summary = "One gadget")]
    public Task<Gadget> Handle(GetGadget request, IMediatorContext context, CancellationToken ct)
        => Task.FromResult(new Gadget(request.Id, "gadget-" + request.Id));

    [MediatorHttpGet("/")]
    public Task<IReadOnlyList<Gadget>> Handle(ListGadgets request, IMediatorContext context, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<Gadget>>(
            Enumerable
                .Range(1, request.Take)
                .Select(i => new Gadget(i, (request.Search ?? "gadget") + "-" + i))
                .ToList()
        );

    [MediatorHttpPost("/")]
    public Task<Gadget> Handle(CreateGadget request, IMediatorContext context, CancellationToken ct)
        => Task.FromResult(new Gadget(99, request.Name));

    // The route token has to win over whatever the body claimed.
    [MediatorHttpPut("/{id:int}")]
    public Task<Gadget> Handle(RenameGadget request, IMediatorContext context, CancellationToken ct)
        => Task.FromResult(new Gadget(request.Id, request.Name));

    [MediatorHttpPost("/{id:int}/reviews")]
    public Task<string> Handle(ReviewGadget request, IMediatorContext context, CancellationToken ct)
        => Task.FromResult(
            $"{request.Id}|{request.Source ?? "null"}|{request.Reviewer ?? "null"}|{request.Review.Stars}|{request.Review.Text}"
        );

    [MediatorHttpPost("/{id:int}/ratings")]
    public Task<string> Handle(RateGadget request, IMediatorContext context, CancellationToken ct)
        => Task.FromResult(
            $"{request.Id}|{request.Source ?? "null"}|{request.Reviewer}|{request.Review.Stars}|{request.Review.Text}|{request.Note ?? "null"}"
        );

    [MediatorHttpPost("/{id:int}/notes")]
    public Task<string> Handle(NoteGadget request, IMediatorContext context, CancellationToken ct)
        => Task.FromResult(
            $"{request.Id}|{request.Note.Text}|{request.Note.Priority}|{string.Join(",", request.Note.Tags ?? [])}|{request.Note.Pinned?.ToString() ?? "null"}"
        );

    [MediatorHttpPost("/tags")]
    public Task<string> Handle(TagGadget request, IMediatorContext context, CancellationToken ct)
        => Task.FromResult("tag-" + request.Tag);

    [MediatorHttpGet("/measure")]
    public Task<string> Handle(MeasureGadget request, IMediatorContext context, CancellationToken ct)
        => Task.FromResult(
            $"{request.Sharpness}|{request.Depth?.ToString() ?? "null"}|{string.Join('-', request.Tags)}"
        );

    [MediatorHttpDelete("/{id:int}")]
    public Task Handle(DeleteGadget command, IMediatorContext context, CancellationToken ct)
    {
        Sent.Add("delete-" + command.Id);
        return Task.CompletedTask;
    }

    [MediatorHttpDelete("/{id:int}/archive", SuccessStatusCode = 202)]
    public Task Handle(ArchiveGadget command, IMediatorContext context, CancellationToken ct)
    {
        Sent.Add("archive-" + command.Id);
        return Task.CompletedTask;
    }

    [MediatorHttpGet("/watch/{count:int}", EventName = "gadget")]
    public async IAsyncEnumerable<Gadget> Handle(
        WatchGadgets request,
        IMediatorContext context,
        [EnumeratorCancellation] CancellationToken ct
    )
    {
        for (var i = 1; i <= request.Count; i++)
        {
            await Task.Yield();
            yield return new Gadget(i, "watched-" + i);
        }
    }
}

[MediatorHttpGroup("/api/secure", RequiresAuthorization = true)]
public class SecureGadgetHandlers :
    IRequestHandler<SecretGadget, Gadget>,
    IRequestHandler<OpenGadget, Gadget>
{
    [MediatorHttpGet("/secret")]
    public Task<Gadget> Handle(SecretGadget request, IMediatorContext context, CancellationToken ct)
        => Task.FromResult(new Gadget(1, "secret"));

    [MediatorHttpGet("/open", AllowAnonymous = true)]
    public Task<Gadget> Handle(OpenGadget request, IMediatorContext context, CancellationToken ct)
        => Task.FromResult(new Gadget(2, "open"));
}

public record SecretGadget : IRequest<Gadget>;

[MediatorHttpGroup("/api/role-gadgets", Roles = ["admin"])]
public class RoleGadgetHandlers : IRequestHandler<RoleGadget, Gadget>
{
    [MediatorHttpGet("/report", Roles = ["viewer"])]
    public Task<Gadget> Handle(RoleGadget request, IMediatorContext context, CancellationToken ct)
        => Task.FromResult(new Gadget(3, "report"));
}

public record RoleGadget : IRequest<Gadget>;

public record OpenGadget : IRequest<Gadget>;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Gadget))]
[JsonSerializable(typeof(IReadOnlyList<Gadget>))]
[JsonSerializable(typeof(CreateGadget))]
[JsonSerializable(typeof(RenameGadget))]
[JsonSerializable(typeof(GadgetReview))]
[JsonSerializable(typeof(GadgetNote))]
[JsonSerializable(typeof(TagGadget))]
[JsonSerializable(typeof(string))]
public partial class MediatorTestJson : JsonSerializerContext;

public class MediatorEndpointTests
{
    static CancellationToken Token => TestContext.Current.CancellationToken;

    static Task<TestServer> StartAsync() => TestServer.StartAsync(
        app => app.MapGeneratedMediatorEndpoints(),
        builder => builder.Services
            // Shiny.Mediator's stream pipeline includes a timer-refresh middleware that takes an
            // IConfiguration. A bare container has none, so a stream request would fail on its
            // first item — after the event-stream headers had already gone out.
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .AddShinyMediator(_ => { })
            .AddScoped<IRequestHandler<GetGadget, Gadget>, GadgetHandlers>()
            .AddScoped<IRequestHandler<ListGadgets, IReadOnlyList<Gadget>>, GadgetHandlers>()
            .AddScoped<IRequestHandler<CreateGadget, Gadget>, GadgetHandlers>()
            .AddScoped<IRequestHandler<RenameGadget, Gadget>, GadgetHandlers>()
            .AddScoped<IRequestHandler<MeasureGadget, string>, GadgetHandlers>()
            .AddScoped<IRequestHandler<ReviewGadget, string>, GadgetHandlers>()
            .AddScoped<IRequestHandler<RateGadget, string>, GadgetHandlers>()
            .AddScoped<IRequestHandler<NoteGadget, string>, GadgetHandlers>()
            .AddScoped<IRequestHandler<TagGadget, string>, GadgetHandlers>()
            .AddScoped<ICommandHandler<DeleteGadget>, GadgetHandlers>()
            .AddScoped<ICommandHandler<ArchiveGadget>, GadgetHandlers>()
            .AddScoped<IStreamRequestHandler<WatchGadgets, Gadget>, GadgetHandlers>()
    );

    [Fact]
    public async Task Binds_a_route_token_into_the_contract()
    {
        await using var server = await StartAsync();

        Assert.Equal(
            """{"id":7,"name":"gadget-7"}""",
            await server.Client.GetStringAsync("/api/gadgets/7", Token)
        );
    }

    /// <summary>
    /// The group prefix and the member template combine the same way <c>[Route]</c> does — the two
    /// generators share the template parser precisely so this cannot drift.
    /// </summary>
    [Fact]
    public async Task Combines_the_group_prefix_with_the_endpoint_template()
    {
        await using var server = await StartAsync();

        var gadgets = await server.Client.GetFromJsonAsync<Gadget[]>("/api/gadgets?take=2", Token);

        Assert.NotNull(gadgets);
        Assert.Equal(2, gadgets!.Length);
    }

    [Fact]
    public async Task Binds_query_members_with_their_declared_defaults()
    {
        await using var server = await StartAsync();

        var defaulted = await server.Client.GetFromJsonAsync<Gadget[]>("/api/gadgets", Token);
        Assert.Equal(10, defaulted!.Length);

        var searched = await server.Client.GetFromJsonAsync<Gadget[]>("/api/gadgets?search=widget&take=1", Token);
        Assert.Equal("widget-1", searched!.Single().Name);
    }

    [Fact]
    public async Task Binds_enums_nullables_and_arrays_from_the_query_string()
    {
        await using var server = await StartAsync();

        // A request result is written as JSON, so a string result arrives quoted.
        Assert.Equal(
            "\"Keen|3|a-b\"",
            await server.Client.GetStringAsync("/api/gadgets/measure?sharpness=Keen&depth=3&tags=a&tags=b", Token)
        );

        Assert.Equal(
            "\"Blunt|null|\"",
            await server.Client.GetStringAsync("/api/gadgets/measure?sharpness=Blunt", Token)
        );
    }

    [Fact]
    public async Task Returns_400_when_a_member_cannot_be_bound()
    {
        await using var server = await StartAsync();

        var response = await server.Client.GetAsync("/api/gadgets/measure?sharpness=NotAThing", Token);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Reads_the_whole_contract_from_the_body_on_a_post()
    {
        await using var server = await StartAsync();

        var response = await server.Client.PostAsync(
            "/api/gadgets",
            new StringContent("""{"name":"from-body"}""", Encoding.UTF8, "application/json"),
            Token
        );

        response.EnsureSuccessStatusCode();
        Assert.Equal("""{"id":99,"name":"from-body"}""", await response.Content.ReadAsStringAsync(Token));
    }

    /// <summary>
    /// A Shiny.Mediator HTTP client posts only the [Body] property, with the route token, [Query] and
    /// [Header] members on the URL and headers - the endpoint has to read the same shape back.
    /// </summary>
    [Fact]
    public async Task Reads_only_the_body_property_of_a_mediator_http_contract()
    {
        await using var server = await StartAsync();

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/gadgets/7/reviews?Source=app")
        {
            Content = new StringContent("""{"stars":5,"text":"sharp"}""", Encoding.UTF8, "application/json")
        };
        request.Headers.Add("X-Reviewer", "ann");

        var response = await server.Client.SendAsync(request, Token);

        response.EnsureSuccessStatusCode();
        Assert.Equal("\"7|app|ann|5|sharp\"", await response.Content.ReadAsStringAsync(Token));
    }

    [Fact]
    public async Task Leaves_optional_query_and_header_members_null_when_absent()
    {
        await using var server = await StartAsync();

        var response = await server.Client.PostAsync(
            "/api/gadgets/3/reviews",
            new StringContent("""{"stars":1,"text":"dull"}""", Encoding.UTF8, "application/json"),
            Token
        );

        response.EnsureSuccessStatusCode();
        Assert.Equal("\"3|null|null|1|dull\"", await response.Content.ReadAsStringAsync(Token));
    }

    [Fact]
    public async Task Rejects_a_missing_body_property()
    {
        await using var server = await StartAsync();

        var response = await server.Client.PostAsync(
            "/api/gadgets/3/reviews",
            new StringContent("", Encoding.UTF8, "application/json"),
            Token
        );

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    /// <summary>
    /// Shiny.Mediator's HTTP client takes positional records with <c>[property: Body]</c>, which have no
    /// parameterless constructor - the endpoint builds them through the constructor instead.
    /// </summary>
    [Fact]
    public async Task Builds_a_positional_record_mediator_http_contract_through_its_constructor()
    {
        await using var server = await StartAsync();

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/gadgets/9/ratings?Source=web")
        {
            Content = new StringContent("""{"stars":4,"text":"keen"}""", Encoding.UTF8, "application/json")
        };
        request.Headers.Add("X-Reviewer", "bo");

        var response = await server.Client.SendAsync(request, Token);

        response.EnsureSuccessStatusCode();
        Assert.Equal("\"9|web|bo|4|keen|null\"", await response.Content.ReadAsStringAsync(Token));
    }

    [Fact]
    public async Task Rejects_a_positional_record_contract_missing_a_required_header()
    {
        await using var server = await StartAsync();

        var response = await server.Client.PostAsync(
            "/api/gadgets/9/ratings",
            new StringContent("""{"stars":4,"text":"keen"}""", Encoding.UTF8, "application/json"),
            Token
        );

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Reads_a_form_encoded_body_property_from_form_fields()
    {
        await using var server = await StartAsync();

        var response = await server.Client.PostAsync(
            "/api/gadgets/4/notes",
            new FormUrlEncodedContent([
                new("text", "oil it"),
                new("priority", "2"),
                new("tag_list", "a"),
                new("tag_list", "b"),
                new("pinned", "true")
            ]),
            Token
        );

        response.EnsureSuccessStatusCode();
        Assert.Equal("\"4|oil it|2|a,b|True\"", await response.Content.ReadAsStringAsync(Token));
    }

    [Fact]
    public async Task Reads_a_form_encoded_body_property_from_multipart_form_fields()
    {
        await using var server = await StartAsync();

        using var content = new MultipartFormDataContent
        {
            { new StringContent("hone it"), "text" },
            { new StringContent("1"), "priority" }
        };

        var response = await server.Client.PostAsync("/api/gadgets/4/notes", content, Token);

        response.EnsureSuccessStatusCode();
        Assert.Equal("\"4|hone it|1||null\"", await response.Content.ReadAsStringAsync(Token));
    }

    /// <summary>
    /// The Shiny.Mediator HTTP client sends every [Body] as JSON, whatever its BodySerialization says,
    /// so a form-encoded body still has to read a JSON request.
    /// </summary>
    [Fact]
    public async Task Reads_a_form_encoded_body_property_sent_as_json()
    {
        await using var server = await StartAsync();

        var response = await server.Client.PostAsync(
            "/api/gadgets/5/notes",
            new StringContent("""{"text":"wipe","priority":3,"tag_list":["x"]}""", Encoding.UTF8, "application/json"),
            Token
        );

        response.EnsureSuccessStatusCode();
        Assert.Equal("\"5|wipe|3|x|null\"", await response.Content.ReadAsStringAsync(Token));
    }

    [Theory]
    [InlineData("text=oil")]
    [InlineData("text=oil&priority=high")]
    public async Task Rejects_a_form_encoded_body_with_a_missing_or_invalid_field(string form)
    {
        await using var server = await StartAsync();

        var response = await server.Client.PostAsync(
            "/api/gadgets/4/notes",
            new StringContent(form, Encoding.UTF8, "application/x-www-form-urlencoded"),
            Token
        );

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("form field 'Priority'", await response.Content.ReadAsStringAsync(Token));
    }

    [Fact]
    public async Task Reads_the_whole_contract_when_the_body_property_is_the_contract()
    {
        await using var server = await StartAsync();

        var response = await server.Client.PostAsync(
            "/api/gadgets/tags",
            new StringContent("""{"tag":"blue"}""", Encoding.UTF8, "application/json"),
            Token
        );

        response.EnsureSuccessStatusCode();
        Assert.Equal("\"tag-blue\"", await response.Content.ReadAsStringAsync(Token));
    }

    /// <summary>
    /// The URL says which resource is being addressed, so a body that disagrees does not get to win.
    /// </summary>
    [Fact]
    public async Task Applies_a_route_token_over_a_body_bound_contract()
    {
        await using var server = await StartAsync();

        var response = await server.Client.PutAsync(
            "/api/gadgets/42",
            new StringContent("""{"id":-1,"name":"renamed"}""", Encoding.UTF8, "application/json"),
            Token
        );

        response.EnsureSuccessStatusCode();
        Assert.Equal("""{"id":42,"name":"renamed"}""", await response.Content.ReadAsStringAsync(Token));
    }

    [Fact]
    public async Task Answers_a_command_with_204_and_no_body()
    {
        await using var server = await StartAsync();
        GadgetHandlers.Sent.Clear();

        var response = await server.Client.DeleteAsync("/api/gadgets/5", Token);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Contains("delete-5", GadgetHandlers.Sent);
    }

    [Fact]
    public async Task Honours_a_custom_success_status_code()
    {
        await using var server = await StartAsync();

        var response = await server.Client.DeleteAsync("/api/gadgets/6/archive", Token);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
    }

    [Fact]
    public async Task Streams_a_stream_request_as_server_sent_events()
    {
        await using var server = await StartAsync();

        using var response = await server.Client.GetAsync(
            "/api/gadgets/watch/3",
            HttpCompletionOption.ResponseHeadersRead,
            Token
        );

        response.EnsureSuccessStatusCode();
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);

        // Read frames as they arrive rather than waiting for the body to end: an event stream is
        // not obliged to close, and this test is about what comes down it.
        await using var body = await response.Content.ReadAsStreamAsync(Token);
        using var reader = new StreamReader(body);

        var seen = new StringBuilder();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));

        while (!seen.ToString().Contains("watched-3", StringComparison.Ordinal))
        {
            var line = await reader.ReadLineAsync(timeout.Token);
            if (line is null)
                break;

            seen.AppendLine(line);
        }

        var text = seen.ToString();

        Assert.Contains("event:gadget", text);
        Assert.Contains("""{"id":1,"name":"watched-1"}""", text);
        Assert.Contains("""{"id":3,"name":"watched-3"}""", text);
    }

    [Fact]
    public async Task Puts_the_group_summary_and_tags_into_the_openapi_document()
    {
        await using var server = await StartAsync();

        var document = OpenApiDocumentBuilder.BuildJson(server.Server);

        Assert.Contains("\"Gadgets\"", document);
        Assert.Contains("GetGadget", document);
        Assert.Contains("/api/gadgets/{id}", document);
    }
}

/// <summary>
/// Authorization is emitted as endpoint metadata rather than checked inside the handler, so a
/// denied request never reaches the mediator at all.
/// </summary>
public class MediatorAuthorizationTests
{
    static CancellationToken Token => TestContext.Current.CancellationToken;

    static Task<TestServer> StartAsync() => TestServer.StartAsync(
        app =>
        {
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapSecureGadgetHandlersMediatorEndpoints();
        },
        builder =>
        {
            builder.Services
                .AddShinyMediator(_ => { })
                .AddScoped<IRequestHandler<SecretGadget, Gadget>, SecureGadgetHandlers>()
                .AddScoped<IRequestHandler<OpenGadget, Gadget>, SecureGadgetHandlers>();

            builder
                .AddAuthentication()
                .AddBasic((Action<BasicAuthenticationOptions>)(o =>
                {
                    o.Realm = "test";
                    o.AddUser("u", "p");
                }));

            builder.AddAuthorization();
        }
    );

    [Fact]
    public async Task Refuses_an_unauthenticated_caller_on_a_protected_group()
    {
        await using var server = await StartAsync();

        var response = await server.Client.GetAsync("/api/secure/secret", Token);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Lets_an_endpoint_opt_out_of_its_group()
    {
        await using var server = await StartAsync();

        var response = await server.Client.GetAsync("/api/secure/open", Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // A group's roles and an endpoint's used to be concatenated into one any-of list, so an endpoint's
    // viewer role let a caller past the group's admin requirement.
    [Fact]
    public async Task An_endpoint_role_narrows_its_group_role()
    {
        await using var server = await TestServer.StartAsync(
            app =>
            {
                app.UseAuthentication();
                app.UseAuthorization();
                app.MapRoleGadgetHandlersMediatorEndpoints();
            },
            builder =>
            {
                builder.Services
                    .AddShinyMediator(_ => { })
                    .AddScoped<IRequestHandler<RoleGadget, Gadget>, RoleGadgetHandlers>();

                builder
                    .AddAuthentication()
                    .AddBasic((Action<BasicAuthenticationOptions>)(o =>
                    {
                        o.Realm = "test";
                        o.AddUser("viewer", "p", "viewer");
                        o.AddUser("both", "p", "admin", "viewer");
                    }));

                builder.AddAuthorization();
            }
        );

        Assert.Equal(HttpStatusCode.Forbidden, await GetAsync(server, "viewer"));
        Assert.Equal(HttpStatusCode.OK, await GetAsync(server, "both"));

        static async Task<HttpStatusCode> GetAsync(TestServer server, string user)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/role-gadgets/report");
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
                "Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":p"))
            );

            using var response = await server.Client.SendAsync(request, Token);
            return response.StatusCode;
        }
    }
}
