namespace AmazonLambdaExtension.Generator.Models;

using SourceGenerateHelper;

internal sealed record EntryPointModel(
    string AssemblyName,
    string SerializerType);

// NotExecutable は PublishAot のときだけ診断にする
// NotExecutable is reported only with PublishAot
internal sealed record EntryPointCandidate(
    Result<EntryPointModel> Result,
    DiagnosticInfo? NotExecutable);
