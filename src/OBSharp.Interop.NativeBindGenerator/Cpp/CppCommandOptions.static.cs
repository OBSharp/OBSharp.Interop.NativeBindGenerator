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
    public static Option<string> NativeNameOption { get; } = new("--native-name")
    {
        Description = "指定原生 shim 产物的基名，产物文件名为 <基名>.h、<基名>.cpp 与 <基名>.pch.h。",
        DefaultValueFactory = _ => "cpp_shim",
    };

    public static Option<DirectoryInfo> NativeOutputOption { get; } = new("--native-output")
    {
        Description = "指定原生 shim 产物的输出目录，头文件、实现、预编译头与 CMake 清单都写入该目录。",
        DefaultValueFactory = _ => new DirectoryInfo(Path.Combine("Generated", "native")),
    };

    public static Option<string> ExportPrefixOption { get; } = new("--export-prefix")
    {
        Description = "指定 C 侧句柄类型名与导出符号的前缀。",
        DefaultValueFactory = _ => "cpp_shim",
    };

    public static Option<int> MaxExportsPerLibraryOption { get; } = new("--max-exports-per-library")
    {
        Description = "指定单个共享库允许包含的最大导出符号数。PE 导出表的上限为 65535。",
        DefaultValueFactory = _ => 0xFFFF,
    };

    public static Option<int> MaxExportsPerSourceOption { get; } = new("--max-exports-per-source")
    {
        Description = "指定单个实现文件允许包含的最大导出数。",
        DefaultValueFactory = _ => 4096,
    };

    public static Option<bool> WriteMarshallerOption { get; } = new("--write-marshaller")
    {
        Description = "指定是否写出 C 侧转换头文件。同一项目分批生成时应关闭该项，以免重复写出。",
        DefaultValueFactory = _ => true,
    };

    public static Option<bool> RelativeIncludesOption { get; } = new("--relative-includes")
    {
        Description = "指定预编译头与实现文件的 #include 是否改写为相对原生输出目录的形式。改写后编译缓存可以跨目录复用。",
        DefaultValueFactory = _ => false,
    };

    public static Option<string> LibraryManifestOutputNameOption { get; } = new("--library-manifest-output-name")
    {
        Description = "指定导出符号到所属库名的映射清单文件名，该文件写入 --native-output 目录。",
        DefaultValueFactory = _ => "cpp_shim_libraries.txt",
    };

    public static IEnumerable<Option> ConfigureOptions()
    {
        // 显式写类型名：这里的 CppCommandOptions 本身也有 ConfigureOptions，加限定才能取到基类的选项表
        foreach (Option option in CCommandOptions.ConfigureOptions())
            yield return option;

        yield return NativeNameOption;
        yield return NativeOutputOption;
        yield return ExportPrefixOption;
        yield return MaxExportsPerLibraryOption;
        yield return MaxExportsPerSourceOption;
        yield return WriteMarshallerOption;
        yield return RelativeIncludesOption;
        yield return LibraryManifestOutputNameOption;
    }
}
