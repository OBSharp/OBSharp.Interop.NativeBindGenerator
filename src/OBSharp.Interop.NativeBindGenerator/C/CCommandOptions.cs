using System.CommandLine;

namespace OBSharp.Interop.NativeBindGenerator.C;

/// <summary>
/// 纯 C 流程的选项：只有共享参数，没有 shim 相关项。
/// </summary>
/// <remarks>
/// C 流程不生成 native shim，因此 <c>--native-output</c>、<c>--native-name</c>、
/// <c>--export-prefix</c>、<c>--write-marshaller</c> 等一律不出现。
/// </remarks>
public sealed partial record class CCommandOptions(
    IReadOnlyList<FileInfo> Headers,
    string StringMarshallerName,
    string ReturnStringMarshallerName,
    string Utf16StringMarshallerName,
    string ReturnUtf16StringMarshallerName,
    bool FourByteBoolean,
    string SafeHandleBaseType,

    string? NativeTypeNameAttributeName,
    Dictionary<string, string> TypeMap,
    string LibraryName,
    FileInfo? LibraryManifest,
    DirectoryInfo TypeDefinitionOutput,
    DirectoryInfo NativeMethodOutput,
    DirectoryInfo ManagedMethodOutput,
    DirectoryInfo ConstantOutput,
    string? NameSpace,
    string NativeMethodAccessibility,
    string DefaultNativeMethodsClassName,
    IReadOnlyList<string> TrimPrefixes,
    bool ExcludeSystemHeaders,
    IReadOnlyList<string> ExternalTrimPrefixes,
    IReadOnlyList<string> ExcludeSymbols,
    IReadOnlyList<string> Keywords,
    int MethodsPerFile,
    bool Quiet
) : ICommandOptions<CCommandOptions>, ICBindingGeneratorOptions, IHeaderOptions
{
    public static CCommandOptions ParseOptions(ParseResult parseResult)
    {
        return new(
            parseResult.GetRequiredValue(HeaderOption),
            parseResult.GetRequiredValue(StringMarshallerNameOption),
            parseResult.GetRequiredValue(ReturnStringMarshallerNameOption),
            parseResult.GetRequiredValue(Utf16StringMarshallerNameOption),
            parseResult.GetRequiredValue(ReturnUtf16StringMarshallerNameOption),
            parseResult.GetValue(FourByteBooleanOption),
            parseResult.GetRequiredValue(SafeHandleBaseTypeOption),

            parseResult.GetValue(NativeTypeNameAttributeNameOption),
            parseResult.GetRequiredValue(TypeMapOption),
            parseResult.GetRequiredValue(LibraryNameOption),
            parseResult.GetValue(LibraryManifestOption),
            parseResult.GetRequiredValue(TypeDefinitionOutputOption),
            parseResult.GetRequiredValue(NativeMethodOutputOption),
            parseResult.GetRequiredValue(ManagedMethodOutputOption),
            parseResult.GetRequiredValue(ConstantOutputOption),
            parseResult.GetValue(NamespaceOption),
            parseResult.GetRequiredValue(NativeMethodAccessibilityOption),
            parseResult.GetRequiredValue(DefaultNativeMethodsClassNameOption),
            parseResult.GetRequiredValue(TrimPrefixesOption),
            parseResult.GetValue(ExcludeSystemHeadersOption),
            parseResult.GetRequiredValue(ExternalTrimPrefixesOption),
            parseResult.GetRequiredValue(ExcludeSymbolsOption),
            parseResult.GetRequiredValue(KeywordsOption),
            parseResult.GetValue(MethodsPerFileOption),
            parseResult.GetValue(QuietOption)
        );
    }

}