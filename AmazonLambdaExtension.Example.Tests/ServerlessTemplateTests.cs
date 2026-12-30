namespace AmazonLambdaExtension.Example.Tests;

using System.Text.Json;

public class ServerlessTemplateTests
{
    [Fact]
    public void TemplateHandlersMatchGeneratedHandlers()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "serverless.template")));
        var actual = document.RootElement.GetProperty("Resources").EnumerateObject()
            .Where(static x => x.Value.GetProperty("Type").GetString() == "AWS::Serverless::Function")
            .Select(static x => x.Value.GetProperty("Properties").GetProperty("Handler").GetString());

        var assembly = typeof(CrudFunction).Assembly;
        var expected = assembly.GetTypes()
            .SelectMany(static x => x.GetMethods())
            .Where(static x => x.IsStatic && x.Name.EndsWith("_Handler", StringComparison.Ordinal))
            .Select(x => $"{assembly.GetName().Name}::{x.DeclaringType!.FullName}::{x.Name}");

        Assert.Equal(expected.Order(StringComparer.Ordinal), actual.Order(StringComparer.Ordinal));
    }
}
