using OBSharp.Interop.NativeBindGenerator.C;

namespace OBSharp.Interop.NativeBindGenerator.Cpp;

/// <summary>
/// C++ 流程：先为 C++ 类生成 extern "C" 导出层，再据此生成 C# 绑定。
/// </summary>
/// <remarks>
/// 完整链路为 <see cref="CppShimGenerator"/> 产出 shim 头文件与实现 →
/// 重新解析 shim 头文件 → <see cref="CBindingGenerator"/> 生成绑定 → <see cref="Wrap.CSharpWrapGenerator"/> 生成封装。
/// </remarks>
public sealed class CppCommand : CppBaseCommand<CppCommandOptions, CppShimGenerator>
{
    protected override string Name => "cpp";

    protected override string? Description => "为 C++ 类生成 C 导出层，并根据该导出层生成 C# 绑定。";

    protected override CppShimGenerator CreateGenerator(CppCommandOptions options, string[] passthroughArguments)
        => new(options, passthroughArguments)
        {
            SourceFiles = options.Headers,
        };

    protected override CBindingGenerator CreateGenerator(CppCommandOptions options, FileInfo manifest)
        => new(options with
        {
            LibraryManifest = manifest
        })
        {
            SourceFiles = options.Headers
        };
}