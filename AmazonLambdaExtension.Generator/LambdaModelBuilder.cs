#pragma warning disable IDE0060, IDE0042, SA1313
namespace AmazonLambdaExtension.Generator;

using AmazonLambdaExtension.Generator.Models;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

using SourceGenerateHelper;

internal static class LambdaModelBuilder
{
    // ReSharper disable InconsistentNaming
    private const string ServiceResolverAttributeName = "AmazonLambdaExtension.Annotations.ServiceResolverAttribute";
    private const string FilterAttributeName = "AmazonLambdaExtension.Annotations.FilterAttribute`1";
    private const string HttpApiAttributeName = "AmazonLambdaExtension.Annotations.HttpApiAttribute";
    private const string FunctionUrlAttributeName = "AmazonLambdaExtension.Annotations.FunctionUrlAttribute";
    private const string HttpApiAuthorizerAttributeName = "AmazonLambdaExtension.Annotations.HttpApiAuthorizerAttribute";
    private const string EventAttributeName = "AmazonLambdaExtension.Annotations.EventAttribute";

    private const string FromBodyAttributeName = "AmazonLambdaExtension.Annotations.FromBodyAttribute";
    private const string FromQueryAttributeName = "AmazonLambdaExtension.Annotations.FromQueryAttribute";
    private const string FromHeaderAttributeName = "AmazonLambdaExtension.Annotations.FromHeaderAttribute";
    private const string FromRouteAttributeName = "AmazonLambdaExtension.Annotations.FromRouteAttribute";
    private const string FromServicesAttributeName = "AmazonLambdaExtension.Annotations.FromServicesAttribute";
    private const string FromAuthorizerAttributeName = "AmazonLambdaExtension.Annotations.FromAuthorizerAttribute";
    private const string FromCookieAttributeName = "AmazonLambdaExtension.Annotations.FromCookieAttribute";

    private const string IHttpResultFullName = "AmazonLambdaExtension.APIGateway.IHttpResult";
    private const string IAuthorizerResultFullName = "AmazonLambdaExtension.APIGateway.IAuthorizerResult";
    private const string ILambdaFilterFullName = "AmazonLambdaExtension.Filters.ILambdaFilter";
    private const string IServiceCollectionFullName = "Microsoft.Extensions.DependencyInjection.IServiceCollection";
    private const string HttpApiRequestFullName = "Amazon.Lambda.APIGatewayEvents.APIGatewayHttpApiV2ProxyRequest";
    private const string HttpApiAuthorizerRequestFullName = "Amazon.Lambda.APIGatewayEvents.APIGatewayCustomAuthorizerV2Request";
    private const string HttpApiResponseFullName = "Amazon.Lambda.APIGatewayEvents.APIGatewayHttpApiV2ProxyResponse";
    private const string LambdaContextFullName = "Amazon.Lambda.Core.ILambdaContext";
    private const string CancellationTokenFullName = "System.Threading.CancellationToken";
    private const string ClaimsPrincipalFullName = "System.Security.Claims.ClaimsPrincipal";
    private const string SetsRequiredMembersAttributeName = "System.Diagnostics.CodeAnalysis.SetsRequiredMembersAttribute";
    // ReSharper restore InconsistentNaming

