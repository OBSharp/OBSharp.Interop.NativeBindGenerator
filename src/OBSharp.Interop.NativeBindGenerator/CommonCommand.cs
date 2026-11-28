using System.CommandLine;
using System.CommandLine.Parsing;

using ClangSharp.Interop;


namespace OBSharp.Interop.NativeBindGenerator;

/// <summary>
/// 子命令基类：建立 <see cref="Command"/>、挂上选项、把解析结果交给子类执行。
/// </summary>
/// <remarks>
/// 子命令只需声明自己的名字与选项类型，以及一小段执行逻辑；
/// 选项的声明方式与解析顺序统一由 <typeparamref name="TOptions"/> 决定，这里不做特判。
/// </remarks>
public abstract class CommonCommand<TOptions>
    where TOptions : ICommandOptions<TOptions>, IHeaderOptions
{
    protected abstract string Name { get; }

    protected virtual string? Description { get; }

    internal Command Build()
    {
        Command command = new(Name, Description)
        {
            TreatUnmatchedTokensAsErrors = false,
        };
        // 静态抽象接口成员只能经类型参数分派（CS8926）：写 TOptions.ConfigureOptions()
        // 会静态解析到 GenerationOptions 上的那个方法，派生类型追加的选项因此全部丢失。
        foreach (Option option in TOptions.ConfigureOptions())
            command.Options.Add(option);

        command.SetAction(ExecuteAsync);
        return command;
    }

    protected abstract Task<int> ExecuteAsync(TOptions options, string[] passthroughArguments, CancellationToken cancellationToken);

    protected virtual Task<int> ExecuteAsync(ParseResult parseResult, CancellationToken cancellationToken)
        => ExecuteAsync(TOptions.ParseOptions(parseResult), ExtractPassthroughArguments(parseResult), cancellationToken);

    private static string[] ExtractPassthroughArguments(ParseResult parseResult)
    {
        var tokens = parseResult.Tokens;
        int boundary = -1;
        for (int i = 0; i < tokens.Count; i++)
        {
            if (tokens[i].Type is TokenType.DoubleDash)
                boundary = i;
        }

        // 以最后一个 `--` 为界：第一个之后的都算参数内容，与常见命令行解释一致
        if (boundary < 0 || boundary == tokens.Count - 1)
            return [];

        return [.. tokens.Skip(boundary + 1).Select(token => token.Value)];
    }


    protected static CXTranslationUnit CreateUnit(CXIndex index, FileInfo source, string[] passthroughArguments)
    {
        CXTranslationUnit unit = CXTranslationUnit.Parse(
            index,
            source.FullName,
            [.. passthroughArguments],
            default,
            CXTranslationUnit_Flags.CXTranslationUnit_SkipFunctionBodies);

        if (unit.Handle == IntPtr.Zero)
            throw new InvalidOperationException("libclang 无法创建翻译单元，请检查 -- 之后的 clang 参数");

        return unit;
    }
}
