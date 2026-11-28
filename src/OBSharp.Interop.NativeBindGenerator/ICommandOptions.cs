using System.CommandLine;

namespace OBSharp.Interop.NativeBindGenerator;

/// <summary>
/// 一条子命令的可配置项集合：静态声明选项、实例承接解析结果。
/// </summary>
/// <remarks>
/// 选项用静态属性暴露，是为了让命令构建与动作回调共用同一批 <see cref="Option"/> 实例；
/// 解析结果落在实例上，因此每次执行都由 <see cref="CommonCommand{TOptions}"/> 新建一个。
/// </remarks>
public interface ICommandOptions<TSelf> where TSelf : ICommandOptions<TSelf>
{
    /// <summary>
    /// 该命令暴露的全部选项，按显示顺序返回。
    /// </summary>
    static abstract IEnumerable<Option> ConfigureOptions();

    /// <summary>
    /// 从解析结果读取本命令的选项值。
    /// </summary>
    static abstract TSelf ParseOptions(ParseResult parseResult);
}