    public static Result<LambdaModel> BuildLambdaModel(GeneratorAttributeSyntaxContext context)
    {
        // フェーズ1: 対象クラスと診断バッファを初期化
        // Phase 1: Initialize the target class context and the diagnostic buffer
        var syntax = (TypeDeclarationSyntax)context.TargetNode;
        var symbol = (INamedTypeSymbol)context.TargetSymbol;
        var compilation = context.SemanticModel.Compilation;
        var diagnostics = new List<DiagnosticInfo>();

        // フェーズ2: ジェネレーターが差し込める構造（partial・非ジェネリック・トップレベル）かを最初に検証
        // Phase 2: Validate that the target is a structure (partial, non-generic, top-level) that can receive generated members
        var isPartial = syntax.Modifiers.Any(static m => m.IsKind(SyntaxKind.PartialKeyword));
        if (!isPartial)
        {
            diagnostics.Add(new DiagnosticInfo(Diagnostics.NotPartialClass, syntax.Identifier.GetLocation(), symbol.Name));
        }

        // ジェネリック型は型パラメータを生成側で再現できないため未対応
        // Generic types are unsupported because the generator cannot reproduce their type parameters
        if (symbol.TypeParameters.Length > 0)
        {
            diagnostics.Add(new DiagnosticInfo(Diagnostics.GenericLambdaClass, syntax.Identifier.GetLocation(), symbol.Name));
        }

        // ネストされた型は外側型の入れ子構造を生成側で再現できないため未対応
        // Nested types are unsupported because the generator cannot reproduce the enclosing type nesting
        if ((symbol.ContainingType is not null) || symbol.IsFileLocal)
        {
            diagnostics.Add(new DiagnosticInfo(Diagnostics.NestedLambdaClass, syntax.Identifier.GetLocation(), symbol.Name));
        }

        // record（record class）は宣言形を生成側で再現できないため未対応
        // （struct / record struct は [Lambda] の AttributeTargets.Class によりコンパイラが弾くため到達しない）
        // Records (record class) are unsupported because the generator cannot reproduce their declaration form
        // (struct / record struct never reach here because [Lambda] is restricted to AttributeTargets.Class)
        if (symbol.IsRecord)
        {
            diagnostics.Add(new DiagnosticInfo(Diagnostics.RecordLambdaClass, syntax.Identifier.GetLocation(), symbol.Name));
        }

        // abstract クラスは new FunctionType(...) でインスタンス化できない（本体は DI 有無に関わらず常に new 生成）ため未対応
        // An abstract class cannot be instantiated via new FunctionType(...) (the target is always new'd regardless of DI), so it is unsupported
        if (symbol.IsAbstract)
        {
            diagnostics.Add(new DiagnosticInfo(Diagnostics.AbstractLambdaClass, syntax.Identifier.GetLocation(), symbol.Name));
        }

        if (HasErrors(diagnostics))
        {
            return Results.Errors<LambdaModel>(diagnostics);
        }

        // フェーズ3: 名前空間、型参照、コンストラクタ依存など基礎メタデータを抽出
        // Phase 3: Extract core metadata such as namespace, type references, and constructor dependencies
        var ns = String.IsNullOrEmpty(symbol.ContainingNamespace.Name)
            ? string.Empty
            : symbol.ContainingNamespace.ToDisplayString();

        var functionType = MakeTypeRef(symbol);

        var ctor = symbol.InstanceConstructors
            .Where(static c => c.DeclaredAccessibility == Accessibility.Public)
            .OrderByDescending(static c => c.Parameters.Length)
            .FirstOrDefault();

        var ctorParams = ctor?.Parameters.Select(static p => MakeTypeRef(p.Type)).ToArray() ?? [];

        // フェーズ4: [ServiceResolver] と ConfigureServices() 契約を検証
        // Phase 4: Validate [ServiceResolver] usage and the ConfigureServices() contract
        TypeRefModel? serviceResolver = null;
        var serviceResolverAttr = symbol.FindAttribute(ServiceResolverAttributeName);
        if ((serviceResolverAttr is not null) &&
            (serviceResolverAttr.ConstructorArguments.Length > 0) &&
            (serviceResolverAttr.ConstructorArguments[0].Value is INamedTypeSymbol resolverType))
        {
            // ConfigureServices は Lambda クラス内（BuildProvider）から呼ぶため、public 固定ではなく
            // Lambda クラスから到達可能な static メソッドであればよい（同一アセンブリ internal 等）
            // ConfigureServices is called from inside the Lambda class (BuildProvider), so it need not be public;
            // a static method accessible from the Lambda class is sufficient (e.g. same-assembly internal)
            var configureMethod = resolverType.GetMembers("ConfigureServices")
                .OfType<IMethodSymbol>()
                .FirstOrDefault(m => m.IsStatic
                    && (m.Parameters.Length == 0)
                    && m.ReturnType.HasFullyQualifiedMetadataName(IServiceCollectionFullName)
                    && compilation.IsSymbolAccessibleWithin(m, symbol));

            if ((configureMethod is null) || resolverType.IsFileLocal)
            {
                diagnostics.Add(new DiagnosticInfo(
                    Diagnostics.InvalidServiceResolverType,
                    syntax.GetLocation(),
                    resolverType.ToDisplayString()));
            }
            else
            {
                serviceResolver = MakeTypeRef(resolverType);

                if (ctor is null)
                {
                    ctorParams = symbol.InstanceConstructors
                        .OrderByDescending(static c => c.Parameters.Length)
                        .First()
                        .Parameters.Select(static p => MakeTypeRef(p.Type)).ToArray();
                }
            }
        }
        else if ((ctorParams.Length > 0) && !HasAccessibleParameterlessConstructor(symbol, symbol, compilation))
        {
            diagnostics.Add(new DiagnosticInfo(
                Diagnostics.MissingServiceResolver,
                syntax.GetLocation(),
                symbol.Name));
        }

        // [ServiceResolver] が無い場合、生成コードは（同一 partial クラス内で）new FunctionType() を出力するため
        // Lambda クラスから到達可能な parameterless ctor が必須（in-class 生成なので private でも可）。
        // ctor 引数ありは ALE0101 で扱うため ctorParams.Length == 0 に限定して二重診断を避ける。
        // Without [ServiceResolver] the generated code emits new FunctionType() (inside the same partial class),
        // so a parameterless constructor accessible from the Lambda class is required (private is fine in-class).
        // Limited to ctorParams.Length == 0 so ALE0101 covers the public-ctor-with-parameters case without duplication.
        if ((serviceResolverAttr is null) &&
            (ctorParams.Length == 0) &&
            !HasAccessibleParameterlessConstructor(symbol, symbol, compilation))
        {
            diagnostics.Add(new DiagnosticInfo(
                Diagnostics.LambdaClassNoParameterlessCtor,
                syntax.GetLocation(),
                symbol.Name));
        }

        var usedCtor = serviceResolver is not null
            ? ctor ?? symbol.InstanceConstructors.OrderByDescending(static c => c.Parameters.Length).FirstOrDefault()
            : symbol.InstanceConstructors.FirstOrDefault(c => (c.Parameters.Length == 0) && compilation.IsSymbolAccessibleWithin(c, symbol));
        if ((usedCtor is not null) && symbol.HasRequiredMembers() && !usedCtor.HasAttribute(SetsRequiredMembersAttributeName))
        {
            diagnostics.Add(new DiagnosticInfo(Diagnostics.RequiredMembersNotSet, syntax.Identifier.GetLocation(), symbol.Name));
        }

        // フェーズ5: アセンブリとクラスの [Filter<T>] を順序付きで収集し、型契約を検証
        // アセンブリの [Filter<T>] は全 [Lambda] クラスの既定。同じ Order ならアセンブリ側を外側にする
        // Phase 5: Collect ordered assembly-level and class-level [Filter<T>] declarations and validate their type contract
        // Assembly-level [Filter<T>] are defaults for every [Lambda] class; with the same Order, assembly-level ones are outer
        var assemblyFilters = compilation.Assembly.GetAttributes()
            .Select(static (a, i) => (Attribute: a, Level: 0, AttributeIndex: i))
            .Where(static x => IsFilterAttribute(x.Attribute));
        var classFilters = symbol.GetAttributes()
            .Select(static (a, i) => (Attribute: a, Level: 1, AttributeIndex: i))
            .Where(static x => IsFilterAttribute(x.Attribute));
        var sortedFilters = assemblyFilters
            .Concat(classFilters)
            .OrderBy(static x => GetFilterOrder(x.Attribute))
            .ThenBy(static x => x.Level)
            .ThenBy(static x => x.AttributeIndex)
            .Select(static x => (
                x.Attribute,
                FilterType: MakeTypeRef(x.Attribute.AttributeClass!.TypeArguments[0])))
            .ToArray();

        foreach (var filter in sortedFilters)
        {
            var filterTypeArg = filter.Attribute.AttributeClass!.TypeArguments[0];
            if (filterTypeArg is not INamedTypeSymbol filterTypeSym)
            {
                continue;
            }

            var filterLocation = filter.Attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? syntax.Identifier.GetLocation();

            if (!ImplementsInterface(filterTypeSym, ILambdaFilterFullName))
            {
                diagnostics.Add(new DiagnosticInfo(
                    Diagnostics.FilterNotImplementILambdaFilter,
                    filterLocation,
                    filter.FilterType.FullName));
            }

            if (filterTypeSym.IsFileLocal)
            {
                diagnostics.Add(new DiagnosticInfo(
                    Diagnostics.FileLocalFilter,
                    filterLocation,
                    filterTypeSym.ToDisplayString()));
            }

            // [ServiceResolver] が無い場合、生成コードは Lambda クラス内で new FilterType() を出力する
            // Without [ServiceResolver] the generated code emits new FilterType() inside the Lambda class
            if (serviceResolverAttr is null)
            {
                if (filterTypeSym.IsAbstract)
                {
                    // abstract は public ctor があっても new できない（CS0144）ため別途診断
                    // An abstract type cannot be new'd (CS0144) even with a public ctor, so diagnose separately
                    diagnostics.Add(new DiagnosticInfo(
                        Diagnostics.AbstractFilter,
                        filterLocation,
                        filter.FilterType.FullName));
                }
                else if (!HasAccessibleParameterlessConstructor(filterTypeSym, symbol, compilation))
                {
                    // Lambda クラスから到達可能な parameterless ctor が必須（public / 同一アセンブリ internal / nested 等）
                    // A parameterless constructor accessible from the Lambda class is required
                    diagnostics.Add(new DiagnosticInfo(
                        Diagnostics.FilterNoParameterlessCtor,
                        filterLocation,
                        filter.FilterType.FullName));
                }
            }
        }

        // フェーズ6: メソッドごとにハンドラーモデルを構築し、個別診断を集約
        // Phase 6: Build handler models method by method and aggregate their diagnostics
        var handlers = new List<HandlerModel>();
        var handlerMethods = new List<IMethodSymbol>();
        foreach (var member in symbol.GetMembers().OfType<IMethodSymbol>())
        {
            if (member.MethodKind != MethodKind.Ordinary)
            {
                continue;
            }

            if (member.IsStatic)
            {
                if (member.GetAttributes().Any(static a => IsHandlerAttribute(a)))
                {
                    diagnostics.Add(new DiagnosticInfo(Diagnostics.StaticHandler, GetLocation(member), member.Name));
                }

                continue;
            }

            var (handlerModel, handlerDiagnostics) = BuildHandlerModel(symbol, member);
            diagnostics.AddRange(handlerDiagnostics);
            if (handlerModel is not null)
            {
                handlers.Add(handlerModel);
                handlerMethods.Add(member);
            }
        }

        for (var baseType = symbol.BaseType; baseType is not null; baseType = baseType.BaseType)
        {
            foreach (var member in baseType.GetMembers().OfType<IMethodSymbol>())
            {
                if ((member.MethodKind == MethodKind.Ordinary) && !member.IsStatic && member.GetAttributes().Any(static a => IsHandlerAttribute(a)))
                {
                    diagnostics.Add(new DiagnosticInfo(Diagnostics.BaseClassHandler, member.Locations.FirstOrDefault(), member.Name));
                }
            }
        }

        // フェーズ7: 収集済みハンドラー一覧に基づくクラス単位の後続制約を検証
        // Phase 7: Run follow-up class-level validation based on the collected handlers
        if ((serviceResolver is null) &&
            handlers.Any(static h => h.Parameters.Any(static p => p.BindingType == ParameterBindingType.FromServices)))
        {
            diagnostics.Add(new DiagnosticInfo(
                Diagnostics.MissingServiceResolverForFromServices,
                syntax.GetLocation(),
                symbol.Name));
        }

        // 同名ハンドラー（オーバーロード）は生成名・hint name が衝突するため診断で停止する
        // Overloaded handlers collide in generated method names and hint names, so stop with a diagnostic
        // ReSharper disable LoopCanBeConvertedToQuery
        foreach (var overloadGroup in handlerMethods.GroupBy(static m => m.Name).Where(static g => g.Count() > 1))
        {
            foreach (var overload in overloadGroup)
            {
                diagnostics.Add(new DiagnosticInfo(Diagnostics.OverloadedHandler, GetLocation(overload), overload.Name));
            }
        }
        // ReSharper restore LoopCanBeConvertedToQuery

        // フェーズ8: エラーがなければ LambdaModel を組み立て、warning を添えて返す
        // Phase 8: Build the LambdaModel when no errors remain and return it with warnings
        if (HasErrors(diagnostics))
        {
            return Results.Errors<LambdaModel>(diagnostics);
        }

        var model = new LambdaModel(
            ns,
            symbol.Name,
            functionType,
            serviceResolver,
            new EquatableArray<TypeRefModel>(ctorParams),
            new EquatableArray<TypeRefModel>(sortedFilters.Select(static x => x.FilterType)),
            new EquatableArray<HandlerModel>(handlers));

        return new Result<LambdaModel>(model, new EquatableArray<DiagnosticInfo>(diagnostics));
    }

