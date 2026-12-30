using Amazon.Lambda.Core;
using Amazon.Lambda.Serialization.SystemTextJson;

using AmazonLambdaExtension.Annotations;
using AmazonLambdaExtension.AotTests;

[assembly: LambdaEntryPoint]
[assembly: LambdaSerializer(typeof(SourceGeneratorLambdaJsonSerializer<LambdaJsonContext>))]
