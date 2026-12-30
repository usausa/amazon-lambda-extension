namespace AmazonLambdaExtension;

using System.Reflection;

using Amazon.Lambda.APIGatewayEvents;

public sealed class RequestBindingTests
{
    private const string Head =
        """
        namespace Test;

        using System;
        using System.Threading.Tasks;
        using AmazonLambdaExtension.Annotations;
        using AmazonLambdaExtension.APIGateway;
        using AmazonLambdaExtension.Binders;
        using AmazonLambdaExtension.Filters;
        using AmazonLambdaExtension.Serialization;
        using AmazonLambdaExtension.Validation;
        using Microsoft.Extensions.DependencyInjection;

        public enum Tier
        {
            Free,
            Paid
        }

        public sealed class Item
        {
            public string? Name { get; set; }
        }

        public sealed class PassFilter : ILambdaFilter
        {
            public ValueTask InvokeAsync(LambdaInvocationContext context, LambdaFilterDelegate next) => next(context);
        }

        public sealed class ErrorFactory : IBindingErrorResultFactory
        {
            public IHttpResult Create(BindingError bindingError) =>
                HttpResults.NewResult((System.Net.HttpStatusCode)422, $"{bindingError.Kind}:{bindingError.Source}:{bindingError.Name}");
        }

        public static class Resolver
        {
            public static IServiceCollection ConfigureServices() =>
                new ServiceCollection()
                    .AddSingleton<IBodySerializer>(JsonBodySerializer.Default)
                    .AddSingleton<IRequestValidator, DataAnnotationsRequestValidator>()
                    .AddSingleton<IBindingErrorResultFactory, ErrorFactory>()
                    .AddSingleton<PassFilter>();
        }

        """;

    private const string Handlers =
        """
        public sealed partial class Function
        {
            [HttpApi(LambdaHttpMethod.Get, "/header")]
            public string Header([FromHeader("X-Api-Key")] string key, [FromHeader] int pageSize, [FromHeader("X-Ids")] int[] ids) => $"{key}:{pageSize}:{ids.Length}";

            [HttpApi(LambdaHttpMethod.Post, "/body")]
            public string? Body([FromBody] Item item) => item.Name;

            [HttpApi(LambdaHttpMethod.Post, "/body-nullable")]
            public string? BodyNullable([FromBody] Item? item) => item is null ? "none" : item.Name;

            [HttpApi(LambdaHttpMethod.Get, "/authorizer")]
            public string Authorizer([FromAuthorizer("level")] int level = 1, [FromAuthorizer("role")] string role = "guest", [FromAuthorizer("tier")] Tier tier = Tier.Paid, [FromAuthorizer("limit")] int? limit = 5) => $"{level}:{role}:{tier}:{limit}";

            [HttpApi(LambdaHttpMethod.Get, "/route/{id}")]
            public string Route([FromRoute] string id) => id;

            [HttpApi(LambdaHttpMethod.Get, "/query")]
            public string Query([FromQuery] int page) => $"{page}";

            [HttpApi(LambdaHttpMethod.Get, "/query-string")]
            public string QueryString([FromQuery] string q) => q;

            [HttpApi(LambdaHttpMethod.Get, "/query-header")]
            public string QueryHeader([FromHeader("X-Name")] string name) => name;

            [HttpApi(LambdaHttpMethod.Get, "/cookie")]
            public string Cookie([FromCookie("theme")] int theme) => $"{theme}";

            [HttpApi(LambdaHttpMethod.Get, "/role")]
            public string Role([FromAuthorizer("role")] string role) => role;

            [HttpApi(LambdaHttpMethod.Get, "/optional")]
            public string Optional([FromQuery] int? page, [FromQuery] string? q, [FromQuery] int[] ids, [FromQuery] int size = 10, [FromCookie("theme")] string? theme = null) => $"{page}:{q}:{ids.Length}:{size}:{theme}";
        }
        """;

