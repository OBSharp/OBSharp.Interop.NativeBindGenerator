using System.CommandLine;

using OBSharp.Interop.NativeBindGenerator.C;
using OBSharp.Interop.NativeBindGenerator.Cpp;
using OBSharp.Interop.NativeBindGenerator.Cpp.Qt;

// 构建根命令：只声明描述与子命令，具体行为都在各子命令里。
//
// 用法：native-bind-generator <c|cpp|qt> [选项] -- [clang 参数]。
// `--` 之后的所有参数原样交给 libclang，生成器不做任何内部处理；
// 根命令与子命令都接受未匹配 token，那正是 clang 参数。

Command c = new CCommand().Build();
Command cpp = new CppCommand().Build();
Command qt = new QtCommand().Build();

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

// 解析器会把未知的长选项当成普通参数继续解析（与 clang 参数混在一起），拼错的选项因此可能被
// 悄悄吞掉。这里在解析前单独挑出 `--` 之前不存在的长选项，避免删除或拼错的长选项被 --header
// 当成头文件路径。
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

    Command? command = commands.FirstOrDefault(item => string.Equals(item.Name, arguments[0], StringComparison.Ordinal));
    if (command is null)
        return [];

    HashSet<string> knownOptions = [with(StringComparer.Ordinal)];
    foreach (Option option in command.Options)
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
