namespace AmazonLambdaExtension.AotTests;

using System.Text;

using Amazon.Lambda.APIGatewayEvents;
using Amazon.Lambda.Core;
using Amazon.Lambda.Serialization.SystemTextJson;
using Amazon.Lambda.SQSEvents;
using Amazon.Lambda.TestUtilities;

using AmazonLambdaExtension.Generated;

internal static class Program
{
    private static readonly SourceGeneratorLambdaJsonSerializer<LambdaJsonContext> Serializer = new();

    public static async Task Main()
    {
        Console.WriteLine("AmazonLambdaExtension AOT smoke tests starting...");

        await TestBindingAsync().ConfigureAwait(false);
        await TestBodyAsync().ConfigureAwait(false);
        await TestAuthorizerAsync().ConfigureAwait(false);
        await TestEventAsync().ConfigureAwait(false);
        await TestEntryPointAsync().ConfigureAwait(false);

        Console.WriteLine("All AOT smoke tests passed.");
    }

    private static async Task TestBindingAsync()
    {
        const string json =
            """
            {
              "pathParameters": { "id": "0f8fad5b-d9cb-469f-a165-70867728950e" },
              "queryStringParameters": { "mode": "Advanced", "values": "1,3" },
              "headers": { "x-tenant": "t1" },
              "cookies": [ "theme=dark" ],
              "requestContext": { "authorizer": { "jwt": { "claims": { "name": "user1" } } } }
            }
            """;

        var response = await InvokeAsync(ItemFunction.Get_Handler, json).ConfigureAwait(false);
        Assert(response.StatusCode == 200, $"Binding status: {response.StatusCode} {response.Body}");
        Assert(response.Body == "0f8fad5b-d9cb-469f-a165-70867728950e:Advanced:2:t1:dark:user1:1:1", $"Binding body: {response.Body}");
        Assert(response.Headers["x-filter"] == "1", "Binding filter");

        var missing = await InvokeAsync(ItemFunction.Get_Handler, "{}").ConfigureAwait(false);
        Assert((missing.StatusCode == 400) && (missing.Body == "Missing parameter: id"), $"Binding missing: {missing.StatusCode} {missing.Body}");
        Console.WriteLine("  [OK] Binding");
    }

    private static async Task TestBodyAsync()
    {
        var response = await InvokeAsync(ItemFunction.Create_Handler, CreateBodyRequest("""{"id":1,"name":"abc"}""")).ConfigureAwait(false);
        Assert((response.StatusCode == 200) && (response.Body == """{"id":2,"name":"abc-admin"}"""), $"Body: {response.StatusCode} {response.Body}");

        var invalid = await InvokeAsync(ItemFunction.Create_Handler, CreateBodyRequest("""{"id":0,"name":"abc"}""")).ConfigureAwait(false);
        Assert(invalid.StatusCode == 400, $"Body validation: {invalid.StatusCode} {invalid.Body}");
        Console.WriteLine("  [OK] Body");
    }

    private static async Task TestAuthorizerAsync()
    {
        foreach (var token in new[] { "ok", "ng" })
        {
            var request = Deserialize<APIGatewayCustomAuthorizerV2Request>($$"""{ "headers": { "authorization": "{{token}}" } }""");
            var response = await ItemFunction.Authorize_Handler(request, new TestLambdaContext()).ConfigureAwait(false);
            Assert(response.IsAuthorized == (token == "ok"), $"Authorizer: {token} {response.IsAuthorized}");
            Assert(Serialize(response).Contains("isAuthorized", StringComparison.Ordinal), "Authorizer response");
        }

        Console.WriteLine("  [OK] Authorizer");
    }

    private static async Task TestEventAsync()
    {
        var logger = new TestLambdaLogger();
        var ev = Deserialize<SQSEvent>("""{ "Records": [ { "messageId": "1", "body": "a" }, { "messageId": "2", "body": "b" } ] }""");
        await QueueFunction.Handle_Handler(ev, new TestLambdaContext { Logger = logger }).ConfigureAwait(false);
        Assert(logger.Buffer.ToString().Contains("records=2", StringComparison.Ordinal), $"Event: {logger.Buffer}");
        Console.WriteLine("  [OK] Event");
    }

    private static async Task TestEntryPointAsync()
    {
        var message = string.Empty;
        try
        {
            await LambdaEntryPoint.Main().ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            message = ex.Message;
        }

        Assert(message == "Handler is not found. handler=[]", $"EntryPoint: {message}");
        Console.WriteLine("  [OK] EntryPoint");
    }

    private static string CreateBodyRequest(string body) =>
        $$"""
        {
          "body": "{{Convert.ToBase64String(Encoding.UTF8.GetBytes(body))}}",
          "isBase64Encoded": true,
          "requestContext": { "authorizer": { "lambda": { "role": "admin" } } }
        }
        """;

    private static async Task<APIGatewayHttpApiV2ProxyResponse> InvokeAsync(Func<APIGatewayHttpApiV2ProxyRequest, ILambdaContext, Task<APIGatewayHttpApiV2ProxyResponse>> handler, string json)
    {
        var response = await handler(Deserialize<APIGatewayHttpApiV2ProxyRequest>(json), new TestLambdaContext()).ConfigureAwait(false);
        Assert(Serialize(response).Contains($"\"statusCode\":{response.StatusCode}", StringComparison.Ordinal), "Response");
        return response;
    }

    private static T Deserialize<T>(string json)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        return Serializer.Deserialize<T>(stream);
    }

    private static string Serialize<T>(T value)
    {
        using var stream = new MemoryStream();
        Serializer.Serialize(value, stream);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            Console.Error.WriteLine($"FAIL: {message}");
            Environment.Exit(1);
        }
    }
}
