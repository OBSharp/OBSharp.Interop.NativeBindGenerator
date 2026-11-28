using OBSharp.Interop.NativeBindGenerator.C;

namespace OBSharp.Interop.NativeBindGenerator.Cpp.Qt;

/// <summary>
/// Qt 流程的 C# 绑定选项：在通用选项之上补充信号连接特有的配置。
/// </summary>
/// <remarks>
/// 只有 Qt shim 才会导出信号连接，因此连接句柄的断开函数名是 Qt 选项，而不是通用选项的一部分；
/// 通用选项里也不该出现「Qt 默认值」。
/// </remarks>
public sealed class QtCBindingGeneratorOptions : CBindingGeneratorOptions
{
    /// <summary>
    /// 断开并释放连接句柄的原生函数名（Qt 信号连接的 <c>qt_shim_disconnect</c>）。
    /// </summary>
    /// <remarks>
    /// 连接句柄的 <c>ReleaseHandle</c> 必须调用它断开原生连接，否则连接会一直挂着、上下文也无法回收。
    /// 形参是同一连接句柄的不透明指针；库名与其它导出相同，由符号清单决定。
    /// 为空时连接句柄的 <c>ReleaseHandle</c> 只释放上下文、不主动断开原生连接。
    /// </remarks>
    public string? DisconnectFunctionName { get; set; } = "qt_shim_disconnect";
}
