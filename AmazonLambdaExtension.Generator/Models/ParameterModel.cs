namespace AmazonLambdaExtension.Generator.Models;

internal enum ParameterBindingType
{
    Request,
    Context,
    CancellationToken,
    User,
    FromQuery,
    FromHeader,
    FromRoute,
    FromBody,
    FromServices,
    FromAuthorizer,
    FromCookie
}

internal sealed record ParameterModel(
    string Name,
    TypeRefModel Type,
    ParameterBindingType BindingType,
    string Key,
    string ConverterMethod,
    bool SkipValidation,
    bool HasDefault,
    string? DefaultValueLiteral);

internal static class ParameterModelExtensions
{
    public static bool IsNullableBodyParameter(this ParameterModel param)
        => param.Type.IsNullable || (param.Type.IsReferenceType && param.Type.IsNullableReferenceType);

    // null と比べられない値型か（int や構造体。Nullable<T> は除く）
    // Whether the value type cannot be compared with null (int, struct, and so on, except Nullable<T>)
    public static bool IsNonNullableValueType(this ParameterModel param)
        => !param.Type.IsReferenceType && !param.Type.IsNullable;

    // 値がないときに 400 を返す引数か（配列は空の配列、T? は null、既定値があればそれを渡す）
    // Whether a missing value is a 400 (arrays become empty, T? becomes null, and default values are used)
    public static bool IsRequired(this ParameterModel param)
        => !param.HasDefault && !param.Type.IsArray && !param.Type.IsNullable && !param.Type.IsNullableReferenceType;
}
