namespace AmazonLambdaExtension.AotTests;

using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

using Amazon.Lambda.APIGatewayEvents;
using Amazon.Lambda.SQSEvents;

using Microsoft.Extensions.Validation;

internal enum Mode
{
    Basic,
    Advanced
}

[ValidatableType]
public sealed class Item
{
    [Range(1, 100)]
    public int Id { get; set; }

    [Required]
    public string Name { get; set; } = string.Empty;
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Item))]
internal sealed partial class BodyJsonContext : JsonSerializerContext;

[JsonSerializable(typeof(APIGatewayHttpApiV2ProxyRequest))]
[JsonSerializable(typeof(APIGatewayHttpApiV2ProxyResponse))]
[JsonSerializable(typeof(APIGatewayCustomAuthorizerV2Request))]
[JsonSerializable(typeof(APIGatewayCustomAuthorizerV2SimpleResponse))]
[JsonSerializable(typeof(SQSEvent))]
internal sealed partial class LambdaJsonContext : JsonSerializerContext;
