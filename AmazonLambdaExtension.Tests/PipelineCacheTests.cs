namespace AmazonLambdaExtension;

using SourceGenerateHelper.Testing;

public sealed class PipelineCacheTests
{
    private const string Source =
        """
        namespace Test;

        using AmazonLambdaExtension.Annotations;

        public sealed class MyEvent { }

        [Lambda]
        public sealed partial class Function
        {
            [Event]
            public void Handle(MyEvent ev)
            {
            }
        }
        """;

    private const string EntryPointSource =
        """
        using AmazonLambdaExtension.Annotations;

        [assembly: LambdaEntryPoint]
        [assembly: Amazon.Lambda.Core.LambdaSerializer(typeof(Amazon.Lambda.Serialization.SystemTextJson.DefaultLambdaJsonSerializer))]

        namespace Test;

        [Lambda]
        public sealed partial class Function
        {
            [Event]
            public void Handle(string ev)
            {
            }
        }
        """;

    private const string UnrelatedSource =
        """
        namespace Other;

        internal sealed class Unrelated;
        """;

    private const string AddedTargetSource =
        """
        namespace Test;

        using AmazonLambdaExtension.Annotations;

        [Lambda]
        public sealed partial class AddedFunction
        {
            [Event]
            public void Handle(MyEvent ev)
            {
            }
        }
        """;

    // ------------------------------------------------------------
    // Cache
    // ------------------------------------------------------------

    [Fact]
    public void UnrelatedEditKeepsModelCached()
    {
        // Arrange & Act
        var result = CompilationHelper.RunIncremental(Source, UnrelatedSource);

        // Assert
        Assert.Equal(result.FirstGeneratedText, result.SecondGeneratedText);
        Assert.NotEmpty(result.OutputReasons);
        Assert.DoesNotContain(result.OutputReasons, static x => x.IsChanged());
    }

    [Fact]
    public void UnrelatedEditKeepsEntryPointCached()
    {
        // Arrange & Act
        var result = CompilationHelper.RunEntryPointIncremental(EntryPointSource, UnrelatedSource);

        // Assert
        Assert.Contains("LambdaBootstrapBuilder", result.FirstGeneratedText, StringComparison.Ordinal);
        Assert.Equal(result.FirstGeneratedText, result.SecondGeneratedText);
        Assert.DoesNotContain(result.OutputReasons, static x => x.IsChanged());
    }

    [Fact]
    public void TargetEditRebuildsModel()
    {
        // Arrange & Act
        var result = CompilationHelper.RunIncremental(Source, AddedTargetSource);

        // Assert
        Assert.Contains(result.OutputReasons, static x => x.IsChanged());
    }
}
