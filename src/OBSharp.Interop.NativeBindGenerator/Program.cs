using System.CommandLine;

using OBSharp.Interop.NativeBindGenerator.C;
using OBSharp.Interop.NativeBindGenerator.Cpp;
using OBSharp.Interop.NativeBindGenerator.Cpp.Qt;

// 用法：native-bind-generator <c|cpp|qt> [选项] -- [clang 参数]
// `--` 之后的参数原样透传给 libclang。

var c = new CCommand().Build();
var cpp = new CppCommand().Build();
var qt = new QtCommand().Build();

RootCommand root = new("从 C 与 C++ 头文件生成 C# P/Invoke 绑定。")
{
    TreatUnmatchedTokensAsErrors = false,
    Subcommands =
    {
        c,
        cpp,
        qt,
    },
};

// 在解析前挑出 `--` 之前未注册的长选项，避免被误当成普通参数
if (FindUnknownOptions(args, [c, cpp, qt]) is { Length: not 0 } unknownOptions)
{
    Console.Error.WriteLine("未识别的选项：" + string.Join(' ', unknownOptions));
    Console.Error.WriteLine("可用选项见 --help；要传给 clang 的参数必须放在 -- 之后。");
    return 1;
}

return await root.Parse(args).InvokeAsync();

static string[] FindUnknownOptions(string[] arguments, IReadOnlyList<Command> commands)
{
    int boundary = Array.IndexOf(arguments, "--");
    int end = boundary < 0 ? arguments.Length : boundary;
    // 没有子命令或第一个参数本身就是选项时交给解析器处理
    if (end is 0 || arguments[0].StartsWith("--", StringComparison.Ordinal))
        return [];

    var command = commands.FirstOrDefault(item => string.Equals(item.Name, arguments[0], StringComparison.Ordinal));
    if (command is null)
        return [];

    HashSet<string> knownOptions = [with(StringComparer.Ordinal)];
    foreach (var option in command.Options)
    {
        AddLongOptionName(knownOptions, option.Name);
        foreach (string alias in option.Aliases)
            AddLongOptionName(knownOptions, alias);
    }

    // help 选项由解析器注入，不在 command.Options 里
    knownOptions.Add("--help");

    List<string> unknown = [];
    for (int i = 1; i < end; i++)
    {
        string token = arguments[i];
        if (!token.StartsWith("--", StringComparison.Ordinal))
            continue;

        // 支持 --选项=值 与 --选项:值 两种一次赋值写法：只取第一个分隔符之前的选项名参与比对，
        // 值里的 = 或 : 不参与判定。
        int separator = token.IndexOfAny(['=', ':']);
        string name = separator < 0 ? token : token[..separator];
        if (!knownOptions.Contains(name))
            unknown.Add(token);
    }

    return [.. unknown];
}

static void AddLongOptionName(HashSet<string> knownOptions, string name)
{
    // Option.Name 可能带前缀（--header），也可能只给裸名（header）；两种写法都收进来
    string alias = name.StartsWith('-') ? name : "--" + name;
    if (alias.StartsWith("--", StringComparison.Ordinal))
        knownOptions.Add(alias);
}