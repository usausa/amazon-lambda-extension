# AmazonLambdaExtension

English | [日本語](README.ja.md)

Source Generator for AWS Lambda HTTP API / Event handlers, inspired by [Amazon.Lambda.Annotations](https://github.com/aws/aws-lambda-dotnet/blob/master/Libraries/src/Amazon.Lambda.Annotations/README.md).

## What is this?

AmazonLambdaExtension is a library that uses .NET Source Generators to auto-generate boilerplate code for AWS Lambda functions.
It lets you declaratively describe parameter binding, the filter pipeline, and DI integration for HTTP API (API Gateway v2).

## Features

- **Dependency Injection** — Just declare a DI container with the `[ServiceResolver]` attribute and constructor arguments are resolved automatically.
- **Parameter binding** — `[FromRoute]` / `[FromQuery]` / `[FromHeader]` / `[FromBody]` / `[FromServices]` / `[FromAuthorizer]` / `[FromCookie]` / `ClaimsPrincipal`
- **HTTP results** — Status-code-aware responses via `IHttpResult` / `HttpResults`.
- **Authorizer** — Lambda authorizer generation via `[HttpApiAuthorizer]`.
- **Filter pipeline** — Chain multiple classes implementing `ILambdaFilter` with `[Filter<T>(Order = N)]`.
- **AOT compatible** — Zero AOT warnings with `IsAotCompatible=true` and `JsonSerializerContext`-based JSON serialization.
- **Native AOT entry point** — `[assembly: LambdaEntryPoint]` generates `Main` that runs the handler selected by `_HANDLER`.
- **Event handler** — Handle non-HTTP events such as SQS with `[Event]`.

## Installation

```xml
<ItemGroup>
  <PackageReference Include="AmazonLambdaExtension" Version="x.x.x" />
</ItemGroup>
```

The package includes the Source Generator.

## Basic Usage

### 1. Declare a Function class

```csharp
[Lambda]
[ServiceResolver(typeof(ServiceResolver))]
public partial class CrudFunctions
{
    private readonly DataService data;

    public CrudFunctions(DataService data)
    {
        this.data = data;
    }

    [HttpApi(LambdaHttpMethod.Get, "/items/{id}")]
    public async ValueTask<IHttpResult> GetItem(
        [FromRoute] string id,
        [FromQuery] int page,
        ILambdaContext context)
    {
        var item = await data.GetAsync(id, page);
        return item is null ? HttpResults.NotFound() : HttpResults.Ok(item);
    }

    [HttpApi(LambdaHttpMethod.Post, "/items")]
    public async ValueTask<IHttpResult> CreateItem([FromBody] CreateItemInput input)
    {
        var created = await data.CreateAsync(input);
        return HttpResults.Created($"/items/{created.Id}", created);
    }
}
```

An HTTP handler (`[HttpApi]` / `[FunctionUrl]`) may return any of the following:

| Return value | Behavior |
|:-----|:-----|
| `IHttpResult` / `HttpResult` (via `HttpResults.*`) | Converted to `APIGatewayHttpApiV2ProxyResponse` |
| `APIGatewayHttpApiV2ProxyResponse` | Returned as-is |
| Any other type (POCO) | Wrapped into a `200 OK` JSON response (equivalent to `HttpResults.Ok(value)`) |
| No return value (`void` / `Task` / `ValueTask`) | `200 OK` with no body |

`Task<T>` / `ValueTask<T>` wrappers and synchronous returns are all supported.

A body is written according to its type: a `string` as `text/plain`, `byte[]` / `Stream` as Base64 (`application/octet-stream`), and anything else as JSON by the `IBodySerializer` (the same serializer that reads `[FromBody]`), using the runtime type of the value.

Throw `ApiException` to short-circuit with a specific status code (the message becomes the body):

```csharp
throw new ApiException(404, $"Item '{id}' not found.");
```

### 2. Implement the ServiceResolver

The Source Generator calls `ServiceResolver.ConfigureServices()` to build the DI container.

```csharp
public static class ServiceResolver
{
    public static IServiceCollection ConfigureServices()
    {
        var services = new ServiceCollection();

        // Serializer for request and response bodies (AOT-compatible — no reflection by passing a JsonSerializerContext)
        services.AddSingleton<IBodySerializer>(new JsonBodySerializer(AppJsonContext.Default));
        // Validator for [FromBody] (AOT-compatible — uses the validation information generated for [ValidatableType] types)
        services.AddValidation();
        services.AddSingleton<IRequestValidator, ValidatableTypeRequestValidator>();

        services.AddSingleton<DataService>();
        return services;
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(CreateItemInput))]
[JsonSerializable(typeof(Item))]
internal sealed partial class AppJsonContext : JsonSerializerContext;
```

With `[ServiceResolver]`, the generated code resolves the following from the container. Register the shared components as singletons (other lifetimes are not supported).

- `IBodySerializer` — required in a class with `[HttpApi]` / `[FunctionUrl]` handlers. It reads `[FromBody]` and writes JSON response bodies.
- `IRequestValidator` — required when a `[FromBody]` parameter is validated (`ValidatableTypeRequestValidator` or `DataAnnotationsRequestValidator`; see [Validation](#validation)).
- The filters of the class — resolved for each invocation from its scope (see [Filter Pipeline](#filter-pipeline)).
- `LambdaClaimsOptions`, `LambdaCancellationOptions`, and `IBindingErrorResultFactory` — optional; the defaults are used when they are not registered.

The container is created for each `[Lambda]` class, so singletons are not shared between classes.

Without `[ServiceResolver]`, `JsonBodySerializer.Default`, `DataAnnotationsRequestValidator`, and the parameterless constructors of the filters are used (`JsonBodySerializer.Default` uses reflection; see [AOT Compatibility](#aot-compatibility)). Difference from AzureFunctionsExtension: `AddAzureFunctionExtension()` there registers the default `IBodySerializer` and `IRequestValidator` when they are not registered. Here, a fallback to them in the generated code would bring their AOT warnings even when they are replaced.

### 3. Configure the Lambda Handler

The Source Generator generates a static `{Method}_Handler` method for each handler, so the handler setting of the function is `{Assembly}::{Namespace}.{ClassName}::{Method}_Handler`.
Lambda calls the handler named in the function configuration, so nothing needs to be registered in code. (Difference from AzureFunctionsExtension: Azure Functions finds functions through the Functions host, so the Source Generator there also generates the function metadata for the host.)

```yaml
"CrudGet":
  Type: AWS::Serverless::Function
  Properties:
    Handler: "MyApp::MyApp.CrudFunctions::GetItem_Handler"
```

The Lambda runtime needs a serializer for the request and response of the handler (package `Amazon.Lambda.Serialization.SystemTextJson`).

```csharp
[assembly: LambdaSerializer(typeof(DefaultLambdaJsonSerializer))]
```

## Parameter Binding

| Attribute | Binds from | HTTP API | Event |
|:-----|:-----------|:--------:|:-----:|
| `[FromRoute]` | Path parameter | ✅ | |
| `[FromQuery]` | Query string | ✅ | |
| `[FromHeader("name")]` | HTTP header | ✅ | |
| `[FromBody]` | Request body (JSON) | ✅ | |
| `[FromServices]` / `[FromServices("key")]` | DI container | ✅ | ✅ |
| `[FromAuthorizer("key")]` | Lambda authorizer context | ✅ | |
| `[FromCookie("name")]` | Cookie | ✅ | |
| `ClaimsPrincipal` (no attribute) | JWT authorizer claims | ✅ | |

- **Missing values** — `[FromQuery]` / `[FromRoute]` / `[FromHeader]` / `[FromCookie]` / `[FromAuthorizer]` parameters bind the default value (e.g. `[FromQuery] int page = 1`), `null` for a nullable type (`T?`), or an empty array when the value is missing. For other parameters, `400 Missing parameter: {name}` is returned.
- `[FromHeader]` reads the header by its lowercase name, because HTTP API sends header names in lowercase.
- Parameters with `[FromBody]` are automatically validated with DataAnnotations attributes (see [Validation](#validation)); a 400 is returned on failure. Invalid JSON returns `400 Invalid request body.`, and a non-nullable body type returns `400 Request body is required.` when the body is null/empty. Declaring the body type as nullable (`T?`) allows a null body.
- `[FromBody]` works without a `ServiceResolver`. When none is specified, the default `JsonBodySerializer.Default` and `DataAnnotationsRequestValidator` implementations are used (see [Implement the ServiceResolver](#2-implement-the-serviceresolver)).
- The body of an HTTP API request is a string in the event, so `IBodySerializer` reads and writes strings. Difference from AzureFunctionsExtension: Azure Functions passes the body as a stream, so the serializer there reads it asynchronously (`DeserializeAsync`).
- A `[ServiceResolver]` is required when using `[FromServices]`.
- `[FromServices("key")]` resolves a keyed service (`GetRequiredKeyedService`); without a key it resolves the default service (`GetRequiredService`).
- `[FromAuthorizer("key")]` reads the context returned by the Lambda authorizer (`requestContext.authorizer.lambda`). String, number and boolean values are converted to the parameter type; arrays are not supported.
- `[FromCookie("name")]` reads a cookie from the `cookies` array of the payload v2 (HTTP API does not put cookies in the headers) with the same rules as ASP.NET Core (see [Claims and Cookies](#claims-and-cookies)). It can be used in `[HttpApi]` and `[FunctionUrl]` handlers.
- `[FromCookie]` converts the value like `[FromQuery]`; arrays are not supported.
- **DI lifecycle**: The handler instance itself is a singleton (created once on cold start and reused across the execution environment). For dependencies that need `Scoped`/`Transient` lifetimes, receive them via **`[FromServices]` (a method parameter) or filters** (resolved from, and disposed with, a per-invocation DI scope). Dependencies injected into the handler's constructor are effectively singletons (to avoid captive dependencies). Difference from AzureFunctionsExtension: the function class there is created for each invocation, so its constructor dependencies come from the scope of the invocation.
- The only binding attribute that can be used explicitly in an `[Event]` handler is `[FromServices]`.
- An `[Event]` handler must declare exactly one payload (event body) parameter (zero or multiple is an error).
- `ILambdaContext` can be added as a parameter anywhere (no binding attribute needed).
- `CancellationToken` can be added as a parameter anywhere as well (see [Cancellation](#cancellation)).
- `ClaimsPrincipal` can be added as a parameter in `[HttpApi]` and `[FunctionUrl]` handlers (see [Claims and Cookies](#claims-and-cookies)).
- A `[Lambda]` class must be a top-level, non-generic, non-`abstract` `partial class` (generic types, nested types, records, and `abstract` are not supported; `struct`/`record struct` cannot carry `[Lambda]` at all). Filters likewise cannot be `abstract` without a `[ServiceResolver]`.
- `ConfigureServices()` of `[ServiceResolver]` only needs to be a `static` method reachable from the generated code (inside the Lambda class) — `internal` within the same assembly is fine. Likewise, the parameterless constructor of the handler/filter (when there is no `[ServiceResolver]`) is judged by "reachability."
- Handler names must be unique within a class (overloads with the same name are not supported).

### Claims and Cookies

Receive the caller as a `ClaimsPrincipal` parameter (no attribute), as in ASP.NET Core minimal APIs.

```csharp
[HttpApi(LambdaHttpMethod.Get, "/me")]
public IHttpResult GetMe(ClaimsPrincipal user, [FromCookie("theme")] string? theme)
    => user.Identity?.IsAuthenticated == true
        ? HttpResults.Ok(new Me(user.FindFirst("sub")?.Value, user.IsInRole("admin"), theme))
        : HttpResults.Unauthorized();

public sealed record Me(string? Id, bool Admin, string? Theme);
```

- In `[HttpApi]` handlers, the `ClaimsPrincipal` is created from the claims validated by the HTTP API JWT authorizer (`requestContext.authorizer.jwt.claims`). API Gateway passes every claim as a string: a value in `[ ]` (an array, such as `[admin user]`) is split by spaces into claims with the same name, a `map[...]` value (an object) is not split, and `[]` adds no claim.
- `Identity.Name` and `IsInRole` use the `name` and `role` claims by default. To use other claims, register `LambdaClaimsOptions` as a singleton in the `ServiceResolver`.

```csharp
services.AddSingleton(new LambdaClaimsOptions { NameClaimType = "preferred_username", RoleClaimType = "roles" });
```

- With claims, the identity is authenticated. As with ASP.NET Core's JwtBearer, its `AuthenticationType` is `AuthenticationTypes.Federation`, and the `Issuer` of each claim is the `iss` claim (or `LOCAL AUTHORITY`). Without claims (for example, without a JWT authorizer), the `ClaimsPrincipal` is empty and unauthenticated.
- Filters read and replace the caller with `LambdaInvocationContext.User`. It is created when first read, and the handler receives the replaced one. For example, a filter can set the `User` from its own authentication.
- In `[FunctionUrl]` handlers, the `ClaimsPrincipal` is `LambdaInvocationContext.User` with filters, or an unauthenticated one without filters (a Function URL has no JWT authorizer). It cannot be used in `[HttpApiAuthorizer]` and `[Event]` handlers (ALE0406).
- `[FromCookie]` reads cookies with the same rules as ASP.NET Core's `HttpRequest.Cookies`: names are case-insensitive, values are URL-decoded (`+` is kept), the last one wins for the same name, an empty value is ignored (an earlier value stays), an entry with a character that is not allowed (whitespace, `"`, `,`, `;`, `\`, or non-ASCII) or with a space before `=` is ignored, and a quoted value keeps its quotes.
- Difference from AzureFunctionsExtension: the `User` there is the one the app sets on `HttpContext.User` (for example, with JwtBearer). With JwtBearer, `MapInboundClaims = false` and the same `NameClaimType` / `RoleClaimType` give the same claims as here, except for the following, which come from the strings of API Gateway:
  - An array element containing a space is split here, because the separators are lost in the string (`["a b","c"]` arrives as `[a b c]`).
  - An object claim is the `map[...]` string here, and JSON there.
  - The `ValueType` of a claim is always `string` here.

### Validation

A `[FromBody]` parameter is validated by the registered `IRequestValidator` unless `[FromBody(SkipValidate = true)]` is set. The rules are the DataAnnotations attributes (`[Required]`, `[Range]`, `[StringLength]`, ...) and `IValidatableObject`.

| Implementation | AOT support | Use |
|:-----|:--------:|:-----|
| `ValidatableTypeRequestValidator` | ✅ | Uses the validation information that the generator of `Microsoft.Extensions.Validation` creates at build time (recommended) |
| `DataAnnotationsRequestValidator` | ❌ | Uses reflection (`Validator.TryValidateObject`). Marked with `[RequiresUnreferencedCode]` |

```csharp
[ValidatableType]
public sealed class CreateItemInput
{
    [Required]
    [StringLength(100)]
    public string Name { get; set; } = string.Empty;
}
```

```csharp
services.AddValidation();
services.AddSingleton<IRequestValidator, ValidatableTypeRequestValidator>();
```

```xml
<PropertyGroup>
  <NoWarn>$(NoWarn);ASP0029</NoWarn>
</PropertyGroup>
```

- The package references `Microsoft.Extensions.Validation`, so its generator runs in the app. The generator intercepts the call of `AddValidation()` and adds the types marked with `[ValidatableType]` in the same project, together with the types of their properties. Call `AddValidation()` in the project that declares the body types (for example, in `ConfigureServices()` of the `ServiceResolver`).
- With .NET 10, `[ValidatableType]` is experimental and reports `ASP0029` as an error. Suppress it in the project, as above. With .NET 11, it is not experimental.
- Mark each body type with `[ValidatableType]` and make it `public`. Validating a type that the generator did not add (not marked, not `public`, declared in another project, or without any rule) throws `InvalidOperationException` (`Validatable type is not found. type=[...]`), so a missing mark is found at the first request. Set `SkipValidate = true` for a body without rules, a `string` body, and a collection body.
- The results differ from `DataAnnotationsRequestValidator` in the following points. The other results (the messages, the order, `[Display(Name)]`, `IValidatableObject`, and the properties of the base types) are the same.
  - Nested objects and the elements of collection properties are validated. The member name of a result is the path (`Child.Value`, `Items[1].Value`).
  - The attributes on the parameters of the primary constructor of a record are used. `DataAnnotationsRequestValidator` uses only the attributes on the properties (`[property: Required]`).
  - Properties with `[JsonIgnore]` are not validated.
  - With .NET 10, for an attribute on the type that does not return its own `ValidationResult`, the default message uses the display name of the last validated property, and the result has its member name. With .NET 11, the result is the same as `DataAnnotationsRequestValidator`.
- `[MaxLength]`, `[MinLength]`, and `[Length]` report IL2026 by themselves in Native AOT apps, with either validator. For strings, `[StringLength]` reports none.
- Difference from AzureFunctionsExtension: `Microsoft.Extensions.Validation` is part of the ASP.NET Core shared framework there, and the validator is registered in `Program.cs`.

### Binding Errors

By default, a binding or validation failure returns a `400` with a text message.
To return your own response (for example, RFC 9457 Problem Details), register an `IBindingErrorResultFactory` as a singleton in the `ServiceResolver` (other lifetimes are not supported).

```csharp
public sealed class BindingErrorResultFactory : IBindingErrorResultFactory
{
    public IHttpResult Create(BindingError bindingError) =>
        HttpResults.BadRequest(new ErrorResponse(bindingError.Kind.ToString(), bindingError.Name))
            .AddHeader("content-type", "application/problem+json");
}
```

```csharp
services.AddSingleton<IBindingErrorResultFactory, BindingErrorResultFactory>();
```

| `BindingError` | Description |
|:-----|:-----|
| `Kind` | `InvalidValue` (conversion failed), `MissingValue` (required value is missing), `InvalidBody` (invalid JSON), `MissingBody` (non-nullable body is null or empty), `ValidationFailed` (`IRequestValidator` failed) |
| `Source` | `Route` / `Query` / `Header` / `Body` / `Authorizer` / `Cookie` |
| `Name` | Binding key (route / query / header / authorizer / cookie name), or the body parameter name |
| `ValidationResults` | Results of `IRequestValidator` (only for `ValidationFailed`) |

- The factory is used by HTTP API / Function URL handlers in a class with `[ServiceResolver]`. Without the registration, the response is the same text `400` as before.
- In `[HttpApiAuthorizer]` handlers, a binding failure returns `AuthorizerResults.Deny()`, because an authorizer cannot return a `400`. The factory is not used (see [Authorizer](#authorizer)).
- Exceptions thrown by handlers are not passed to the factory. Handle them in a filter (for example, an outermost error filter).
- With filters, parameters are bound inside the pipeline, so a failure response (`context.Result`) also passes through the outer filters. For example, an outermost error filter can add a request ID to it or write a log.
- `BindingError`, `BindingErrorKind`, and `BindingSource` have the same names as in AzureFunctionsExtension, which does not have `BindingSource.Authorizer`, so the numeric value of `Cookie` differs (5 here, 4 there). Compare them by name, or write them as strings (for example, with `JsonStringEnumConverter`).

## Filter Pipeline

Apply classes implementing `ILambdaFilter` to a class with `[Filter<T>(Order = N)]`.
They are chained in ascending `Order`, and you can write logic before and after `await next(ctx)`.
With `[ServiceResolver]`, filters are resolved from the container for each invocation, so register them (any lifetime). Without it, they are created with their parameterless constructor (ALE0203 / ALE0204).

```csharp
public sealed class LoggingFilter : ILambdaFilter
{
    public async ValueTask InvokeAsync(LambdaInvocationContext context, LambdaFilterDelegate next)
    {
        var sw = Stopwatch.StartNew();
        await next(context);
        Console.WriteLine($"Elapsed: {sw.ElapsedMilliseconds}ms");
    }
}

public sealed class ApiKeyFilter : ILambdaFilter
{
    public ValueTask InvokeAsync(LambdaInvocationContext context, LambdaFilterDelegate next)
    {
        var req = context.GetRequestAs<APIGatewayHttpApiV2ProxyRequest>();
        if (!req.Headers.TryGetValue("x-api-key", out var key) || (key != "expected"))
        {
            context.Result = HttpResults.Unauthorized();
            return default;
        }
        return next(context);
    }
}

[Lambda]
[ServiceResolver(typeof(ServiceResolver))]
[Filter<LoggingFilter>(Order = 0)]
[Filter<ApiKeyFilter>(Order = 10)]
public partial class SecureFunctions
{
    [HttpApi(LambdaHttpMethod.Get, "/secure/items/{id}")]
    public ValueTask<HttpResult> GetItem([FromRoute] string id)
        => ValueTask.FromResult(HttpResults.Ok(id));
}
```

### Assembly-level Filters

`[Filter<T>]` can also be applied to the assembly. It applies to every `[Lambda]` class in the assembly, so a common pipeline does not need to be repeated on each class.

```csharp
[assembly: Filter<ErrorFilter>(Order = 0)]
[assembly: Filter<LoggingFilter>(Order = 10)]
```

- Assembly-level and class-level filters are chained together in ascending `Order`. With the same `Order`, the assembly-level filter is outer.
- When the same filter type is applied to both the assembly and a class, it runs twice.
- Assembly-level filters apply to every handler in the assembly, including `[Event]` and `[HttpApiAuthorizer]` handlers. A filter for HTTP API requests should check the type of `context.Request` and pass other invocations through (`[HttpApi]` and `[FunctionUrl]` handlers receive `APIGatewayHttpApiV2ProxyRequest`).

```csharp
public sealed class ApiKeyFilter : ILambdaFilter
{
    public ValueTask InvokeAsync(LambdaInvocationContext context, LambdaFilterDelegate next)
    {
        if (context.Request is not APIGatewayHttpApiV2ProxyRequest request)
        {
            return next(context);
        }

        if (!request.Headers.TryGetValue("x-api-key", out var key) || (key != "expected"))
        {
            context.Result = HttpResults.Unauthorized();
            return default;
        }

        return next(context);
    }
}
```

- An `[HttpApiAuthorizer]` handler that takes `APIGatewayHttpApiV2ProxyRequest` cannot be told apart by this check. When the filter sets an `IHttpResult` for it, the invocation fails with `InvalidCastException`. Take `APIGatewayCustomAuthorizerV2Request` in authorizers (see [Authorizer](#authorizer)).

### Cancellation

Filters (`LambdaInvocationContext.CancellationToken`) and handlers (a `CancellationToken` parameter) receive a token that is canceled at the remaining time of the invocation minus a margin (500 ms by default), so that the work can stop before the function times out.

```csharp
[HttpApi(LambdaHttpMethod.Get, "/items")]
public async ValueTask<IHttpResult> List(CancellationToken cancellationToken)
    => HttpResults.Ok(await data.ListAsync(cancellationToken));
```

```csharp
services.AddSingleton(new LambdaCancellationOptions { Margin = TimeSpan.FromSeconds(1) });
```

- The token is created only when the class has filters or the handler takes a `CancellationToken`.
- When `ILambdaContext.RemainingTime` is zero (for example, a test context), the token is never canceled.
- Difference from AzureFunctionsExtension: the token there comes from the Functions host (for example, when the client disconnects), and a time limit (`FunctionCancellationOptions.Timeout`) is added only when it is registered. Lambda does not signal those but tells the remaining time of the invocation, so the token here is based on the remaining time and works by default.

## Authorizer

```csharp
[Lambda]
[ServiceResolver(typeof(ServiceResolver))]
public partial class CrudFunctions
{
    [HttpApi(LambdaHttpMethod.Post, "/items", Authorizer = nameof(Authorize))]
    public async ValueTask<IHttpResult> CreateItem(
        [FromBody] CreateItemInput input,
        [FromAuthorizer("role")] string role)
    {
        if (role != "admin") return HttpResults.Forbid();
        var created = await data.CreateAsync(input);
        return HttpResults.Created($"/items/{created.Id}", created);
    }

    [HttpApiAuthorizer(EnableSimpleResponses = true)]
    public async ValueTask<IAuthorizerResult> Authorize(
        APIGatewayCustomAuthorizerV2Request request,
        ILambdaContext context)
    {
        if (!request.Headers.TryGetValue("authorization", out var token))
            return AuthorizerResults.Deny();
        return AuthorizerResults.Allow()
            .WithPrincipalId("user-123")
            .WithContext("role", "admin");
    }
}
```

- When using `Authorizer = nameof(Authorize)`, the target must be a `[HttpApiAuthorizer]` method in the same class.
- Take the request as `APIGatewayCustomAuthorizerV2Request`, the payload of an HTTP API Lambda authorizer. Filters can then tell the authorizer apart from HTTP handlers (see [Assembly-level Filters](#assembly-level-filters)).
- When returning the IAM policy format with `EnableSimpleResponses = false`, receiving an `APIGatewayCustomAuthorizerV2Request` automatically populates `RouteArn`.
- When a parameter fails to bind (for example, `[FromQuery] int page` with `page=x`), the handler is not called, and `AuthorizerResults.Deny()` is returned, as when the handler throws an exception.
- `[FromBody]` cannot be used, because the request of a Lambda authorizer has no body (ALE0404).

## Event Handler

Use `[Event]` for non-HTTP events (such as SQS).

```csharp
[Lambda]
[ServiceResolver(typeof(ServiceResolver))]
public partial class QueueProcessor
{
    private readonly IProcessor processor;

    public QueueProcessor(IProcessor processor)
    {
        this.processor = processor;
    }

    [Event]
    public async ValueTask Handle(SQSEvent ev, ILambdaContext context)
    {
        foreach (var record in ev.Records)
        {
            await processor.HandleAsync(record.Body);
        }
    }
}
```

## Function URL

```csharp
[Lambda]
public partial class HealthCheck
{
    [FunctionUrl]
    public IHttpResult Ping()
        => HttpResults.Ok(new HealthStatus("ok", DateTime.UtcNow));
}

public sealed record HealthStatus(string Status, DateTime Timestamp);
```

## AOT Compatibility

`JsonBodySerializer` has two constructors.

| Constructor | AOT support | Use |
|:--------------|:--------:|:-----|
| `JsonBodySerializer(JsonSerializerContext)` | ✅ | Pass a context generated by `[JsonSerializable]` (recommended) |
| `JsonBodySerializer(JsonSerializerOptions)` | ❌ | Uses reflection. Already marked with `[RequiresDynamicCode]` |

The registered `IBodySerializer` reads `[FromBody]` and writes the JSON response bodies (POCO return values, bodies passed to `HttpResults.*`, and the results of `IBindingErrorResultFactory`). For AOT, use the `JsonSerializerContext` constructor in your `ServiceResolver` and declare `[JsonSerializable(typeof(T))]` for every body type, including collection types such as `T[]` (see the ServiceResolver sample above).

- Response bodies are written by the runtime type of the value. Anonymous types cannot be written with a `JsonSerializerContext` (the handler logs the exception and returns `500`), and a derived type that is not in the context is written as its nearest base type in the context (the properties of the derived type are omitted).
- Without a `ServiceResolver`, `JsonBodySerializer.Default` (reflection) is used, so JSON bodies cannot be read or written in Native AOT. The build reports IL2026 / IL3050 in the generated code.
- For `[FromBody]` validation, register `ValidatableTypeRequestValidator` (see [Validation](#validation)). `DataAnnotationsRequestValidator` reports IL2026 where it is registered.
- Difference from AzureFunctionsExtension: Native AOT is not supported there, because the isolated worker of Azure Functions does not support it.

> HTTP handlers return `APIGatewayHttpApiV2ProxyResponse`, and authorizer handlers return `APIGatewayCustomAuthorizerV2SimpleResponse` / `APIGatewayCustomAuthorizerV2IamResponse`. These are serialized by the Lambda runtime serializer (`[LambdaSerializer]`), not by `IBodySerializer`. For AOT, make sure the Lambda serializer's `JsonSerializerContext` covers these types and the request types (see [Native AOT Entry Point](#native-aot-entry-point)).

## Native AOT Entry Point

A Native AOT function runs on the custom runtime (`provided.al2023`) as an executable named `bootstrap`, so the program needs a `Main` that starts the Lambda runtime client.
Add `[assembly: LambdaEntryPoint]`, and the Source Generator generates `Main` for all handlers in the assembly.

```csharp
[assembly: LambdaEntryPoint]
[assembly: LambdaSerializer(typeof(SourceGeneratorLambdaJsonSerializer<LambdaJsonContext>))]

[JsonSerializable(typeof(APIGatewayHttpApiV2ProxyRequest))]
[JsonSerializable(typeof(APIGatewayHttpApiV2ProxyResponse))]
internal sealed partial class LambdaJsonContext : JsonSerializerContext;
```

```xml
<PropertyGroup>
  <OutputType>Exe</OutputType>
  <PublishAot>true</PublishAot>
  <InvariantGlobalization>true</InvariantGlobalization>
</PropertyGroup>

<ItemGroup>
  <PackageReference Include="Amazon.Lambda.RuntimeSupport" Version="x.x.x" />
</ItemGroup>
```

- `Main` selects the handler by the `_HANDLER` environment variable, which holds the handler setting of the function. The name is the same as the one for the managed runtime (`{Assembly}::{Namespace}.{ClassName}::{Method}_Handler`), so the infrastructure definition does not need another name for Native AOT.
- If `_HANDLER` matches no handler, `Main` fails at startup with `InvalidOperationException` (`Handler is not found. handler=[...]`). It reports the exception to the Lambda Runtime API as an initialization error before exiting, in the same way as the managed runtime reports a handler that it cannot find, so the error type and message are returned to the caller. Without the Runtime API (`AWS_LAMBDA_RUNTIME_API` is not set, for example when it runs locally), it just throws the exception.
- The Lambda runtime serializer is created from the assembly-level `[LambdaSerializer]`. Its `JsonSerializerContext` must cover the request and response types of every handler (for example, `APIGatewayHttpApiV2ProxyRequest` / `APIGatewayHttpApiV2ProxyResponse`). Request and response bodies are read and written by `IBodySerializer` (see [AOT Compatibility](#aot-compatibility)), so the body types do not need to be in this context.
- Do not declare another `Main` or top-level statements in the project. With top-level statements, the compiler ignores the generated `Main` with only warning CS7022, so they are reported as ALE0604.
- With `PublishAot`, set `OutputType` to `Exe`. Otherwise Native AOT produces a native library instead of the `bootstrap` executable, which is reported as ALE0605 (the package passes `PublishAot` to the Source Generator).
- `provided.al2023` does not include ICU (`libicu`), so set `InvariantGlobalization` to `true` (or include ICU in the deployment package). Without it, the Lambda runtime client fails at startup with `Couldn't find a valid ICU package installed on the system` before any handler runs, and the runtime exits (`Runtime.ExitError`).
- Publish on Amazon Linux 2023 with the runtime identifier of the function's architecture (`linux-x64` or `linux-arm64`), and put the executable at the root of the deployment package as `bootstrap`. Rename the file, not the assembly: the handler names contain the assembly name, so `<AssemblyName>bootstrap</AssemblyName>` changes them to `bootstrap::...`.

### Local Testing

The `public.ecr.aws/lambda/provided:al2023` image (`-x86_64` / `-arm64`) includes the Runtime Interface Emulator. It runs `/var/task/bootstrap` with the handler name given as the command, which is passed in `_HANDLER`.

```bash
docker run -d --name fn -p 9000:8080 \
  -v "$PWD/publish/MyApp":/var/task/bootstrap:ro \
  public.ecr.aws/lambda/provided:al2023-x86_64 \
  "MyApp::MyApp.CrudFunctions::GetItem_Handler"
curl -X POST http://127.0.0.1:9000/2015-03-31/functions/function/invocations -d @event.json
docker logs fn
```

- The emulator starts the executable on the first invocation and logs the initialization time as `INIT REPORT(durationMs: ...)`.

## Scope / Non-goals

This library only generates wrapper code (Source Generator output). The following are intentionally out of scope.

- **API Gateway HTTP API (V2) only** — REST API (V1) / `[RestApi]` / `[RestApiAuthorizer]`, and the HTTP API V1 payload are not supported.
- **No config file generation** — It does not generate or sync `serverless.template` / CloudFormation / SAM. `[FunctionUrl]` is a marker attribute only (auth/CORS settings such as `AuthType` are configured on the SAM / CDK side), and `Authorizer = nameof(...)` is used only for diagnostics, not for emitting infrastructure definitions.
- **No method-level infrastructure settings** — Settings such as `Timeout` / `MemorySize` / `Role` / `Policies` / `PackageType` (equivalent to `[LambdaFunction]`) should be configured on the SAM / CDK side.