    private static Assembly Load(string attributes) =>
        CompilationHelper.LoadAssembly(Head + "[Lambda]" + attributes + Handlers);

    [Theory]
    [InlineData("")]
    [InlineData("[Filter<PassFilter>]")]
    public async Task HeaderNameIsLookedUpInLowerCase(string attributes)
    {
        var response = await CompilationHelper.InvokeAsync(Load(attributes), "Header_Handler", new APIGatewayHttpApiV2ProxyRequest
        {
            Headers = new Dictionary<string, string> { ["x-api-key"] = "abc", ["pagesize"] = "3", ["x-ids"] = "1,2" }
        });

        Assert.Equal(200, response.StatusCode);
        Assert.Equal("abc:3:2", response.Body);
    }

    [Theory]
    [InlineData("")]
    [InlineData("[Filter<PassFilter>]")]
    public async Task Base64BodyIsDecoded(string attributes)
    {
        var response = await CompilationHelper.InvokeAsync(Load(attributes), "Body_Handler", new APIGatewayHttpApiV2ProxyRequest
        {
            Body = Convert.ToBase64String("""{"name":"日本語"}"""u8),
            IsBase64Encoded = true
        });

        Assert.Equal(200, response.StatusCode);
        Assert.Equal("日本語", response.Body);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("", true)]
    [InlineData("null", false)]
    public async Task EmptyBodyIsMissingBody(string? body, bool isBase64Encoded)
    {
        var request = new APIGatewayHttpApiV2ProxyRequest { Body = body, IsBase64Encoded = isBase64Encoded };
        var assembly = Load(string.Empty);

        var required = await CompilationHelper.InvokeAsync(assembly, "Body_Handler", request);
        var nullable = await CompilationHelper.InvokeAsync(assembly, "BodyNullable_Handler", request);
        var factory = await CompilationHelper.InvokeAsync(Load("[ServiceResolver(typeof(Resolver))]"), "Body_Handler", request);

        Assert.Equal(400, required.StatusCode);
        Assert.Equal("Request body is required.", required.Body);
        Assert.Equal(200, nullable.StatusCode);
        Assert.Equal("none", nullable.Body);
        Assert.Equal("MissingBody:Body:item", factory.Body);
    }

