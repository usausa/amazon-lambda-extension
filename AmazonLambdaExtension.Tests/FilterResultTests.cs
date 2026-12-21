namespace AmazonLambdaExtension;

using System.Globalization;

using Amazon.Lambda.APIGatewayEvents;
using Amazon.Lambda.Core;
using Amazon.Lambda.SQSEvents;

public sealed class FilterResultTests
{
    private const string Head =
        """
        namespace Test;

        using System.Threading.Tasks;
        using Amazon.Lambda.APIGatewayEvents;
        using AmazonLambdaExtension.Annotations;
        using AmazonLambdaExtension.APIGateway;
        using AmazonLambdaExtension.Filters;

        public sealed class Item
        {
            public string? Name { get; set; }
        }

        public sealed class Broken
        {
            public string Name => throw new System.InvalidOperationException("broken");
        }

        public sealed class PassFilter : ILambdaFilter
        {
            public ValueTask InvokeAsync(LambdaInvocationContext context, LambdaFilterDelegate next) => next(context);
        }

        """;

    private static string ShortCircuit(string result) =>
        $$"""
        public sealed class ResultFilter : ILambdaFilter
        {
            public ValueTask InvokeAsync(LambdaInvocationContext context, LambdaFilterDelegate next)
            {
                context.Result = {{result}};
                return ValueTask.CompletedTask;
            }
        }

        """;

    [Theory]
    [InlineData("IHttpResult", "HttpResults.Unauthorized()", "401")]
    [InlineData("IHttpResult", "null", "500 logged")]
    [InlineData("IHttpResult", "\"text\"", "500 logged")]
    [InlineData("IHttpResult", "HttpResults.Ok(new Broken())", "500 logged")]
    [InlineData("Item", "null", "200")]
    [InlineData("Item", "\"text\"", "200 text")]
    [InlineData("Item", "new Broken()", "500 logged")]
    [InlineData("APIGatewayHttpApiV2ProxyResponse", "null", "500 logged")]
    [InlineData("APIGatewayHttpApiV2ProxyResponse", "\"text\"", "500 logged")]
    [InlineData("void", "null", "200")]
    [InlineData("void", "new Item { Name = \"a\" }", "200")]
    public async Task HttpHandlerConvertsShortCircuitResult(string returnType, string result, string expected)
    {
        var source = Head + ShortCircuit(result) + $$"""
            [Lambda]
            [Filter<ResultFilter>]
            public sealed partial class Function
            {
                [HttpApi(LambdaHttpMethod.Get, "/a")]
                public {{returnType}} Get() => throw new System.NotSupportedException();
            }
            """;

        Assert.Equal(expected, await RunAsync(source, "Get_Handler", new APIGatewayHttpApiV2ProxyRequest()));
    }

    [Theory]
    [InlineData("", "IHttpResult", "HttpResults.Ok(new Broken())", "500 logged")]
    [InlineData("[Filter<PassFilter>]", "IHttpResult", "HttpResults.Ok(new Broken())", "500 logged")]
    [InlineData("", "Broken", "new()", "500 logged")]
    [InlineData("[Filter<PassFilter>]", "Broken", "new()", "500 logged")]
    [InlineData("", "IHttpResult?", "null", "500 logged")]
    [InlineData("[Filter<PassFilter>]", "IHttpResult?", "null", "500 logged")]
    [InlineData("", "APIGatewayHttpApiV2ProxyResponse?", "null", "500 logged")]
    [InlineData("[Filter<PassFilter>]", "APIGatewayHttpApiV2ProxyResponse?", "null", "500 logged")]
    [InlineData("", "Item?", "null", "200")]
    [InlineData("[Filter<PassFilter>]", "Item?", "null", "200")]
    public async Task HttpHandlerConvertsOwnResultWithAndWithoutFilter(string filter, string returnType, string result, string expected)
    {
        var source = Head + $$"""
            [Lambda]
            {{filter}}
            public sealed partial class Function
            {
                [HttpApi(LambdaHttpMethod.Get, "/a")]
                public {{returnType}} Get() => {{result}};
            }
            """;

        Assert.Equal(expected, await RunAsync(source, "Get_Handler", new APIGatewayHttpApiV2ProxyRequest()));
    }