    private static (HandlerModel? Model, IReadOnlyList<DiagnosticInfo> Diagnostics) BuildHandlerModel(
        INamedTypeSymbol containingType,
        IMethodSymbol method)
    {
        // フェーズ1: ハンドラー単位の診断収集を開始
        // Phase 1: Start collecting diagnostics for a single handler method
        var diagnostics = new List<DiagnosticInfo>();

        // フェーズ2: ハンドラー属性を走査して種別と付随設定を決定
        // Phase 2: Scan handler attributes to determine its kind and options
        HandlerType? handlerType = null;
        var enableSimpleResponses = true;
        string? authorizerMethodName = null;
        string? routeTemplate = null;
        var handlerAttrCount = 0;

        foreach (var attr in method.GetAttributes())
        {
            var attrClass = attr.AttributeClass;
            if (attrClass.HasFullyQualifiedMetadataName(HttpApiAttributeName))
            {
                handlerAttrCount++;
                handlerType = HandlerType.HttpApi;
                authorizerMethodName = GetNamedStringArgument(attr, "Authorizer");
                routeTemplate = attr.ConstructorArguments.Length > 1 ? attr.ConstructorArguments[1].Value as string : null;
            }
            else if (attrClass.HasFullyQualifiedMetadataName(FunctionUrlAttributeName))
            {
                handlerAttrCount++;
                handlerType = HandlerType.FunctionUrl;
            }
            else if (attrClass.HasFullyQualifiedMetadataName(HttpApiAuthorizerAttributeName))
            {
                handlerAttrCount++;
                handlerType = HandlerType.HttpApiAuthorizer;
                var enableSimple = attr.NamedArguments.FirstOrDefault(static a => a.Key == "EnableSimpleResponses").Value.Value;
                enableSimpleResponses = enableSimple is not false;
            }
            else if (attrClass.HasFullyQualifiedMetadataName(EventAttributeName))
            {
                handlerAttrCount++;
                handlerType = HandlerType.Event;
            }
        }

        if (handlerType is null)
        {
            if ((method.DeclaredAccessibility == Accessibility.Public) &&
                !method.IsOverride &&
                !ImplementsInterfaceMember(containingType, method))
            {
                diagnostics.Add(new DiagnosticInfo(
                    Diagnostics.NoHandlerAttribute,
                    GetLocation(method),
                    method.Name));
            }

            return (null, diagnostics);
        }

        // フェーズ3: ハンドラー属性の競合と authorizer 参照を検証
        // Phase 3: Validate duplicate handler attributes and authorizer references
        if (handlerAttrCount > 1)
        {
            diagnostics.Add(new DiagnosticInfo(Diagnostics.MultipleHandlerAttributes, GetLocation(method), method.Name));
        }

        if ((handlerType == HandlerType.HttpApi) &&
            !String.IsNullOrWhiteSpace(authorizerMethodName) &&
            !HasAuthorizerMethod(containingType, authorizerMethodName!))
        {
            diagnostics.Add(new DiagnosticInfo(
                Diagnostics.AuthorizerMethodNotFound,
                GetLocation(method),
                authorizerMethodName!));
        }

        if (method.IsGenericMethod)
        {
            diagnostics.Add(new DiagnosticInfo(Diagnostics.GenericHandler, GetLocation(method), method.Name));
            return (null, diagnostics);
        }

        // フェーズ4: パラメータごとの binding モデルと診断を構築
        // Phase 4: Build parameter binding models and aggregate their diagnostics
        var parameters = new List<ParameterModel>();
        foreach (var param in method.Parameters)
        {
            var (parameterModel, parameterDiagnostics) = BuildParameterModel(method, param, handlerType.Value);
            diagnostics.AddRange(parameterDiagnostics);
            if (parameterModel is not null)
            {
                parameters.Add(parameterModel);
            }
        }

        // フェーズ4a: 入口が受け取る要求は 1 つなので、違う型の要求の引数があれば渡せない
        // Phase 4a: The entry point takes one request, so parameters of different request types cannot be passed
        if ((handlerType == HandlerType.HttpApiAuthorizer) && !HasErrors(diagnostics))
        {
            var requestType = parameters.FirstOrDefault(static p => p.BindingType == ParameterBindingType.Request)?.Type.NonNullableFullName;
            var otherRequest = parameters.FirstOrDefault(p => (p.BindingType == ParameterBindingType.Request) && (p.Type.NonNullableFullName != requestType));
            if (otherRequest is not null)
            {
                diagnostics.Add(new DiagnosticInfo(Diagnostics.UnsupportedBindingType, GetLocation(method.Parameters.First(p => p.Name == otherRequest.Name)), otherRequest.Type.NonNullableFullName.Replace("global::", string.Empty)));
            }
        }

        // フェーズ4b: Event ハンドラーは payload（Request 扱いの引数）をちょうど 1 件に制限する
        // Phase 4b: Event handlers must declare exactly one event payload (Request-bound) parameter
        // パラメータ単位の診断が出ているときはエラーの連鎖を避けるため検証しない
        // Skip this check when parameter-level diagnostics already exist to avoid cascading errors
        if ((handlerType == HandlerType.Event) && !HasErrors(diagnostics))
        {
            var payloadCount = parameters.Count(static p => p.BindingType == ParameterBindingType.Request);
            if (payloadCount == 0)
            {
                diagnostics.Add(new DiagnosticInfo(Diagnostics.EventHandlerMissingPayload, GetLocation(method), method.Name));
            }
            else if (payloadCount > 1)
            {
                diagnostics.Add(new DiagnosticInfo(Diagnostics.EventHandlerMultiplePayloads, GetLocation(method), method.Name));
            }
        }

        // フェーズ4c: HTTP API のルートの変数が [FromRoute] の引数で受け取られているかを確かめる(4b と同じく、パラメータ単位の診断があるときは確かめない)
        // Phase 4c: Check that every route variable of an HTTP API handler is bound with [FromRoute] (skipped like 4b when parameter-level diagnostics exist)
        if ((handlerType == HandlerType.HttpApi) && !HasErrors(diagnostics))
        {
            ValidateRouteBindings(routeTemplate, parameters, method, diagnostics);
        }

        // フェーズ5: 戻り値型から async 性と実際の結果型を正規化
        // Phase 5: Normalize async behavior and the effective result type from the return type
        var returnType = method.ReturnType;
        ITypeSymbol? resultSymbol;
        var isAsync = false;

        if (returnType.HasFullyQualifiedMetadataName("System.Threading.Tasks.Task`1") ||
            returnType.HasFullyQualifiedMetadataName("System.Threading.Tasks.ValueTask`1"))
        {
            isAsync = true;
            resultSymbol = ((INamedTypeSymbol)returnType).TypeArguments[0];
        }
        else if (returnType.HasFullyQualifiedMetadataName("System.Threading.Tasks.Task") ||
                 returnType.HasFullyQualifiedMetadataName("System.Threading.Tasks.ValueTask"))
        {
            isAsync = true;
            resultSymbol = null;
        }
        else if (returnType.SpecialType == SpecialType.System_Void)
        {
            resultSymbol = null;
        }
        else
        {
            resultSymbol = returnType;
        }

        var resultType = resultSymbol is not null ? MakeTypeRef(resultSymbol) : null;
        var returnsHttpResult = (resultSymbol is not null) && IsImplementing(resultSymbol, IHttpResultFullName);
        var returnsProxyResponse = resultSymbol.HasFullyQualifiedMetadataName(HttpApiResponseFullName);
        var responseType = returnsHttpResult
            ? ResponseType.HttpResult
            : returnsProxyResponse
                ? ResponseType.ProxyResponse
                : ResponseType.Poco;

        // フェーズ6: ハンドラー種別ごとの戻り値制約を検証
        // Phase 6: Validate return-type constraints that depend on the handler kind
        if ((handlerType == HandlerType.HttpApiAuthorizer) &&
            !((resultSymbol is not null) && IsImplementing(resultSymbol, IAuthorizerResultFullName)))
        {
            diagnostics.Add(new DiagnosticInfo(Diagnostics.AuthorizerInvalidReturnType, GetLocation(method), method.Name));
        }

        // フェーズ6b: Event の入口は payload と結果の型をシグネチャに出す public なメソッドのため、クラスより狭い公開範囲の型は使えない
        // Phase 6b: The entry point of an event is a public method with the payload and result types, so they must be as accessible as the class
        if ((handlerType == HandlerType.Event) && !HasErrors(diagnostics))
        {
            var payloadType = method.Parameters[parameters.FindIndex(static p => p.BindingType == ParameterBindingType.Request)].Type;
            foreach (var type in resultSymbol is not null ? new[] { payloadType, resultSymbol } : [payloadType])
            {
                if (!IsAsAccessibleAs(type, containingType))
                {
                    diagnostics.Add(new DiagnosticInfo(Diagnostics.InaccessibleEventType, GetLocation(method), method.Name, type.ToDisplayString()));
                }
            }
        }

        if (HasErrors(diagnostics))
        {
            return (null, diagnostics);
        }

        // フェーズ7: 検証済みメタデータから HandlerModel を構築
        // Phase 7: Build the HandlerModel from the validated metadata
        return (
            new HandlerModel(
                method.Name,
                handlerType.Value,
                isAsync,
                resultType,
                new EquatableArray<ParameterModel>(parameters),
                responseType,
                enableSimpleResponses),
            diagnostics);
    }

