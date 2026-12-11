extern alias MediatorGenerator;

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using MediatorEndpointGenerator = MediatorGenerator::Shiny.Net.HttpServer.SourceGenerators.MediatorEndpointGenerator;

namespace Shiny.Net.HttpServer.Tests;

/// <summary>
/// The mediator generator's handling of Shiny.Mediator <c>[Body]</c> contracts. The shapes it accepts are
/// exercised end to end by <see cref="MediatorEndpointTests"/>; these check what it refuses and that what it
/// emits compiles.
/// </summary>
public class MediatorGeneratorTests
{
    static ImmutableArray<Diagnostic> Run(string source, out string generated)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(path => MetadataReference.CreateFromFile(path))
            .Append(MetadataReference.CreateFromFile(typeof(HttpServer).Assembly.Location))
            .Append(MetadataReference.CreateFromFile(typeof(Shiny.Net.HttpServer.Mediator.MediatorHttpPostAttribute).Assembly.Location))
            .Append(MetadataReference.CreateFromFile(typeof(Shiny.Mediator.IMediator).Assembly.Location));

        var compilation = CSharpCompilation.Create(
            "Fixture",
            [CSharpSyntaxTree.ParseText(source)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
        );

        var driver = CSharpGeneratorDriver.Create(new MediatorEndpointGenerator())
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);

        generated = string.Join("\n", driver.GetRunResult().GeneratedTrees.Select(t => t.ToString()));

        // The generated code has to compile too.
        return [.. diagnostics, .. output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error)];
    }

    static string[] Ids(string source) => [.. Run(source, out _).Select(d => d.Id).Distinct().Order()];

    const string Usings = """
        using System.Threading;
        using System.Threading.Tasks;
        using Shiny.Mediator;
        using Shiny.Mediator.Http;
        using Shiny.Net.HttpServer.Mediator;

        public record Dto(int Stars);

        """;

    static string Handler(string contract, string route = "/items/{id}") => $$"""
        public class Handlers : IRequestHandler<{{contract}}, string>
        {
            [MediatorHttpPost("{{route}}")]
            public Task<string> Handle({{contract}} request, IMediatorContext context, CancellationToken ct) => Task.FromResult("");
        }
        """;

    [Fact]
    public void A_positional_record_body_contract_compiles_through_its_constructor()
    {
        var diagnostics = Run(Usings + """
            public record Rate(int Id, [property: Header("X-Who")] string? Who, [property: Body] Dto Body, string Unsent = "x") : IRequest<string>
            {
                [Query] public int? Page { get; init; }
            }
            """ + Handler("Rate"), out var generated);

        Assert.Empty(diagnostics);
        Assert.Contains("new global::Rate(__m_Id, __m_Who, __bodyValue, \"x\") { Page = __m_Page }", generated);
    }

    [Fact]
    public void A_class_body_contract_compiles_through_its_setters()
    {
        var diagnostics = Run(Usings + """
            public class Rate : IRequest<string>
            {
                public int Id { get; set; }
                [Body] public Dto Body { get; set; } = null!;
            }
            """ + Handler("Rate"), out var generated);

        Assert.Empty(diagnostics);
        Assert.Contains("new global::Rate() { Body = __bodyValue, Id = __m_Id }", generated);
    }

    [Fact]
    public void A_constructor_parameter_the_client_never_sends_gets_its_default()
    {
        var diagnostics = Run(Usings + """
            public record Rate([property: Body] Dto Body, string Unsent) : IRequest<string>;
            """ + Handler("Rate", "/items"), out var generated);

        Assert.Empty(diagnostics);
        Assert.Contains("new global::Rate(__bodyValue, default!)", generated);
    }

    [Fact]
    public void A_form_encoded_body_reads_form_fields_and_falls_back_to_json()
    {
        var diagnostics = Run(Usings + """
            public record Note(string Text, int Priority);
            public class Rate : IRequest<string>
            {
                [Body(BodySerialization.FormUrlEncoded)] public Note Body { get; set; } = null!;
            }
            """ + Handler("Rate", "/items"), out var generated);

        Assert.Empty(diagnostics);
        Assert.Contains("FormExtensions.HasFormContentType(__ctx.Request)", generated);
        Assert.Contains("__bodyValue = new global::Note(__f_Text, __f_Priority);", generated);
        Assert.Contains("TryReadBodyAsync<global::Note>", generated);
        Assert.Contains("ContentType = \"application/x-www-form-urlencoded\"", generated);
    }

    [Fact]
    public void A_form_encoded_body_member_a_form_field_cannot_become_is_SWM012() => Assert.Equal(["SWM012"], Ids(Usings + """
        public record Note(string Text, Dto Nested);
        public class Rate : IRequest<string>
        {
            [Body(BodySerialization.FormUrlEncoded)] public Note Body { get; set; } = null!;
        }
        """ + Handler("Rate", "/items")));

    [Fact]
    public void A_body_with_no_setter_and_no_constructor_parameter_is_SWM011() => Assert.Equal(["SWM011"], Ids(Usings + """
        public class Rate : IRequest<string>
        {
            [Body] public Dto Body { get; } = new(0);
        }
        """ + Handler("Rate", "/items")));

    [Fact]
    public void A_body_contract_with_no_accessible_constructor_is_SWM011() => Assert.Equal(["SWM011"], Ids(Usings + """
        public class Rate : IRequest<string>
        {
            Rate() { }
            [Body] public Dto Body { get; set; } = null!;
        }
        """ + Handler("Rate", "/items")));
}
