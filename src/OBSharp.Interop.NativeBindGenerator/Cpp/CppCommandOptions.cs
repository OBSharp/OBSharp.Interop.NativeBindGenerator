using System.CommandLine;

using OBSharp.Interop.NativeBindGenerator.C;
using static OBSharp.Interop.NativeBindGenerator.C.CCommandOptions;

namespace OBSharp.Interop.NativeBindGenerator.Cpp;

/// <summary>
/// C++ 流程的选项：共享绑定参数之上追加 native shim 相关的参数。
/// </summary>
/// <remarks>
/// 这份记录同时是 <see cref="CppShimGenerator"/> 与 <see cref="CBindingGenerator"/> 的输入：
/// 生成器直接读它的属性，不再额外构造一份等价的选项实体。
/// shim 只有 <c>cpp</c> / <c>qt</c> 才会生成，因此产物目录、产物基名、导出前缀等只在这里出现。
/// </remarks>
public sealed partial record class CppCommandOptions(
    IReadOnlyList<FileInfo> Headers,
    string StringMarshallerName,
    string ReturnStringMarshallerName,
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
    IReadOnlyList<string> Keywords,
    int MethodsPerFile,
    bool Quiet,
    string NativeName,
    DirectoryInfo NativeOutput,
    string ExportPrefix,
    int MaxExportsPerLibrary,
    int MaxExportsPerSource,
    bool WriteMarshaller,
    bool RelativeIncludes,
    string LibraryManifestOutputName
) : ICommandOptions<CppCommandOptions>, ICBindingGeneratorOptions, ICppShimGeneratorOptions, IHeaderOptions
{
    public static CppCommandOptions ParseOptions(ParseResult parseResult)
    {
        return new(
            IHeaderOptions.HeaderPaths(
                parseResult.GetRequiredValue(HeaderOption),
                parseResult.GetRequiredValue(HeaderDirectoryOption),
                parseResult.GetRequiredValue(HeaderExcludeOption)),
            parseResult.GetRequiredValue(StringMarshallerNameOption),
            parseResult.GetRequiredValue(ReturnStringMarshallerNameOption),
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
            parseResult.GetRequiredValue(KeywordsOption),
            parseResult.GetValue(MethodsPerFileOption),
            parseResult.GetValue(QuietOption),
            parseResult.GetRequiredValue(NativeNameOption),
            parseResult.GetRequiredValue(NativeOutputOption),
            parseResult.GetRequiredValue(ExportPrefixOption),
            parseResult.GetValue(MaxExportsPerLibraryOption),
            parseResult.GetValue(MaxExportsPerSourceOption),
            parseResult.GetValue(WriteMarshallerOption),
            parseResult.GetValue(RelativeIncludesOption),
            parseResult.GetRequiredValue(LibraryManifestOutputNameOption)
        );
    }
}
