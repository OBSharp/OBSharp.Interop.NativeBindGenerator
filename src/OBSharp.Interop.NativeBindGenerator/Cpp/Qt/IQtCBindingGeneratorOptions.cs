using OBSharp.Interop.NativeBindGenerator.C;

namespace OBSharp.Interop.NativeBindGenerator.Cpp.Qt;

/// <summary>
/// <see cref="QtCBindingGenerator"/> 读取的参数：通用绑定选项之上再加信号连接特有的配置。
/// </summary>
/// <remarks>
/// 只有 Qt shim 才会导出信号连接，因此连接句柄的断开函数名属于 Qt 层，不进通用选项。
/// </remarks>
public interface IQtCBindingGeneratorOptions : ICBindingGeneratorOptions
{
    /// <summary>
    /// 断开并释放连接句柄的原生函数名（默认 <c>qt_shim_disconnect</c>）。
    /// </summary>
    /// <remarks>
    /// 连接句柄的 <c>ReleaseHandle</c> 必须调用它断开原生连接，否则连接会一直挂着、上下文也无法回收。
    /// 为空时释放句柄只回收上下文、不主动断开原生连接。
    /// </remarks>
    string? DisconnectFunctionName { get; }
}
