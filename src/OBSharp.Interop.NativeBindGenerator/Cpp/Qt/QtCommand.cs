using OBSharp.Interop.NativeBindGenerator.C;

namespace OBSharp.Interop.NativeBindGenerator.Cpp.Qt;

/// <summary>
/// Qt 流程：在 C++ 导出层的基础上追加 Qt 特化，再生成 C# 绑定。
/// </summary>
/// <remarks>
/// 与 <see cref="CppCommand"/> 的区别全部由 <see cref="QTShimGenerator"/> 与
/// <see cref="QtCBindingGenerator"/> 承担：信号转为连接导出、<c>QString</c> 走 UTF-8 借用、
/// <c>QObject</c> 用 <c>deleteLater</c> 释放、过滤元对象成员。
/// </remarks>
public sealed class QtCommand : CppBaseCommand<QtCommandOptions, QTShimGenerator>
{
    protected override string Name => "qt";

    protected override string? Description => "为 Qt 类生成 C 导出层与 C# 绑定，并处理信号连接、QString 借用与 QObject 生命周期。";

    protected override QTShimGenerator CreateGenerator(QtCommandOptions options, string[] passthroughArguments)
        => new(options, passthroughArguments)
        {
            SourceFiles = options.Headers,
        };

    protected override CBindingGenerator CreateGenerator(QtCommandOptions options, FileInfo manifest)
        => new QtCBindingGenerator(options with
        {
            LibraryManifest = manifest
        })
        {
            SourceFiles = options.Headers
        };
}