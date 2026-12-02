using ClangSharp.Interop;

namespace OBSharp.Interop.NativeBindGenerator.C;

/// <summary>
/// 纯 C 流程：直接解析 C 头文件并生成 C# 绑定。
/// </summary>
/// <remarks>
/// 适用于 <c>extern "C"</c> 导出或 <c>__declspec(dllexport)</c> 标注的 C 接口：
/// 不做 native 侧转发，<c>LibraryImport</c> 直接指向被绑定的库。
/// </remarks>
public sealed class CCommand : CommonCommand<CCommandOptions>
{
    protected override string Name => "c";

    protected override string? Description => "直接解析 C 头文件生成 C# 绑定，不生成原生转发层。";

    protected override Task<int> ExecuteAsync(CCommandOptions options, string[] passthroughArguments, CancellationToken cancellationToken)
    {
        LibClangLoader.Ensure();

        // 常量只应从用户头文件收集，避免把标准库与系统头里的常量当成导出候选
        CBindingGenerator generator = new(options)
        {
            SourceFiles = options.Headers,
            // 系统头里的声明属于外部库（调用方用 -isystem 划出边界），导出函数与类型都不归本趟
            ExcludeSystemHeaders = options.ExcludeSystemHeaders,
        };

        var staging = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "nbg-" + Guid.NewGuid().ToString("N")));
        try
        {
            FileInfo source = new(Path.Combine(staging.FullName, "src.c"));
            options.CreateSource(source);

            using var index = CXIndex.Create(false, false);

            using var unit = CreateUnit(index, source, passthroughArguments);

            generator.Invoke(unit);
        }
        finally
        {
            staging.Delete(true);
        }

        return Task.FromResult(0);
    }
}