    [Theory]
    [InlineData("Simple_Handler", "AuthorizerResults.Allow()", "Allow")]
    [InlineData("Simple_Handler", "null", "Deny logged")]
    [InlineData("Simple_Handler", "HttpResults.Unauthorized()", "Deny logged")]
    [InlineData("Iam_Handler", "AuthorizerResults.Allow()", "Allow")]
    [InlineData("Iam_Handler", "null", "Deny logged")]
    [InlineData("Iam_Handler", "HttpResults.Unauthorized()", "Deny logged")]
    public async Task AuthorizerConvertsShortCircuitResult(string handler, string result, string expected)
    {
        var source = Head + ShortCircuit(result) + """
            [Lambda]
            [Filter<ResultFilter>]
            public sealed partial class Function
            {
                [HttpApiAuthorizer]
                public IAuthorizerResult Simple(APIGatewayCustomAuthorizerV2Request request) => throw new System.NotSupportedException();

                [HttpApiAuthorizer(EnableSimpleResponses = false)]
                public IAuthorizerResult Iam(APIGatewayCustomAuthorizerV2Request request) => throw new System.NotSupportedException();
            }
            """;

        Assert.Equal(expected, await RunAsync(source, handler, new APIGatewayCustomAuthorizerV2Request()));
    }

    [Theory]
    [InlineData("")]
    [InlineData("[Filter<PassFilter>]")]
    public async Task AuthorizerDeniesNullResultWithAndWithoutFilter(string filter)
    {
        var source = Head + $$"""
            [Lambda]
            {{filter}}
            public sealed partial class Function
            {
                [HttpApiAuthorizer]
                public IAuthorizerResult? Simple(APIGatewayCustomAuthorizerV2Request request) => null;
            }
            """;

        Assert.Equal("Deny logged", await RunAsync(source, "Simple_Handler", new APIGatewayCustomAuthorizerV2Request()));
    }

    [Theory]
    [InlineData("int", "1", "1")]
    [InlineData("int", "null", "throws NullReferenceException logged")]
    [InlineData("int", "\"text\"", "throws InvalidCastException logged")]
    [InlineData("string?", "null", "null")]
    [InlineData("string", "1", "throws InvalidCastException logged")]
    public async Task EventHandlerReturnsShortCircuitResult(string resultType, string result, string expected)
    {
        var source = Head + ShortCircuit(result) + $$"""
            [Lambda]
            [Filter<ResultFilter>]
            public sealed partial class Function
            {
                [Event]
                public {{resultType}} Handle(Amazon.Lambda.SQSEvents.SQSEvent ev) => throw new System.NotSupportedException();
            }
            """;

        Assert.Equal(expected, await RunAsync(source, "Handle_Handler", new SQSEvent()));
    }

    private static async Task<string> RunAsync(string source, string handler, object request)
    {
        var assembly = CompilationHelper.LoadAssembly(source);
        var method = assembly.GetType("Test.Function", throwOnError: true)!.GetMethod(handler)!;
        var logger = new RecordingLogger();
        var task = (Task)method.Invoke(null, [request, new RecordingContext(logger)])!;

        var exception = await Record.ExceptionAsync(() => task).ConfigureAwait(false);
        var outcome = exception is not null
            ? "throws " + exception.GetType().Name
            : Describe(task.GetType().GetProperty("Result")!.GetValue(task));
        return logger.Lines.Count > 0 ? outcome + " logged" : outcome;
    }

    private static string Describe(object? value) =>
        value switch
        {
            null => "null",
            APIGatewayHttpApiV2ProxyResponse response => response.Body is null
                ? response.StatusCode.ToString(CultureInfo.InvariantCulture)
                : response.StatusCode.ToString(CultureInfo.InvariantCulture) + " " + response.Body,
            APIGatewayCustomAuthorizerV2SimpleResponse response => response.IsAuthorized ? "Allow" : "Deny",
            APIGatewayCustomAuthorizerV2IamResponse response => response.PolicyDocument.Statement[0].Effect,
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty
        };

    private sealed class RecordingLogger : ILambdaLogger
    {
        public List<string> Lines { get; } = [];

        public void Log(string message) => Lines.Add(message);

        public void LogLine(string message) => Lines.Add(message);
    }

    private sealed class RecordingContext : ILambdaContext
    {
        public RecordingContext(RecordingLogger logger)
        {
            Logger = logger;
        }

        public string AwsRequestId => "request";

        public IClientContext ClientContext => null!;

        public string FunctionName => "function";

        public string FunctionVersion => "1";

        public ICognitoIdentity Identity => null!;

        public string InvokedFunctionArn => "arn";

        public ILambdaLogger Logger { get; }

        public string LogGroupName => "group";

        public string LogStreamName => "stream";

        public int MemoryLimitInMB => 128;

        public TimeSpan RemainingTime => TimeSpan.FromMinutes(1);
    }
}