    private static (ParameterModel? Model, IReadOnlyList<DiagnosticInfo> Diagnostics) BuildParameterModel(
        IMethodSymbol method,
        IParameterSymbol param,
        HandlerType handlerType)
    {
        // フェーズ1: binding 属性を収集し、パラメータ単位の診断を開始
        // Phase 1: Collect binding attributes and start parameter-level diagnostics
        var diagnostics = new List<DiagnosticInfo>();
        var bindingAttributes = param.GetAttributes().Where(HasBindingAttribute).ToArray();

        if (bindingAttributes.Length > 1)
        {
            diagnostics.Add(new DiagnosticInfo(
                Diagnostics.MultipleBindingAttributes,
                GetLocation(param),
                method.Name,
                param.Name));
        }

        // 生成コードは変換した値を渡すため、参照で受け取る引数には渡せない（in は渡せる）
        // The generated code passes converted values, which cannot go to by-reference parameters (in is fine)
        if (param.RefKind is not (RefKind.None or RefKind.In))
        {
            diagnostics.Add(new DiagnosticInfo(
                Diagnostics.ByReferenceParameter,
                GetLocation(param),
                method.Name,
                param.Name));
        }

        // フェーズ2: 明示属性または暗黙ルールから binding 種別を決定
        // Phase 2: Determine the binding kind from explicit attributes or implicit conventions
        var explicitBinding = bindingAttributes.FirstOrDefault();
        var bindingType = ParameterBindingType.FromQuery;
        var key = param.Name;
        var converterMethod = GetConverterMethod(param.Type);

        if (explicitBinding is not null)
        {
            ApplyExplicitBinding(explicitBinding, ref bindingType, ref key);
        }
        else
        {
            if (param.Type.HasFullyQualifiedMetadataName(HttpApiRequestFullName) ||
                param.Type.HasFullyQualifiedMetadataName(HttpApiAuthorizerRequestFullName))
            {
                bindingType = ParameterBindingType.Request;
                converterMethod = string.Empty;
            }
            else if (param.Type.HasFullyQualifiedMetadataName(LambdaContextFullName))
            {
                bindingType = ParameterBindingType.Context;
                converterMethod = string.Empty;
            }
            else if (param.Type.HasFullyQualifiedMetadataName(CancellationTokenFullName))
            {
                // 残り時間から作る打ち切りのトークン（[Event] の payload より先に判定する）
                // The cancellation token created from the remaining time (checked before the [Event] payload)
                bindingType = ParameterBindingType.CancellationToken;
                converterMethod = string.Empty;
            }
            else if (param.Type.HasFullyQualifiedMetadataName(ClaimsPrincipalFullName))
            {
                // 呼び出し元の User（[Event] の payload より先に判定する）
                // The caller's User (checked before the [Event] payload)
                bindingType = ParameterBindingType.User;
                converterMethod = string.Empty;
            }
            else if (handlerType == HandlerType.Event)
            {
                bindingType = ParameterBindingType.Request;
                converterMethod = string.Empty;
            }
        }

        // フェーズ3: ハンドラー種別ごとの binding 制約を検証
        // Phase 3: Validate binding restrictions that depend on the handler kind
        if ((bindingType == ParameterBindingType.FromBody) &&
            (handlerType != HandlerType.HttpApi) &&
            (handlerType != HandlerType.FunctionUrl))
        {
            diagnostics.Add(new DiagnosticInfo(Diagnostics.FromBodyOutsideHttpHandler, GetLocation(method), method.Name));
        }

        if ((handlerType == HandlerType.Event) &&
            (explicitBinding is not null) &&
            (bindingType != ParameterBindingType.FromBody) &&
            (bindingType != ParameterBindingType.FromServices))
        {
            diagnostics.Add(new DiagnosticInfo(
                Diagnostics.InvalidEventBinding,
                GetLocation(param),
                method.Name,
                GetAttributeDisplayName(explicitBinding),
                param.Name));
        }

        if ((bindingType == ParameterBindingType.FromAuthorizer) &&
            (handlerType != HandlerType.HttpApi))
        {
            diagnostics.Add(new DiagnosticInfo(
                Diagnostics.FromAuthorizerOutsideHttpApi,
                GetLocation(param),
                method.Name));
        }

        // ClaimsPrincipal は HTTP のハンドラーだけで受け取れる（[HttpApi] は JWT オーソライザーのクレーム、[FunctionUrl] はフィルターが入れた User）
        // ClaimsPrincipal is available only in HTTP handlers ([HttpApi] from the JWT authorizer claims, [FunctionUrl] from the User set by filters)
        if ((bindingType == ParameterBindingType.User) &&
            (handlerType != HandlerType.HttpApi) &&
            (handlerType != HandlerType.FunctionUrl))
        {
            diagnostics.Add(new DiagnosticInfo(
                Diagnostics.ClaimsPrincipalOutsideHttpHandler,
                GetLocation(param),
                method.Name));
        }

        // [FromCookie] は v2 形式の Cookie を読むため、読み先を持たない種別のハンドラーでは生成できない（[Event] は ALE0405 で扱う）
        // [FromCookie] reads payload v2 cookies, so it cannot be generated for handler kinds without that source ([Event] is covered by ALE0405)
        if ((bindingType == ParameterBindingType.FromCookie) &&
            (handlerType != HandlerType.HttpApi) &&
            (handlerType != HandlerType.FunctionUrl) &&
            (handlerType != HandlerType.Event))
        {
            diagnostics.Add(new DiagnosticInfo(
                Diagnostics.FromCookieOutsideHttpHandler,
                GetLocation(param),
                method.Name));
        }

        // オーソライザーの要求を受け取れるのは [HttpApiAuthorizer] だけ。[Event] の入口は async のため、ref 構造体を受け取れない
        // Only [HttpApiAuthorizer] can take the authorizer request, and the async entry point of [Event] cannot take a ref struct
        var isUnsupportedRequest = (bindingType == ParameterBindingType.Request) &&
            (handlerType == HandlerType.Event
                ? param.Type.IsRefLikeType
                : (handlerType != HandlerType.HttpApiAuthorizer) && param.Type.HasFullyQualifiedMetadataName(HttpApiAuthorizerRequestFullName));
        if (isUnsupportedRequest ||
            (RequiresScalarBindingValidation(bindingType) &&
             (!IsSupportedBindingType(param.Type) ||
              (IsSingleValueBinding(bindingType) && (param.Type is IArrayTypeSymbol)))))
        {
            diagnostics.Add(new DiagnosticInfo(
                Diagnostics.UnsupportedBindingType,
                GetLocation(param),
                param.Type.ToDisplayString()));
        }

        // フェーズ4: [FromBody] の SkipValidate 指定を抽出
        // Phase 4: Extract the SkipValidate option from [FromBody]
        var skipValidation = false;
        var fromBodyAttr = param.FindAttribute(FromBodyAttributeName);
        if (fromBodyAttr is not null)
        {
            var skipArg = fromBodyAttr.NamedArguments.FirstOrDefault(static a => a.Key == "SkipValidate").Value.Value;
            skipValidation = skipArg is true;
        }

        // フェーズ4b: 明示的なデフォルト値があれば C# の式として保持する
        // Phase 4b: Preserve an explicit default value as a C# expression if present
        var hasDefault = param.HasExplicitDefaultValue;
        var defaultValueLiteral = param.GetDefaultValueExpression();

        if (HasErrors(diagnostics))
        {
            return (null, diagnostics);
        }

        // フェーズ5: 検証済み binding 情報から ParameterModel を構築
        // Phase 5: Build the ParameterModel from the validated binding metadata
        return (
            new ParameterModel(
                param.Name,
                MakeTypeRef(param.Type),
                bindingType,
                key,
                converterMethod,
                skipValidation,
                hasDefault,
                defaultValueLiteral),
            diagnostics);
    }

