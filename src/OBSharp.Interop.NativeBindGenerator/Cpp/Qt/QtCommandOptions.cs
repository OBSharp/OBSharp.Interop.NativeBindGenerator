using System.CommandLine;

using static OBSharp.Interop.NativeBindGenerator.C.CCommandOptions;
using static OBSharp.Interop.NativeBindGenerator.Cpp.CppCommandOptions;

namespace OBSharp.Interop.NativeBindGenerator.Cpp.Qt;

/// <summary>
/// Qt 流程的选项：C++ shim 参数之上再追加 Qt 特化的三项。
/// </summary>
/// <remarks>
/// 同时实现 <see cref="IQTShimGeneratorOptions"/> 与 <see cref="IQtCBindingGeneratorOptions"/>，
/// 两个生成器因此都直接读这份记录，不必各自再构造一份选项实体。
/// </remarks>
public sealed partial record class QtCommandOptions(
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
    string LibraryManifestOutputName,
    string ConnectionTypeName,
    string DisconnectFunctionName,
    bool UseDeleteLater
) : ICommandOptions<QtCommandOptions>, ICppShimGeneratorOptions, IQTShimGeneratorOptions, IQtCBindingGeneratorOptions, IHeaderOptions
{
    public static QtCommandOptions ParseOptions(ParseResult parseResult)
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
            parseResult.GetRequiredValue(LibraryManifestOutputNameOption),
            parseResult.GetRequiredValue(ConnectionTypeNameOption),
            parseResult.GetRequiredValue(DisconnectFunctionNameOption),
            parseResult.GetValue(UseDeleteLaterOption)
        );
    }
}