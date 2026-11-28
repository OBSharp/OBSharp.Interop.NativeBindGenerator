namespace OBSharp.Interop.NativeBindGenerator.Wrap;

/// <summary>
/// 宿主类型形态，决定封装 partial 声明的关键字。
/// </summary>
public enum WrapHostKind
{
    /// <summary>
    /// 有完整定义的记录类型，封装为 <c>partial struct</c>。
    /// </summary>
    Struct,

    /// <summary>
    /// 只有前向声明的记录类型，封装为 <c>SafeHandle</c> 派生的 <c>partial class</c>。
    /// </summary>
    Handle,

    /// <summary>
    /// 句柄类的 alter ego：同一个句柄类型在导入层分片里也是 <c>partial class</c>，
    /// 用于从句柄类的 <c>ReleaseHandle</c> 调用导入方法。
    /// </summary>
    HandleAlt,

    /// <summary>
    /// 无法归类的默认宿主，封装为静态 <c>partial class</c>。
    /// </summary>
    NativeMethods,
}
