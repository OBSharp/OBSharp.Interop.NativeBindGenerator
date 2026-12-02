namespace OBSharp.Interop.NativeBindGenerator.Cpp;

/// <summary>
/// <see cref="CppShimGenerator"/> 读取的参数。
/// </summary>
/// <remarks>
/// 由命令选项记录直接实现，生成器因此不必再收一份等价的实体对象。
/// </remarks>
public interface ICppShimGeneratorOptions
{
    /// <summary>
    /// 要扫描的头文件；临时翻译单元按此顺序包含它们。
    /// </summary>
    IReadOnlyList<FileInfo> Headers { get; }

    /// <summary>
    /// native 产物目录：shim 头文件、实现、PCH 与 CMake 清单都写在这里。
    /// </summary>
    DirectoryInfo NativeOutput { get; }

    /// <summary>
    /// 产物基名，<c>cpp_shim</c> 会产出 <c>cpp_shim.h</c> / <c>cpp_shim.cpp</c> / <c>cpp_shim.pch.h</c>。
    /// </summary>
    string NativeName { get; }

    /// <summary>
    /// C 侧句柄类型名与导出符号的前缀。
    /// </summary>
    string ExportPrefix { get; }

    /// <summary>
    /// 是否写出转换头文件 <c>cpp_shim_marshal.hpp</c>。
    /// </summary>
    bool WriteMarshaller { get; }

    /// <summary>
    /// 单个共享库的最大导出符号数；超出后拆成多个库。
    /// </summary>
    int MaxExportsPerLibrary { get; }

    /// <summary>
    /// 每个实现文件包含的导出数上限。
    /// </summary>
    int MaxExportsPerSource { get; }

    /// <summary>
    /// 导出符号到所属库名的映射清单文件名，写在 <see cref="NativeOutput"/> 目录下。
    /// </summary>
    /// <remarks>
    /// 生成器自己写这份清单，C# 绑定生成器再读它来给出每个函数的 <c>LibraryImport</c> 库名。
    /// </remarks>
    string LibraryManifestOutputName { get; }

    /// <summary>
    /// PCH 与实现文件 preamble 里的 <c>#include</c> 是否改写成相对 native 产物目录的形式。
    /// </summary>
    bool RelativeIncludes { get; }

    /// <summary>
    /// 是否不输出进度信息。
    /// </summary>
    bool Quiet { get; }
}

public static class CppShimGeneratorOptionsExtensions
{
    extension(ICppShimGeneratorOptions options)
    {
        /// <summary>
        /// 符号归属清单的完整路径，供 C# 绑定生成器读取。
        /// </summary>
        public FileInfo ResolveLibraryManifest()
            => new(Path.Combine(options.NativeOutput.FullName, options.LibraryManifestOutputName));
    }
}