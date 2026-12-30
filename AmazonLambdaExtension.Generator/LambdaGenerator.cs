namespace AmazonLambdaExtension.Generator;

using System.Collections.Immutable;

using AmazonLambdaExtension.Generator.Models;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

using SourceGenerateHelper;

[Generator]
public sealed class LambdaGenerator : IIncrementalGenerator
{
    private const string LambdaAttributeFullName = "AmazonLambdaExtension.Annotations.LambdaAttribute";
    private const string LambdaEntryPointAttributeFullName = "AmazonLambdaExtension.Annotations.LambdaEntryPointAttribute";

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var provider = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                LambdaAttributeFullName,
                static (syntax, _) => IsClassSyntax(syntax),
                static (ctx, _) => LambdaModelBuilder.BuildLambdaModel(ctx));

        var collected = provider.Collect();
        context.ReportDiagnostics(collected.SelectMany(static (results, _) => SelectDiagnostics(results)));
        var models = collected.SelectMany(static (results, _) => SelectModels(results));
        context.RegisterSourceOutput(models, static (ctx, model) => Execute(ctx, model));

        // [assembly: LambdaEntryPoint] があれば、生成した全ハンドラーを _HANDLER で振り分ける Main を生成
        // When [assembly: LambdaEntryPoint] exists, generate Main that dispatches all generated handlers by _HANDLER
        var publishAot = context.AnalyzerConfigOptionsProvider
            .Select(static (provider, _) => provider.GlobalOptions.TryGetBuildProperty<bool>("PublishAot", out var value) && value);
        var entryPoints = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                LambdaEntryPointAttributeFullName,
                static (syntax, _) => syntax is CompilationUnitSyntax,
                static (ctx, _) => EntryPointModelBuilder.BuildCandidate(ctx))
            .Combine(publishAot)
            .Select(static (input, _) => EntryPointModelBuilder.ApplyPublishAot(input.Left, input.Right))
            .Collect();
        // トップレベルの文があると、生成した Main は警告 CS7022 だけで無視されるため、文のあるファイルを集める
        // With top-level statements the generated Main is ignored with only warning CS7022, so collect the files that have them
        var topLevelStatements = context.SyntaxProvider
            .CreateSyntaxProvider(
                static (syntax, _) => syntax is GlobalStatementSyntax,
                static (ctx, _) => LocationInfo.CreateFrom(ctx.Node))
            .Collect();

        context.ReportDiagnostics(entryPoints.SelectMany(static (results, _) => results.SelectDiagnostics().Distinct()));
        context.ReportDiagnostics(entryPoints
            .Combine(topLevelStatements)
            .SelectMany(static (input, _) => SelectTopLevelStatementDiagnostics(input.Left, input.Right)));
        // 実行ファイルの入口は設計時のビルドでも要るため、実装専用の出力にはしない
        // The executable entry point is needed in design-time builds too, so it is not an implementation-only output
        context.RegisterSourceOutput(
            entryPoints.Combine(models.Collect()).Combine(topLevelStatements.Select(static (statements, _) => !statements.IsEmpty)),
            static (ctx, input) => ExecuteEntryPoint(ctx, input.Left.Left, input.Left.Right, input.Right));
    }

    private static bool IsClassSyntax(SyntaxNode syntax) =>
        syntax is ClassDeclarationSyntax or RecordDeclarationSyntax;

    private static string GetTypeName(LambdaModel model) =>
        String.IsNullOrEmpty(model.Namespace) ? model.ClassName : $"{model.Namespace}.{model.ClassName}";

    private static string GetHintKey(LambdaModel model) =>
        HintNameBuilder.Build(model.Namespace, model.ClassName);

    private static IEnumerable<DiagnosticInfo> SelectDiagnostics(ImmutableArray<Result<LambdaModel>> results) =>
        results.SelectDiagnostics()
            .Concat(HintNameBuilder.FindCollisions(results.SelectValue(), GetHintKey).Values
                .Select(static x => new DiagnosticInfo(Diagnostics.HintNameCollision, null, GetTypeName(x.Item), GetTypeName(x.Other))))
            .Concat(results.SelectValue().SelectMany(static x => FindHandlerCollisions(x).Values))
            .Distinct();

    private static IEnumerable<LambdaModel> SelectModels(ImmutableArray<Result<LambdaModel>> results)
    {
        var collisions = HintNameBuilder.FindCollisions(results.SelectValue(), GetHintKey);
        var emitted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var model in results.SelectValue())
        {
            var key = GetHintKey(model);
            if (!collisions.ContainsKey(key) && emitted.Add(key))
            {
                yield return model;
            }
        }
    }

    private static Dictionary<string, DiagnosticInfo> FindHandlerCollisions(LambdaModel model)
    {
        var collisions = new Dictionary<string, DiagnosticInfo>(StringComparer.Ordinal);
        var firsts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["__shared__"] = "__shared__" };
        foreach (var handler in model.Handlers.OrderBy(static x => x.MethodName, StringComparer.Ordinal))
        {
            if (!firsts.TryGetValue(handler.MethodName, out var first))
            {
                firsts.Add(handler.MethodName, handler.MethodName);
            }
            else if ((first != handler.MethodName) && !collisions.ContainsKey(handler.MethodName))
            {
                collisions.Add(handler.MethodName, new DiagnosticInfo(Diagnostics.HintNameCollision, null, $"{GetTypeName(model)}.{handler.MethodName}", $"{GetTypeName(model)}.{first}"));
            }
        }

        return collisions;
    }

    private static void Execute(SourceProductionContext context, LambdaModel model)
    {
        using var builder = new SourceBuilder();

        LambdaSourceBuilder.BuildShared(builder, model);
        context.AddSource(HintNameBuilder.Build(model.Namespace, model.ClassName, "__shared__"), builder);

        var collisions = FindHandlerCollisions(model);
        foreach (var handler in model.Handlers)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (collisions.ContainsKey(handler.MethodName))
            {
                continue;
            }

            builder.Clear();
            LambdaSourceBuilder.Build(builder, model, handler);
            context.AddSource(HintNameBuilder.Build(model.Namespace, model.ClassName, handler.MethodName), builder);
        }
    }

    private static IEnumerable<DiagnosticInfo> SelectTopLevelStatementDiagnostics(ImmutableArray<Result<EntryPointModel>> entryPoints, ImmutableArray<LocationInfo?> statements)
    {
        // [LambdaEntryPoint] とトップレベルの文の両方があれば、最初の文の位置に ALE0604 を出す
        // When both [LambdaEntryPoint] and top-level statements exist, report ALE0604 at the first statement
        if (!entryPoints.IsEmpty && !statements.IsEmpty)
        {
            yield return new DiagnosticInfo(Diagnostics.TopLevelStatementsWithEntryPoint, statements[0]);
        }
    }

    private static void ExecuteEntryPoint(SourceProductionContext context, ImmutableArray<Result<EntryPointModel>> entryPoints, ImmutableArray<LambdaModel> models, bool hasTopLevelStatements)
    {
        // トップレベルの文があるとき（ALE0604）は、無視される Main を生成しない
        // Do not generate Main, which would be ignored, when top-level statements exist (ALE0604)
        var entryPoint = entryPoints.SelectValue().FirstOrDefault();
        if ((entryPoint is null) || hasTopLevelStatements)
        {
            return;
        }

        // 生成しなかったハンドラー（大文字小文字だけ違う名前）は Main から呼べないため除く
        // Exclude handlers that were not generated (names differing only in case), since Main cannot call them
        var handlers = models
            .SelectMany(static model =>
            {
                var collisions = FindHandlerCollisions(model);
                return model.Handlers
                    .Where(handler => !collisions.ContainsKey(handler.MethodName))
                    .Select(handler => (Model: model, Handler: handler));
            })
            .OrderBy(x => EntryPointSourceBuilder.BuildHandlerName(entryPoint, x.Model, x.Handler), StringComparer.Ordinal)
            .ToArray();

        using var builder = new SourceBuilder();
        EntryPointSourceBuilder.Build(builder, entryPoint, handlers);
        context.AddSource(EntryPointSourceBuilder.HintName, builder);
    }
}
