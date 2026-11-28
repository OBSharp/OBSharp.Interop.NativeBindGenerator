using System.CommandLine;

using OBSharp.Interop.NativeBindGenerator.C;

namespace OBSharp.Interop.NativeBindGenerator.Cpp;

/// <summary>
/// <see cref="CppCommandOptions"/> 的命令行选项声明。
/// </summary>
/// <remarks>
/// 共享的绑定参数在 <see cref="CCommandOptions"/> 里声明，这里只补 shim 才能用到的那些；
/// 顺序决定 <c>--help</c> 里的显示次序。
/// </remarks>
public sealed partial record class CppCommandOptions
{
    public static Option<FileInfo[]> HeaderOption => CCommandOptions.HeaderOption;

    public static Option<DirectoryInfo[]> HeaderDirectoryOption => CCommandOptions.HeaderDirectoryOption;

    public static Option<string[]> HeaderExcludeOption => CCommandOptions.HeaderExcludeOption;

    public static Option<string> StringMarshallerNameOption => CCommandOptions.StringMarshallerNameOption;

    public static Option<string> ReturnStringMarshallerNameOption => CCommandOptions.ReturnStringMarshallerNameOption;

    public static Option<bool> FourByteBooleanOption => CCommandOptions.FourByteBooleanOption;

    public static Option<string> SafeHandleMarshallerNameOption => CCommandOptions.SafeHandleMarshallerNameOption;

    public static Option<string?> NativeTypeNameAttributeNameOption => CCommandOptions.NativeTypeNameAttributeNameOption;

    public static Option<Dictionary<string, string>> TypeMapOption => CCommandOptions.TypeMapOption;

    public static Option<string> LibraryNameOption => CCommandOptions.LibraryNameOption;

    public static Option<FileInfo?> LibraryManifestOption => CCommandOptions.LibraryManifestOption;

    public static Option<DirectoryInfo> TypeDefineOutputOption => CCommandOptions.TypeDefineOutputOption;

    public static Option<DirectoryInfo> NativeMethodOutputOption => CCommandOptions.NativeMethodOutputOption;

    public static Option<DirectoryInfo> ManagedMethodOutputOption => CCommandOptions.ManagedMethodOutputOption;

    public static Option<DirectoryInfo> ConstantOutputOption => CCommandOptions.ConstantOutputOption;

    public static Option<string> NamespaceOption => CCommandOptions.NamespaceOption;

    public static Option<string> NativeMethodAccessibilityOption => CCommandOptions.NativeMethodAccessibilityOption;

    public static Option<string> DefaultNativeMethodsClassNameOption => CCommandOptions.DefaultNativeMethodsClassNameOption;

    public static Option<string[]> TrimPrefixesOption => CCommandOptions.TrimPrefixesOption;

    public static Option<string[]> KeywordsOption => CCommandOptions.KeywordsOption;

    public static Option<int> MethodsPerFileOption => CCommandOptions.MethodsPerFileOption;

    public static Option<bool> QuietOption => CCommandOptions.QuietOption;

    public static Option<string> NativeNameOption { get; } = new("--native-name")
    {
        Description = "native 产物基名；产出 <基名>.h / <基名>.cpp / <基名>.pch.h",
        DefaultValueFactory = _ => "cpp_shim",
    };

    public static Option<DirectoryInfo> NativeOutputOption { get; } = new("--native-output")
    {
        Description = "native 产物目录：shim 头文件、实现、PCH 与 CMake 清单都写在这里",
        DefaultValueFactory = _ => new DirectoryInfo(Path.Combine("Generated", "native")),
    };

    public static Option<string> ExportPrefixOption { get; } = new("--export-prefix")
    {
        Description = "C 侧句柄与导出符号的前缀",
        DefaultValueFactory = _ => "cpp_shim",
    };

    public static Option<int> MaxExportsPerLibraryOption { get; } = new("--max-exports-per-library")
    {
        Description = "每个共享库的最大导出符号数；PE 导出表上限为 65535",
        DefaultValueFactory = _ => 0xFFFF,
    };

    public static Option<int> MaxExportsPerSourceOption { get; } = new("--max-exports-per-source")
    {
        Description = "每个实现文件的最大导出数",
        DefaultValueFactory = _ => 4096,
    };

    public static Option<bool> WriteMarshallerOption { get; } = new("--write-marshaller")
    {
        Description = "是否写出转换头文件；同一项目分批生成时置为 false 以避免重复",
        DefaultValueFactory = _ => true,
    };

    public static Option<bool> RelativeIncludesOption { get; } = new("--relative-includes")
    {
        Description = "PCH 与实现文件的 #include 改写为相对 native 产物目录的形式，便于编译缓存跨机器复用；默认关闭",
        DefaultValueFactory = _ => false,
    };

    public static Option<string> LibraryManifestFileNameOption { get; } = new("--library-manifest-file-name")
    {
        Description = "导出符号到所属库名的映射清单文件名，写在 --native-output 目录下",
        DefaultValueFactory = _ => "cpp_shim_libraries.txt",
    };

    public static IEnumerable<Option> ConfigureOptions()
    {
        foreach (Option option in CCommandOptions.ConfigureOptions())
            yield return option;

        yield return NativeNameOption;
        yield return NativeOutputOption;
        yield return ExportPrefixOption;
        yield return MaxExportsPerLibraryOption;
        yield return MaxExportsPerSourceOption;
        yield return WriteMarshallerOption;
        yield return RelativeIncludesOption;
        yield return LibraryManifestFileNameOption;
    }
}