    private static void ApplyExplicitBinding(AttributeData attr, ref ParameterBindingType bindingType, ref string key)
    {
        // 明示的な binding 属性を ParameterBindingType とキー名へ正規化
        // Normalize an explicit binding attribute into a ParameterBindingType and key name
        var attrClass = attr.AttributeClass;
        if (attrClass.HasFullyQualifiedMetadataName(FromBodyAttributeName))
        {
            bindingType = ParameterBindingType.FromBody;
            return;
        }

        if (attrClass.HasFullyQualifiedMetadataName(FromQueryAttributeName))
        {
            bindingType = ParameterBindingType.FromQuery;
            ApplyKeyOverride(attr, ref key);
            return;
        }

        if (attrClass.HasFullyQualifiedMetadataName(FromHeaderAttributeName))
        {
            bindingType = ParameterBindingType.FromHeader;
            ApplyKeyOverride(attr, ref key);
            return;
        }

        if (attrClass.HasFullyQualifiedMetadataName(FromRouteAttributeName))
        {
            bindingType = ParameterBindingType.FromRoute;
            ApplyKeyOverride(attr, ref key);
            return;
        }

        if (attrClass.HasFullyQualifiedMetadataName(FromServicesAttributeName))
        {
            bindingType = ParameterBindingType.FromServices;
            // [FromServices] のキーは未指定時 empty とし、keyed service 解決の有無を区別する
            // For [FromServices] the key defaults to empty so keyed vs. non-keyed resolution can be distinguished
            key = string.Empty;
            ApplyKeyOverride(attr, ref key);
            return;
        }

        if (attrClass.HasFullyQualifiedMetadataName(FromAuthorizerAttributeName))
        {
            bindingType = ParameterBindingType.FromAuthorizer;
            ApplyKeyOverride(attr, ref key);
            return;
        }

        if (attrClass.HasFullyQualifiedMetadataName(FromCookieAttributeName))
        {
            bindingType = ParameterBindingType.FromCookie;
            ApplyKeyOverride(attr, ref key);
        }
    }

