using OBSharp.Interop.NativeBindGenerator.Cpp;

namespace OBSharp.Interop.NativeBindGenerator.C;

/// <summary>
/// C# 绑定生成选项。
/// </summary>
/// <remarks>
/// 可被流程特化的选项类型继承（见 <c>QtCBindingGeneratorOptions</c>），
/// 通用部分在此，流程专有的配置放在子类里。
/// </remarks>
public interface ICBindingGeneratorOptions
{
    /// <summary>
    /// 字符串的 marshaller 名称
    /// </summary>
    string StringMarshallerName { get; }

    /// <summary>
    /// 返回字符串的 marshaller 名称
    /// </summary>
    /// <remarks>
    /// LibraryImport 会调用该 marshaller 的 <c>Free</c> 释放返回缓冲区；若原生函数返回静态或借用字符串，
    /// 必须换成只复制、不释放的 marshaller。
    /// </remarks>
    string ReturnStringMarshallerName { get; }

    /// <summary>
    /// <c>bool</c> 参数与返回值是否按 4 字节封送。
    /// </summary>
    /// <remarks>
    /// 默认按 1 字节（<c>UnmanagedType.I1</c>）封送，与常见的 C <c>bool</c>/<c>_Bool</c> 一致；
    /// 目标库声明为 <c>BOOL</c>/<c>int</c> 时需要改用 4 字节（<c>UnmanagedType.Bool</c>）。
    /// </remarks>
    bool FourByteBoolean { get; }

    /// <summary>
    /// <see cref="System.Runtime.InteropServices.SafeHandle"/> 的 marshaller 名称
    /// </summary>
    string SafeHandleMarshallerName { get; }

    /// <summary>
    /// NativeTypeNameAttribute 的名称 <br/>
    /// 默认为 null，表示不使用 NativeTypeNameAttribute <br/>
    /// 此特性应具有 <see cref="AttributeTargets.Parameter"/> 和 <see cref="AttributeTargets.ReturnValue"/> 的目标
    /// </summary>
    /// <remarks>
    /// 当存在此值时，生成 [Attribute("NativeTypeName")] <br/>
    /// 否则生成 /* NativeTypeName */
    /// </remarks>
    string? NativeTypeNameAttributeName { get; }

    /// <summary>
    /// 类型映射，键为 C 类型，值为对应的 .Net 类型
    /// </summary>
    Dictionary<string, string> TypeMap { get; }

    /// <summary>
    /// LibraryImport 使用的原生库名
    /// </summary>
    /// <remarks>
    /// 指定 <see cref="LibraryManifest"/> 后，每个函数改用清单中记录的库名；
    /// 清单里没有的符号仍回退到该值。
    /// </remarks>
    string LibraryName { get; }

    /// <summary>
    /// 导出符号到共享库名的映射清单（由 <see cref="CppShimGenerator"/> 生成）。
    /// </summary>
    /// <remarks>
    /// 单个 PE 导出表上限为 65535 个符号，shim 会按该上限拆出多个库；
    /// 生成 C# 绑定时必须让每个 <c>LibraryImport</c> 指向真正包含它的库。
    /// </remarks>
    FileInfo? LibraryManifest { get; }

    /// <summary>
    /// 输出 C# 类型定义的目录（阶段 1）
    /// </summary>
    DirectoryInfo TypeDefineOutput { get; }

    /// <summary>
    /// 输出本机方法绑定的目录（阶段 2）
    /// </summary>
    DirectoryInfo NativeMethodOutput { get; }

    /// <summary>
    /// 输出托管封装代码的目录（阶段 3）
    /// </summary>
    DirectoryInfo ManagedMethodOutput { get; }

    /// <summary>
    /// 输出常量代码的目录（阶段 4，文件名为 <c>类型名.g.c.{序号}.cs</c>）
    /// </summary>
    DirectoryInfo ConstantOutput { get; }

    /// <summary>
    /// C# 命名空间名称
    /// </summary>
    string? NameSpace { get; }

    /// <summary>
    /// 阶段 2 中 Native 导入方法的访问修饰符，默认 <c>private</c>，使阶段 3 的托管封装可在同一 partial 类型内调用。
    /// </summary>
    string NativeMethodAccessibility { get; }

    /// <summary>
    /// 宿主类型匹配不上的函数与封装代码归入的类名，默认 <c>NativeMethods</c>。
    /// </summary>
    string DefaultNativeMethodsClassName { get; }

    /// <summary>
    /// 生成托管标识符时要剥掉的原生前缀（例如 <c>obs_</c>）。
    /// </summary>
    /// <remarks>
    /// 只影响<b>托管标识符</b>：类型、结构体、枚举与其成员、函数（含导入方法名）以及依赖宿主归属的常量。
    /// 原生符号名、<c>EntryPoint</c>、库名以及注释里的原生拼写一律保持原样，否则无法与头文件对照。
    /// 匹配忽略大小写与下划线，因此 <c>obs</c> 与 <c>obs_</c> 等价；前缀按给定顺序逐个剥掉，
    /// 剥完后为空则不剥（例如函数名本身就等于前缀）。
    /// </remarks>
    IReadOnlyList<string> TrimPrefixes { get; }

    /// <summary>
    /// C# 关键字列表，用于避免生成的类型或成员名称与关键字冲突。
    /// </summary>
    IReadOnlyList<string> Keywords { get; }

    /// <summary>
    /// 阶段 2、阶段 3 每个生成文件最多包含的方法或属性数量，避免单个文件过大。
    /// </summary>
    int MethodsPerFile { get; }

    /// <summary>
    /// 是否不输出进度信息（跳过提示与生成统计）。
    /// </summary>
    /// <remarks>
    /// 进度信息是中文 UTF-8；由 CMake 等只能按 ANSI 捕获输出的构建系统调用时，
    /// 开启本开关可避免日志乱码。真正的错误信息不受影响。
    /// </remarks>
    bool Quiet { get; }
}
