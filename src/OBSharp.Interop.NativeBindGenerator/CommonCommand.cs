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
    {
        // `--` 之后的内容原样交给 clang；解析器把它们也当成未匹配 token，所以先按 `--` 划界。
        string[] passthroughArguments = ExtractPassthroughArguments(parseResult);
        if (ExtractUnknownTokens(parseResult, passthroughArguments) is { Length: not 0 } unknownTokens)
        {
            Console.Error.WriteLine("未识别的选项或参数：" + string.Join(' ', unknownTokens));
            Console.Error.WriteLine("可用选项见 --help；要传给 clang 的参数必须放在 -- 之后。");
            return Task.FromResult(1);
        }

        TOptions options = TOptions.ParseOptions(parseResult);
        if (options.Headers.Count is 0)
        {
            Console.Error.WriteLine("必须通过 --header 至少指定一个头文件");
            return Task.FromResult(1);
        }

        return ExecuteAsync(options, passthroughArguments, cancellationToken);
    }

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

    /// <summary>
    /// 从未匹配 token 里去掉 <c>--</c> 之后的透传参数，剩下的就是拼错的选项或多余的参数。
    /// </summary>
    private static string[] ExtractUnknownTokens(ParseResult parseResult, string[] passthroughArguments)
    {
        IReadOnlyList<string> unmatched = parseResult.UnmatchedTokens;
        if (passthroughArguments.Length is 0)
            return [.. unmatched];

        if (unmatched.Count <= passthroughArguments.Length)
            return [];

        string[] tail = [.. unmatched.Skip(unmatched.Count - passthroughArguments.Length)];
        if (!tail.SequenceEqual(passthroughArguments, StringComparer.Ordinal))
            return [.. unmatched];

        return [.. unmatched.Take(unmatched.Count - passthroughArguments.Length)];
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
