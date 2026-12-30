namespace AmazonLambdaExtension.AotTests;

using System.Security.Claims;

using Amazon.Lambda.Core;
using Amazon.Lambda.SQSEvents;

using AmazonLambdaExtension.Annotations;
using AmazonLambdaExtension.APIGateway;
using AmazonLambdaExtension.Filters;
using AmazonLambdaExtension.Serialization;
using AmazonLambdaExtension.Validation;

using Microsoft.Extensions.DependencyInjection;

public sealed class Counter
{
    public int Value { get; set; }
}

public sealed class HeaderFilter : ILambdaFilter
{
    public async ValueTask InvokeAsync(LambdaInvocationContext context, LambdaFilterDelegate next)
    {
        await next(context).ConfigureAwait(false);
        if (context.Result is HttpResult result)
        {
            result.AddHeader("x-filter", "1");
        }
    }
}

internal static class ServiceResolver
{
    public static IServiceCollection ConfigureServices()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IBodySerializer>(new JsonBodySerializer(BodyJsonContext.Default));
        services.AddValidation();
        services.AddSingleton<IRequestValidator, ValidatableTypeRequestValidator>();
        services.AddSingleton<Counter>();
        services.AddSingleton<HeaderFilter>();
        return services;
    }
}

[Lambda]
[ServiceResolver(typeof(ServiceResolver))]
[Filter<HeaderFilter>]
internal sealed partial class ItemFunction
{
    private readonly Counter counter;

    public ItemFunction(Counter counter)
    {
        this.counter = counter;
    }

    [HttpApi(LambdaHttpMethod.Get, "/items/{id}")]
    public IHttpResult Get(
        [FromRoute] Guid id,
        [FromQuery] Mode mode,
        [FromQuery] int?[] values,
        [FromHeader("X-Tenant")] string tenant,
        [FromCookie("theme")] string? theme,
        ClaimsPrincipal user,
        [FromQuery] int page = 1) => HttpResults.Ok($"{id}:{mode}:{values.Length}:{tenant}:{theme}:{user.Identity?.Name}:{page}:{++counter.Value}");

    [HttpApi(LambdaHttpMethod.Post, "/items", Authorizer = nameof(Authorize))]
    public Item Create([FromBody] Item item, [FromAuthorizer("role")] string role) => new() { Id = item.Id + 1, Name = $"{item.Name}-{role}" };

    [HttpApiAuthorizer(EnableSimpleResponses = true)]
    public IAuthorizerResult Authorize([FromHeader("authorization")] string token)
    {
        counter.Value++;
        return token == "ok" ? AuthorizerResults.Allow().WithContext("role", "admin") : AuthorizerResults.Deny();
    }
}

[Lambda]
[ServiceResolver(typeof(ServiceResolver))]
internal sealed partial class QueueFunction
{
    private readonly Counter counter;

    public QueueFunction(Counter counter)
    {
        this.counter = counter;
    }

    [Event]
    public void Handle(SQSEvent ev, ILambdaContext context)
    {
        counter.Value += ev.Records.Count;
        context.Logger.LogLine($"records={counter.Value}");
    }
}
