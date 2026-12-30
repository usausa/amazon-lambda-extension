namespace AmazonLambdaExtension.Binders;

using System.Text;

using Amazon.Lambda.APIGatewayEvents;

public static class RequestBodyReader
{
    public static string? GetBody(APIGatewayHttpApiV2ProxyRequest request) =>
        request.IsBase64Encoded && !String.IsNullOrEmpty(request.Body)
            ? Encoding.UTF8.GetString(Convert.FromBase64String(request.Body))
            : request.Body;
}
