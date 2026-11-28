using System.CommandLine;

namespace OBSharp.Interop.NativeBindGenerator.Cpp.Qt;

/// <summary>
/// <see cref="QtCommandOptions"/> 的命令行选项声明。
/// </summary>
/// <remarks>
/// C++ shim 的选项复用 <see cref="CppCommandOptions"/> 的实例，这里只追加 Qt 独有的三项；
/// 复用同一批 <see cref="Option"/> 实例，两个命令的帮助文本与默认值因此不会分叉。
/// </remarks>
public sealed partial record class QtCommandOptions
{
    public static Option<FileInfo[]> HeaderOption { get; } = CppCommandOptions.HeaderOption;

    public static Option<DirectoryInfo[]> HeaderDirectoryOption { get; } = CppCommandOptions.HeaderDirectoryOption;

    public static Option<string[]> HeaderExcludeOption { get; } = CppCommandOptions.HeaderExcludeOption;

    public static Option<string> StringMarshallerNameOption { get; } = CppCommandOptions.StringMarshallerNameOption;

    public static Option<string> ReturnStringMarshallerNameOption { get; } = CppCommandOptions.ReturnStringMarshallerNameOption;

    public static Option<bool> FourByteBooleanOption { get; } = CppCommandOptions.FourByteBooleanOption;

    public static Option<string> SafeHandleMarshallerNameOption { get; } = CppCommandOptions.SafeHandleMarshallerNameOption;

    public static Option<string?> NativeTypeNameAttributeNameOption { get; } = CppCommandOptions.NativeTypeNameAttributeNameOption;

    public static Option<Dictionary<string, string>> TypeMapOption { get; } = CppCommandOptions.TypeMapOption;

    public static Option<string> LibraryNameOption { get; } = CppCommandOptions.LibraryNameOption;

    public static Option<FileInfo?> LibraryManifestOption { get; } = CppCommandOptions.LibraryManifestOption;

    public static Option<DirectoryInfo> TypeDefineOutputOption { get; } = CppCommandOptions.TypeDefineOutputOption;

    public static Option<DirectoryInfo> NativeMethodOutputOption { get; } = CppCommandOptions.NativeMethodOutputOption;

    public static Option<DirectoryInfo> ManagedMethodOutputOption { get; } = CppCommandOptions.ManagedMethodOutputOption;

    public static Option<DirectoryInfo> ConstantOutputOption { get; } = CppCommandOptions.ConstantOutputOption;

    public static Option<string> NamespaceOption { get; } = CppCommandOptions.NamespaceOption;

    public static Option<string> NativeMethodAccessibilityOption { get; } = CppCommandOptions.NativeMethodAccessibilityOption;

    public static Option<string> DefaultNativeMethodsClassNameOption { get; } = CppCommandOptions.DefaultNativeMethodsClassNameOption;

    public static Option<string[]> TrimPrefixesOption { get; } = CppCommandOptions.TrimPrefixesOption;

    public static Option<string[]> KeywordsOption { get; } = CppCommandOptions.KeywordsOption;

    public static Option<int> MethodsPerFileOption { get; } = CppCommandOptions.MethodsPerFileOption;

    public static Option<bool> QuietOption { get; } = CppCommandOptions.QuietOption;

    public static Option<string> NativeNameOption { get; } = CppCommandOptions.NativeNameOption;

    public static Option<DirectoryInfo> NativeOutputOption { get; } = CppCommandOptions.NativeOutputOption;

    public static Option<string> ExportPrefixOption { get; } = CppCommandOptions.ExportPrefixOption;

    public static Option<int> MaxExportsPerLibraryOption { get; } = CppCommandOptions.MaxExportsPerLibraryOption;

    public static Option<int> MaxExportsPerSourceOption { get; } = CppCommandOptions.MaxExportsPerSourceOption;

    public static Option<bool> WriteMarshallerOption { get; } = CppCommandOptions.WriteMarshallerOption;

    public static Option<bool> RelativeIncludesOption { get; } = CppCommandOptions.RelativeIncludesOption;

    public static Option<string> LibraryManifestFileNameOption { get; } = CppCommandOptions.LibraryManifestFileNameOption;

    public static Option<string> ConnectionTypeNameOption { get; } = new("--connection-type-name")
    {
        Description = "信号连接句柄的 C 侧类型名",
        DefaultValueFactory = _ => "qt_shim_connection",
    };

    public static Option<string> DisconnectFunctionNameOption { get; } = new("--disconnect-function-name")
    {
        Description = "断开信号连接并释放句柄的函数名",
        DefaultValueFactory = _ => "qt_shim_disconnect",
    };

    public static Option<bool> UseDeleteLaterOption { get; } = new("--use-delete-later")
    {
        Description = "QObject 派生类型是否用 deleteLater 释放；关闭后回退为 delete",
        DefaultValueFactory = _ => true,
    };

    public static IEnumerable<Option> ConfigureOptions()
    {
        foreach (Option option in CppCommandOptions.ConfigureOptions())
            yield return option;

        yield return ConnectionTypeNameOption;
        yield return DisconnectFunctionNameOption;
        yield return UseDeleteLaterOption;
    }
}