    [Theory]
    [InlineData("Number", "5", 200, "5")]
    [InlineData("Number", "0", 200, "0")]
    [InlineData("Number", "", 400, "Request body is required.")]
    [InlineData("Number", null, 400, "Request body is required.")]
    [InlineData("Number", "null", 400, "Invalid request body.")]
    [InlineData("NumberUnchecked", "5", 200, "5")]
    [InlineData("NumberUnchecked", "", 400, "Request body is required.")]
    [InlineData("NumberNullable", "5", 200, "5")]
    [InlineData("NumberNullable", "", 200, "none")]
    [InlineData("Point", """{"x":5}""", 200, "5")]
    [InlineData("Point", """{"x":0}""", 400, "Validation failed: value: The field X must be between 1 and 10.")]
    [InlineData("Point", "", 400, "Request body is required.")]
    public async Task ValueTypeBodyIsBound(string method, string? body, int statusCode, string expected)
    {
        foreach (var filter in new[] { string.Empty, "[Filter<PassFilter>]" })
        {
            var assembly = CompilationHelper.LoadAssembly(Head + $$"""
                public struct Point
                {
                    [System.ComponentModel.DataAnnotations.Range(1, 10)]
                    public int X { get; set; }
                }

                [Lambda]
                {{filter}}
                public sealed partial class Function
                {
                    [HttpApi(LambdaHttpMethod.Post, "/number")]
                    public string Number([FromBody] int value) => $"{value}";

                    [HttpApi(LambdaHttpMethod.Post, "/number-unchecked")]
                    public string NumberUnchecked([FromBody(SkipValidate = true)] int value) => $"{value}";

                    [HttpApi(LambdaHttpMethod.Post, "/number-nullable")]
                    public string NumberNullable([FromBody] int? value) => value is null ? "none" : $"{value}";

                    [HttpApi(LambdaHttpMethod.Post, "/point")]
                    public string Point([FromBody] Point value) => $"{value.X}";
                }
                """);

            var response = await CompilationHelper.InvokeAsync(assembly, method + "_Handler", new APIGatewayHttpApiV2ProxyRequest { Body = body });

            Assert.Equal(statusCode, response.StatusCode);
            Assert.Equal(expected, response.Body);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("[Filter<PassFilter>]")]
    public async Task AuthorizerUsesDefaultValuesWhenMissing(string attributes)
    {
        var assembly = Load(attributes);

        var missing = await CompilationHelper.InvokeAsync(assembly, "Authorizer_Handler", new APIGatewayHttpApiV2ProxyRequest());
        var present = await CompilationHelper.InvokeAsync(assembly, "Authorizer_Handler", AuthorizerRequest(new Dictionary<string, object?> { ["level"] = 7, ["role"] = "admin", ["tier"] = "Free", ["limit"] = 9 }));
        var invalid = await CompilationHelper.InvokeAsync(assembly, "Authorizer_Handler", AuthorizerRequest(new Dictionary<string, object?> { ["limit"] = "x" }));

        Assert.Equal("1:guest:Paid:5", missing.Body);
        Assert.Equal("7:admin:Free:9", present.Body);
        Assert.Equal(400, invalid.StatusCode);
        Assert.Equal("Invalid parameter: limit", invalid.Body);
    }

    [Theory]
    [InlineData("Route_Handler", "id", "Route")]
    [InlineData("Query_Handler", "page", "Query")]
    [InlineData("QueryString_Handler", "q", "Query")]
    [InlineData("QueryHeader_Handler", "X-Name", "Header")]
    [InlineData("Cookie_Handler", "theme", "Cookie")]
    [InlineData("Role_Handler", "role", "Authorizer")]
    public async Task MissingRequiredValueReturnsBadRequest(string handler, string name, string source)
    {
        foreach (var filter in new[] { string.Empty, "[Filter<PassFilter>]" })
        {
            var text = await CompilationHelper.InvokeAsync(Load(filter), handler, new APIGatewayHttpApiV2ProxyRequest());
            var factory = await CompilationHelper.InvokeAsync(Load(filter + "[ServiceResolver(typeof(Resolver))]"), handler, new APIGatewayHttpApiV2ProxyRequest());

            Assert.Equal(400, text.StatusCode);
            Assert.Equal("Missing parameter: " + name, text.Body);
            Assert.Equal(422, factory.StatusCode);
            Assert.Equal($"MissingValue:{source}:{name}", factory.Body);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("[Filter<PassFilter>]")]
    public async Task MissingOptionalValuesAreAccepted(string attributes)
    {
        var response = await CompilationHelper.InvokeAsync(Load(attributes), "Optional_Handler", new APIGatewayHttpApiV2ProxyRequest());

        Assert.Equal(200, response.StatusCode);
        Assert.Equal("::0:10:", response.Body);
    }

    [Theory]
    [InlineData("")]
    [InlineData("[Filter<PassFilter>]")]
    public async Task EmptyStringIsNotMissing(string attributes)
    {
        var response = await CompilationHelper.InvokeAsync(Load(attributes), "QueryString_Handler", new APIGatewayHttpApiV2ProxyRequest
        {
            QueryStringParameters = new Dictionary<string, string> { ["q"] = string.Empty }
        });

        Assert.Equal(200, response.StatusCode);
    }

    private static APIGatewayHttpApiV2ProxyRequest AuthorizerRequest(Dictionary<string, object?> values) =>
        new()
        {
            RequestContext = new APIGatewayHttpApiV2ProxyRequest.ProxyRequestContext
            {
                Authorizer = new APIGatewayHttpApiV2ProxyRequest.AuthorizerDescription { Lambda = values }
            }
        };
}