    private static void ApplyKeyOverride(AttributeData attr, ref string key)
    {
        // [FromQuery("name")] のような属性引数からキー名の上書きを取り出す
        // Read a key override such as [FromQuery("name")] from the attribute constructor argument
        var nameArg = attr.ConstructorArguments.Length > 0 ? attr.ConstructorArguments[0].Value as string : null;
        if (!String.IsNullOrEmpty(nameArg))
        {
            key = nameArg!;
        }
    }

    private static bool HasAuthorizerMethod(INamedTypeSymbol containingType, string authorizerMethodName)
    {
        // HttpApiAttribute.Authorizer で指定された名前に対応する [HttpApiAuthorizer] メソッドを探す
        // Locate the [HttpApiAuthorizer] method referenced by HttpApiAttribute.Authorizer
        return containingType.GetMembers(authorizerMethodName)
            .OfType<IMethodSymbol>()
            .Any(static m => (m.MethodKind == MethodKind.Ordinary) &&
                             !m.IsStatic &&
                             m.HasAttribute(HttpApiAuthorizerAttributeName));
    }

    private static void ValidateRouteBindings(string? template, IEnumerable<ParameterModel> parameters, IMethodSymbol method, List<DiagnosticInfo> diagnostics)
    {
        // ルートの変数({name}・貪欲な {name+})ごとに、同じキーの [FromRoute] の引数がなければ1回だけ警告する(PathParameters と同じく大文字小文字を区別する)
        // Warn once for each route variable ({name} or greedy {name+}) that no [FromRoute] parameter binds with the same key (case-sensitive like PathParameters)
        if (String.IsNullOrEmpty(template))
        {
            return;
        }

        var seen = new HashSet<string>(
            parameters.Where(static p => p.BindingType == ParameterBindingType.FromRoute).Select(static p => p.Key),
            StringComparer.Ordinal);
        var index = 0;
        while (index < template!.Length)
        {
            var start = template.IndexOf('{', index);
            if (start < 0)
            {
                break;
            }

            var end = template.IndexOf('}', start + 1);
            if (end < 0)
            {
                break;
            }

            var variable = template.Substring(start + 1, end - start - 1).Trim().TrimEnd('+');
            if ((variable.Length > 0) && seen.Add(variable))
            {
                diagnostics.Add(new DiagnosticInfo(Diagnostics.MissingRouteParameter, GetLocation(method), variable, method.Name));
            }

            index = end + 1;
        }
    }

