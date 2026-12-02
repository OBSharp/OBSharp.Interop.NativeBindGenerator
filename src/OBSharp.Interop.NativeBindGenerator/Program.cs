using System.CommandLine;

using OBSharp.Interop.NativeBindGenerator.C;
using OBSharp.Interop.NativeBindGenerator.Cpp;
using OBSharp.Interop.NativeBindGenerator.Cpp.Qt;

// 构建根命令：只声明描述与子命令，具体行为都在各子命令里。
//
// 用法：native-bind-generator <c|cpp|qt> [选项] -- [clang 参数]。
// `--` 之后的所有参数原样交给 libclang，生成器不做任何内部处理；
// 根命令与子命令都接受未匹配 token，那正是 clang 参数。

RootCommand root = new("从 C 与 C++ 头文件生成 C# P/Invoke 绑定。")
{
    TreatUnmatchedTokensAsErrors = false,
    Subcommands =
    {
        new CCommand().Build(),
        new CppCommand().Build(),
        new QtCommand().Build(),
    },
};

return await root.Parse(args).InvokeAsync();