using System.CommandLine;

namespace OBSharp.Interop.NativeBindGenerator.Cpp.Qt;

/// <summary>
/// <see cref="QtCommandOptions"/> 的命令行选项声明。
/// </summary>
/// <remarks>
/// C++ shim 的选项复用 <see cref="CppCommandOptions"/> 的实例，这里只追加 Qt 独有的三项；
/// 复用同一批 <see cref="Option"/> 实例，两个命令的帮助文本与默认值因此不会分叉。
/// </remarks>
public sealed partial record class QtCommandOptions
{
    public static Option<string> ConnectionTypeNameOption { get; } = new("--connection-type-name")
    {
        Description = "指定信号连接句柄在 C 侧的类型名。",
        DefaultValueFactory = _ => "qt_shim_connection",
    };

    public static Option<string> DisconnectFunctionNameOption { get; } = new("--disconnect-function-name")
    {
        Description = "指定断开信号连接并释放句柄的函数名。",
        DefaultValueFactory = _ => "qt_shim_disconnect",
    };

    public static Option<bool> UseDeleteLaterOption { get; } = new("--use-delete-later")
    {
        Description = "指定 QObject 派生类型是否用 deleteLater 释放。关闭后改用 delete。",
        DefaultValueFactory = _ => true,
    };

    public static IEnumerable<Option> ConfigureOptions()
    {
        // 显式写类型名：这里的 QtCommandOptions 本身也有 ConfigureOptions，加限定才能取到基类的选项表
        foreach (Option option in CppCommandOptions.ConfigureOptions())
            yield return option;

        yield return ConnectionTypeNameOption;
        yield return DisconnectFunctionNameOption;
        yield return UseDeleteLaterOption;
    }
}