    private static bool RequiresScalarBindingValidation(ParameterBindingType bindingType)
    {
        // 文字列入力から scalar 変換を行う binding 種別だけ型サポート検証の対象にする
        // Limit type-support validation to binding kinds that convert from scalar string inputs
        return (bindingType == ParameterBindingType.FromQuery) ||
               (bindingType == ParameterBindingType.FromHeader) ||
               (bindingType == ParameterBindingType.FromRoute) ||
               IsSingleValueBinding(bindingType);
    }

    private static bool IsSingleValueBinding(ParameterBindingType bindingType)
    {
        // 1つの値だけを読む binding（カンマ区切りの配列に対応しない）
        // Bindings that read a single value (comma-separated arrays are not supported)
        return (bindingType == ParameterBindingType.FromAuthorizer) ||
               (bindingType == ParameterBindingType.FromCookie);
    }

    private static bool IsSupportedBindingType(ITypeSymbol type)
    {
        // 配列 / Nullable<T> をほどきながら、scalar binding で扱える型かを判定
        // Unwrap arrays / Nullable<T> and determine whether scalar binding supports the type
        if (type is IArrayTypeSymbol arrayType)
        {
            return (arrayType.Rank == 1) &&
                   (arrayType.ElementType is not IArrayTypeSymbol) &&
                   IsSupportedBindingType(arrayType.ElementType);
        }

        if ((type is INamedTypeSymbol namedType) &&
            (namedType.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T))
        {
            return IsSupportedBindingType(namedType.TypeArguments[0]);
        }

        if ((type.TypeKind == TypeKind.Enum) || (type.SpecialType == SpecialType.System_String))
        {
            return true;
        }

        return !String.IsNullOrEmpty(GetConverterMethod(type));
    }

    private static bool IsAsAccessibleAs(ITypeSymbol type, INamedTypeSymbol containingType)
    {
        // public なメソッドのシグネチャに出せるか（CS0050・CS0051 にならないか）を、配列・型引数・外側の型まで見て判定
        // Determine whether the type can appear in a public method signature (no CS0050 / CS0051), including array elements, type arguments, and enclosing types
        if (type is IArrayTypeSymbol array)
        {
            return IsAsAccessibleAs(array.ElementType, containingType);
        }

        for (var current = type as INamedTypeSymbol; current is not null; current = current.ContainingType)
        {
            var isAccessible = (current.DeclaredAccessibility == Accessibility.Public) ||
                ((containingType.DeclaredAccessibility != Accessibility.Public) &&
                 (current.DeclaredAccessibility is Accessibility.Internal or Accessibility.ProtectedOrInternal));
            if (!isAccessible || !current.TypeArguments.All(x => IsAsAccessibleAs(x, containingType)))
            {
                return false;
            }
        }

        return true;
    }

    private static bool HasErrors(IEnumerable<DiagnosticInfo> diagnostics)
    {
        // 収集済み診断の中に Error があるかだけを判定する
        // Check whether the collected diagnostics contain any errors
        return diagnostics.Any(static d => d.Descriptor.DefaultSeverity == DiagnosticSeverity.Error);
    }

    private static string? GetNamedStringArgument(AttributeData attr, string name)
    {
        // 属性の named argument から string 値を取り出す共通ヘルパー
        // Shared helper to read a string value from a named attribute argument
        var value = attr.NamedArguments.FirstOrDefault(a => a.Key == name).Value.Value;
        return value as string;
    }

    private static Location? GetLocation(ISymbol symbol)
    {
        // 診断位置は先頭 Location を優先して使う
        // Prefer the first symbol location when reporting diagnostics
        return symbol.Locations.Length > 0 ? symbol.Locations[0] : null;
    }

    private static string GetAttributeDisplayName(AttributeData attr)
    {
        // 診断メッセージ向けに Attribute 接尾辞を外した表示名を返す
        // Return a display name without the Attribute suffix for diagnostics
        var name = attr.AttributeClass?.Name ?? "Attribute";
        return name.EndsWith("Attribute", StringComparison.Ordinal)
            ? name.Substring(0, name.Length - "Attribute".Length)
            : name;
    }

    private static bool IsFilterAttribute(AttributeData attr)
    {
        // generic な [Filter<T>] だけをクラス属性の列挙から見分ける
        // Identify only generic [Filter<T>] attributes among class attributes
        return attr.AttributeClass.HasFullyQualifiedMetadataName(FilterAttributeName);
    }

    private static int GetFilterOrder(AttributeData attr)
    {
        // FilterAttribute.Order を読み取り、未指定時は 0 扱いにする
        // Read FilterAttribute.Order and default to 0 when it is omitted
        var namedArg = attr.NamedArguments.FirstOrDefault(static a => a.Key == "Order");
        if (namedArg.Value.Value is int order)
        {
            return order;
        }

        return 0;
    }

