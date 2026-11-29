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
    bool FourByteBoolean,
    string SafeHandleMarshallerName,
    string? NativeTypeNameAttributeName,
    Dictionary<string, string> TypeMap,
    string LibraryName,
    FileInfo? LibraryManifest,
    DirectoryInfo TypeDefineOutput,
    DirectoryInfo NativeMethodOutput,
    DirectoryInfo ManagedMethodOutput,
    DirectoryInfo ConstantOutput,
    string? NameSpace,
    string NativeMethodAccessibility,
    string DefaultNativeMethodsClassName,
    IReadOnlyList<string> TrimPrefixes,
    bool ImportSystemHeaders,
    IReadOnlyList<string> ImportTrimPrefixes,
    IReadOnlyList<string> Keywords,
    int MethodsPerFile,
    bool Quiet
) : ICommandOptions<CCommandOptions>, ICBindingGeneratorOptions, IHeaderOptions
{
    public static CCommandOptions ParseOptions(ParseResult parseResult)
    {
        return new(
            IHeaderOptions.HeaderPaths(
                parseResult.GetRequiredValue(HeaderOption),
                parseResult.GetRequiredValue(HeaderDirectoryOption),
                parseResult.GetRequiredValue(HeaderExcludeOption)),
            parseResult.GetRequiredValue(StringMarshallerNameOption),
            parseResult.GetRequiredValue(ReturnStringMarshallerNameOption),
            parseResult.GetValue(FourByteBooleanOption),
            parseResult.GetRequiredValue(SafeHandleMarshallerNameOption),
            parseResult.GetValue(NativeTypeNameAttributeNameOption),
            parseResult.GetRequiredValue(TypeMapOption),
            parseResult.GetRequiredValue(LibraryNameOption),
            parseResult.GetValue(LibraryManifestOption),
            parseResult.GetRequiredValue(TypeDefineOutputOption),
            parseResult.GetRequiredValue(NativeMethodOutputOption),
            parseResult.GetRequiredValue(ManagedMethodOutputOption),
            parseResult.GetRequiredValue(ConstantOutputOption),
            parseResult.GetValue(NamespaceOption),
            parseResult.GetRequiredValue(NativeMethodAccessibilityOption),
            parseResult.GetRequiredValue(DefaultNativeMethodsClassNameOption),
            parseResult.GetRequiredValue(TrimPrefixesOption),
            parseResult.GetValue(ImportSystemHeadersOption),
            parseResult.GetRequiredValue(ImportTrimPrefixesOption),
            parseResult.GetRequiredValue(KeywordsOption),
            parseResult.GetValue(MethodsPerFileOption),
            parseResult.GetValue(QuietOption)
        );
    }

}