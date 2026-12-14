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
    /// 句柄类派生自哪个基类型，默认 .NET 内置的 <see cref="System.Runtime.InteropServices.SafeHandle"/>。
    /// </summary>
    /// <remarks>
    /// 生成器只把句柄声明成 <c>partial class Xxx : &lt;该类型&gt;</c>，其余成员（<c>IsInvalid</c>、
    /// <c>ReleaseHandle</c>、<c>Null</c> 等）仍按 SafeHandle 的约定生成，因此该类型必须派生自 <c>SafeHandle</c>。
    /// </remarks>
    string SafeHandleBaseType => "global::System.Runtime.InteropServices.SafeHandle";

    /// <summary>
    /// UTF-16 字符串参数封送器名称。
    /// </summary>
    string Utf16StringMarshallerName => "global::System.Runtime.InteropServices.Marshalling.Utf16StringMarshaller";

    /// <summary>
    /// UTF-16 字符串返回值封送器名称。
    /// </summary>
    string ReturnUtf16StringMarshallerName => Utf16StringMarshallerName;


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
    DirectoryInfo TypeDefinitionOutput { get; }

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

    /// <summary>
    /// 把系统头（<c>-isystem</c>）里的声明当成<b>外部库</b>：不收集其中的导出函数，
    /// 其中的类型只按已有托管名引用、不生成定义。
    /// </summary>
    /// <remarks>
    /// 同一个翻译单元里出现两个库时用它划边界：把不属于本库的头文件目录用 <c>-isystem</c> 传给 clang，
    /// 那些库声称的导出与类型就不再进入本趟产物。类型不生成定义是为了让前端产物里的引用
    /// 经外层命名空间解析到另一趟的同名类型（例如 <c>OBSharp.Interop.OBS.Frontend</c> 里的
    /// <c>Source</c> 解析到 <c>OBSharp.Interop.OBS.Source</c>），因此另一趟必须已经生成过这些类型，
    /// 且命名规则一致（见 <see cref="ExternalTrimPrefixes"/>）。
    /// 默认关闭：只解析一份头文件时，系统头里的声明本来就与本库无关。
    /// </remarks>
    bool ExcludeSystemHeaders => false;

    /// <summary>
    /// 计算<b>外部库类型名</b>时要剥掉的原生前缀，通常等于另一趟的 <see cref="TrimPrefixes"/>。
    /// </summary>
    /// <remarks>
    /// 两趟的前缀往往不同（例如 libobs 趟剥 <c>Obs</c>、前端趟剥 <c>ObsFrontend</c>），
    /// 而外部库的类型必须沿用<b>另一趟</b>的名字，否则外层命名空间解析不到。
    /// 为空表示沿用 <see cref="TrimPrefixes"/>。
    /// </remarks>
    IReadOnlyList<string> ExternalTrimPrefixes => [];

    /// <summary>
    /// 不生成绑定的原生导出符号名，精确匹配。
    /// </summary>
    /// <remarks>
    /// 供调用方接管某些导出：这些符号的函数声明不再产出导入与封装，改由调用方手写维护。
    /// 只作用于函数，签名里出现的类型仍照常生成，因此手写代码可以直接引用它们。
    /// </remarks>
    IReadOnlyList<string> ExcludeSymbols => [];
}