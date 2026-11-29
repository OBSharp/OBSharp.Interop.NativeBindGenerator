using ClangSharp.Interop;

using OBSharp.Interop.NativeBindGenerator.C;

namespace OBSharp.Interop.NativeBindGenerator.Cpp;

public closed class CppBaseCommand<TOptions, TGenerator> : CommonCommand<TOptions>
    where TOptions : ICommandOptions<TOptions>, ICBindingGeneratorOptions, ICppShimGeneratorOptions, IHeaderOptions
    where TGenerator : CppShimGenerator
{
    protected abstract TGenerator CreateGenerator(TOptions options, string[] passthroughArguments);
    protected abstract CBindingGenerator CreateGenerator(TOptions options, FileInfo manifest);
    protected override Task<int> ExecuteAsync(TOptions options, string[] passthroughArguments, CancellationToken cancellationToken)
    {
        LibClangLoader.Ensure();
        // 常量只应从用户头文件与 shim 头文件收集，避免标准库与转换头里的常量混入。
        // SourceFiles 是 init 属性、构造时固定，因此扫描与解析共用同一个实例
        TGenerator shim = CreateGenerator(options, passthroughArguments);

        var staging = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "nbg-" + Guid.NewGuid().ToString("N")));
        try
        {
            FileInfo source = new(Path.Combine(staging.FullName, "src.cpp"));
            options.CreateSource(source);

            using var index = CXIndex.Create(false, false);

            using var unit1 = CreateUnit(index, source, passthroughArguments);

            if (ReportErrors(unit1))
                throw new InvalidOperationException("clang 解析头文件时出现错误，已中止生成");

            // cursor 的生命周期绑定在翻译单元上，发现必须在其释放前完成
            List<CXCursor> declarations = CppShimGenerator.CollectTopLevel(unit1);
            shim.DiscoverTypes(declarations);
            shim.DiscoverMembers(declarations);

            shim.WriteOutputs();

            // 清单优先级：命令行显式给的 --library-manifest 最高，没给才用 shim 自己写在
            // native 产物目录下的那份；两者都没有时，绑定会回退到 --library-name
            FileInfo manifest = options.LibraryManifest ?? options.ResolveLibraryManifest();

            string headerName = options.NativeName + ".h";
            // shim 头文件里含 extern "C" 与 C++ 类型注释，必须以 C++ 方式解析
            source = new(Path.Combine(staging.FullName, "shim.cpp"));
            using (var writer = source.CreateText())
            {
                writer.WriteLine("#include \"" + Path.Combine(options.NativeOutput.FullName, headerName).Replace('\\', '/') + "\"");
            }

            using var unit2 = CreateUnit(index, source, passthroughArguments);
            CBindingGenerator generator = CreateGenerator(options, manifest);
            generator.Invoke(unit2);
        }
        finally
        {
            staging.Delete(true);
        }

        return Task.FromResult(0);
    }

    protected static bool ReportErrors(CXTranslationUnit unit)
    {
        bool hasError = false;
        uint count = unit.NumDiagnostics;
        for (uint i = 0; i < count; i++)
        {
            using CXDiagnostic diagnostic = unit.GetDiagnostic(i);
            if (diagnostic.Severity is CXDiagnosticSeverity.CXDiagnostic_Error or CXDiagnosticSeverity.CXDiagnostic_Fatal)
            {
                hasError = true;
                Console.Error.WriteLine(diagnostic.Format(CXDiagnosticDisplayOptions.CXDiagnostic_DisplaySourceLocation));
            }
        }

        return hasError;
    }
}