    private static bool ImplementsInterface(INamedTypeSymbol type, string interfaceFullName)
    {
        // フィルター検証用に指定インターフェイス実装の有無を調べる
        // Check whether the type implements the specified interface for filter validation
        return type.AllInterfaces.Any(i => i.HasFullyQualifiedMetadataName(interfaceFullName));
    }

    private static bool ImplementsInterfaceMember(INamedTypeSymbol type, IMethodSymbol method)
    {
        return type.AllInterfaces
            .SelectMany(static i => i.GetMembers())
            .Any(m => SymbolEqualityComparer.Default.Equals(type.FindImplementationForInterfaceMember(m), method));
    }

    private static bool HasAccessibleParameterlessConstructor(INamedTypeSymbol type, INamedTypeSymbol within, Compilation compilation)
    {
        // 生成箇所（within = Lambda クラス）から呼べる引数なしコンストラクタがあるかを判定
        // public 固定ではなく、実際に new できるか（同一アセンブリ internal や in-class private 等）で見る
        // Determine whether a parameterless constructor callable from the generation site (within = Lambda class) exists
        // Judged by actual constructability (same-assembly internal, in-class private, etc.), not a fixed public rule
        var hasRequiredMembers = type.HasRequiredMembers();
        return type.InstanceConstructors.Any(c =>
            (c.Parameters.Length == 0) && compilation.IsSymbolAccessibleWithin(c, within) &&
            (!hasRequiredMembers || c.HasAttribute(SetsRequiredMembersAttributeName)));
    }

    private static bool IsHandlerAttribute(AttributeData attr) =>
        attr.AttributeClass.HasFullyQualifiedMetadataName(HttpApiAttributeName) ||
        attr.AttributeClass.HasFullyQualifiedMetadataName(FunctionUrlAttributeName) ||
        attr.AttributeClass.HasFullyQualifiedMetadataName(HttpApiAuthorizerAttributeName) ||
        attr.AttributeClass.HasFullyQualifiedMetadataName(EventAttributeName);

    private static bool IsImplementing(ITypeSymbol type, string interfaceName)
    {
        return type.HasFullyQualifiedMetadataName(interfaceName) ||
               type.AllInterfaces.Any(i => i.HasFullyQualifiedMetadataName(interfaceName));
    }

    private static bool HasBindingAttribute(AttributeData attr)
    {
        // パラメータ binding として扱う属性群かどうかをまとめて判定
        // Determine whether the attribute belongs to the supported parameter-binding set
        var attrClass = attr.AttributeClass;
        return attrClass.HasFullyQualifiedMetadataName(FromBodyAttributeName) ||
               attrClass.HasFullyQualifiedMetadataName(FromQueryAttributeName) ||
               attrClass.HasFullyQualifiedMetadataName(FromHeaderAttributeName) ||
               attrClass.HasFullyQualifiedMetadataName(FromRouteAttributeName) ||
               attrClass.HasFullyQualifiedMetadataName(FromServicesAttributeName) ||
               attrClass.HasFullyQualifiedMetadataName(FromAuthorizerAttributeName) ||
               attrClass.HasFullyQualifiedMetadataName(FromCookieAttributeName);
    }

    private static string GetConverterMethod(ITypeSymbol type)
    {
        // 配列 / Nullable<T> をほどいた最終型に対して StringConverter のメソッド名を決める
        // Resolve the StringConverter method name for the final type after unwrapping arrays / Nullable<T>
        if (type is IArrayTypeSymbol arr)
        {
            return GetConverterMethod(arr.ElementType);
        }

        if ((type is INamedTypeSymbol named) && (named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T))
        {
            return GetConverterMethod(named.TypeArguments[0]);
        }

        var fullName = type.ToDisplayString();
        return fullName switch
        {
            "bool" or "System.Boolean" => "TryToBoolean",
            "byte" or "System.Byte" => "TryToByte",
            "sbyte" or "System.SByte" => "TryToSByte",
            "short" or "System.Int16" => "TryToInt16",
            "ushort" or "System.UInt16" => "TryToUInt16",
            "int" or "System.Int32" => "TryToInt32",
            "uint" or "System.UInt32" => "TryToUInt32",
            "long" or "System.Int64" => "TryToInt64",
            "ulong" or "System.UInt64" => "TryToUInt64",
            "float" or "System.Single" => "TryToSingle",
            "double" or "System.Double" => "TryToDouble",
            "decimal" or "System.Decimal" => "TryToDecimal",
            "char" or "System.Char" => "TryToChar",
            "System.DateTime" => "TryToDateTime",
            "System.DateTimeOffset" => "TryToDateTimeOffset",
            "System.DateOnly" => "TryToDateOnly",
            "System.TimeOnly" => "TryToTimeOnly",
            "System.TimeSpan" => "TryToTimeSpan",
            "System.Guid" => "TryToGuid",
            "string" or "System.String" => string.Empty,
            _ when type.TypeKind == TypeKind.Enum => "TryToEnum",
            _ => string.Empty
        };
    }

    private static TypeRefModel MakeTypeRef(ITypeSymbol type)
    {
        // Nullable<T> / 配列を再帰的に表現できる TypeRefModel へ正規化する
        // Normalize the Roslyn type into a recursive TypeRefModel that can represent Nullable<T> and arrays
        var isNullable = false;
        TypeRefModel? underlyingType = null;
        var isReferenceType = type.IsReferenceType;
        var isNullableReferenceType = isReferenceType && (type.NullableAnnotation == NullableAnnotation.Annotated);

        if ((type is INamedTypeSymbol namedType) &&
            (namedType.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T))
        {
            isNullable = true;
            underlyingType = MakeTypeRef(namedType.TypeArguments[0]);
        }

        var fullName = type.ToDisplayString(SymbolDisplayFormats.FullyQualifiedNullable);
        var nonNullableFullName = type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(SymbolDisplayFormats.FullyQualifiedNullable);

        if (type is IArrayTypeSymbol arr)
        {
            return new TypeRefModel(
                fullName,
                nonNullableFullName,
                true,
                MakeTypeRef(arr.ElementType),
                false,
                null,
                true,
                false);
        }

        return new TypeRefModel(
            fullName,
            nonNullableFullName,
            false,
            null,
            isNullable,
            underlyingType,
            isReferenceType,
            isNullableReferenceType);
    }
}
