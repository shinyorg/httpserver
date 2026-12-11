using System;

namespace Shiny.Net.HttpServer.SourceGenerators;

/// <summary>Which mediator shape a handler implements, which decides how the result is written.</summary>
enum MediatorKind
{
    /// <summary><c>IRequestHandler&lt;TRequest, TResult&gt;</c> — one result, written as JSON.</summary>
    Request,

    /// <summary><c>ICommandHandler&lt;TCommand&gt;</c> — no result, answered with a status code.</summary>
    Command,

    /// <summary><c>IStreamRequestHandler&lt;TRequest, TResult&gt;</c> — many results, written as SSE.</summary>
    Stream
}

/// <summary>
/// How one member of a contract gets its value.
/// <para>
/// <see cref="IsConstructorParameter"/> decides where it lands in the emitted construction: a
/// positional record is built by calling its constructor, and anything left over is assigned in an
/// object initializer.
/// </para>
/// </summary>
sealed record MediatorMemberModel(
    string MemberName,
    string TypeFullyQualified,
    string TypeDisplay,
    BindingSource Source,
    string BindingKey,
    ScalarKind ScalarKind,
    string? ElementTypeFullyQualified,
    string? DefaultLiteral,
    bool IsConstructorParameter
) : IEquatable<MediatorMemberModel>;

/// <summary>One published endpoint: a contract, a verb, a route, and how to fill the contract in.</summary>
sealed record MediatorEndpointModel(
    string HttpMethod,
    string RouteTemplate,
    MediatorKind Kind,
    string HandlerDisplayName,
    string ContractFullyQualified,
    string ContractDisplay,
    string? ResultFullyQualified,

    // True for POST/PUT/PATCH, where the contract is deserialized from the request body.
    bool BindsFromBody,

    // The contract's [Body] property (Shiny.Mediator.Http) when it has one: only that property is read
    // from the body, and Members carries what comes from the route, query and headers. Null when the
    // whole contract is the body.
    string? BodyMemberName,
    string? BodyTypeFullyQualified,

    // For a [Body] contract: the constructor arguments in order (__body.Value, __m_{name}, or a default for a
    // parameter the client never sends), and whether the body went in through the constructor rather than
    // an object initializer. Empty / false otherwise.
    EquatableArray<string> BodyConstructorArguments,
    bool BodyInConstructor,

    // [Body(BodySerialization.FormUrlEncoded)]: the body type's own members, each read from a form field
    // when the request is a form. A JSON request is still read as JSON, because that is what the
    // Shiny.Mediator HTTP client sends. Constructor members come first, in parameter order.
    bool BodyFormEncoded,
    EquatableArray<MediatorMemberModel> BodyFormMembers,

    // Route tokens applied over a body-bound contract, e.g. the {id} in PUT /widgets/{id}.
    // Empty for everything else.
    EquatableArray<MediatorMemberModel> RouteOverrides,

    // True when RouteOverrides are applied with a with expression.
    bool ContractIsRecord,

    // Members bound from the route, query string and headers. Empty when the whole contract is the body.
    EquatableArray<MediatorMemberModel> Members,

    string? OperationId,
    string? Summary,
    string? Description,
    EquatableArray<string> Tags,
    bool ApiExcluded,
    string? EventName,
    int SuccessStatusCode,
    AuthorizationModel Authorization,
    EndpointPolicyModel Policies
) : IEquatable<MediatorEndpointModel>;

/// <summary>Every endpoint published by one handler class.</summary>
sealed record MediatorHandlerModel(
    string FullyQualifiedName,
    string DisplayName,
    string SafeName,
    EquatableArray<MediatorEndpointModel> Endpoints
) : IEquatable<MediatorHandlerModel>;
