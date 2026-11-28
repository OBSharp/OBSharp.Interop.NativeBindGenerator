namespace OBSharp.Interop.NativeBindGenerator.Cpp.Qt;

/// <summary>
/// <see cref="QTShimGenerator"/> 读取的参数：C++ shim 选项之上再加 Qt 特化的三项。
/// </summary>
public interface IQTShimGeneratorOptions : ICppShimGeneratorOptions
{
    /// <summary>
    /// 信号连接句柄的 C 侧类型名。
    /// </summary>
    string ConnectionTypeName { get; }

    /// <summary>
    /// 断开信号连接并释放连接句柄的函数名。
    /// </summary>
    string DisconnectFunctionName { get; }

    /// <summary>
    /// <c>QObject</c> 派生类型是否改用 <c>deleteLater</c> 释放。
    /// </summary>
    /// <remarks>
    /// <c>QObject</c> 可能仍被事件循环或其它线程引用，直接 <c>delete</c> 会崩溃；
    /// 改为投递到所属线程的事件循环回收。关闭后回退为 <c>delete</c>。
    /// </remarks>
    bool UseDeleteLater { get; }
}
