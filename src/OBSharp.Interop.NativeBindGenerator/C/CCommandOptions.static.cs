using System.CommandLine;

namespace OBSharp.Interop.NativeBindGenerator.C;

/// <summary>
/// 纯 C 流程的选项：只有共享参数，没有 shim 相关项。
/// </summary>
/// <remarks>
/// C 流程不生成 native shim，因此 <c>--native-output</c>、<c>--native-name</c>、
/// <c>--export-prefix</c>、<c>--write-marshaller</c> 等一律不出现。
/// </remarks>
public sealed partial record class CCommandOptions
{
    public static Option<FileInfo[]> HeaderOption { get; } = new("--header")
    {
        Description = "要解析的头文件；可重复指定，一次也可给多个",
        Arity = ArgumentArity.ZeroOrMore,
        AllowMultipleArgumentsPerToken = true,
        DefaultValueFactory = _ => [],
    };

    public static Option<DirectoryInfo[]> HeaderDirectoryOption { get; } = new("--header-directory")
    {
        Description = "递归搜索头文件的目录；可重复指定，一次也可给多个。目录下的 .h/.hpp 会自动追加到 --header",
        Arity = ArgumentArity.ZeroOrMore,
        AllowMultipleArgumentsPerToken = true,
        DefaultValueFactory = _ => [],
    };

    public static Option<string[]> HeaderExcludeOption { get; } = new("--header-exclude")
    {
        Description = "递归搜索时按路径片段排除的目录或文件；可重复指定，例如 util/windows",
        Arity = ArgumentArity.ZeroOrMore,
        AllowMultipleArgumentsPerToken = true,
        DefaultValueFactory = _ => [],
    };


    public static Option<string> StringMarshallerNameOption { get; } = new("--string-marshaller")
    {
        Description = "const char* 参数使用的自定义 marshaller 类型名，默认 LPUTF8Str",
        DefaultValueFactory = _ => "global::System.Runtime.InteropServices.Marshalling.Utf8StringMarshaller",
    };

    public static Option<string> ReturnStringMarshallerNameOption { get; } = new("--return-string-marshaller")
    {
        Description = "const char* 返回值使用的自定义 marshaller 类型名；借用返回的字符串应使用只复制、不释放的 marshaller",
        DefaultValueFactory = _ => "global::System.Runtime.InteropServices.Marshalling.Utf8StringMarshaller",
    };

    public static Option<bool> FourByteBooleanOption { get; } = new("--four-byte-boolean")
    {
        Description = "bool 使用 4 字节（UnmanagedType.Bool），默认 1 字节（UnmanagedType.I1）",
        DefaultValueFactory = _ => false,
    };

    public static Option<string> SafeHandleMarshallerNameOption { get; } = new("--nullable-handle-marshaller")
    {
        Description = "SafeHandle 使用的自定义 marshaller 类型名",
        DefaultValueFactory = _ => "global::System.Runtime.InteropServices.Marshalling.SafeHandleMarshaller<T>",
    };

    public static Option<string?> NativeTypeNameAttributeNameOption { get; } = new("--native-type-name-attribute")
    {
        Description = "记录原生类型的自定义特性名 为空则使用注释",
        DefaultValueFactory = _ => null,
    };

    public static Option<Dictionary<string, string>> TypeMapOption { get; } = new("--map-type")
    {
        Description = "记录原生类型到托管类型的映射，例如 int -> int",
        DefaultValueFactory = _ => new()
        {
            // 显式有符号整数类型
            ["signed char"] = "global::System.SByte",
            ["signed short"] = "global::System.Int16",
            ["signed int"] = "global::System.Int32",
            ["signed long long"] = "global::System.Int64",
            // 显式无符号整数类型
            ["unsigned char"] = "global::System.Byte",
            ["unsigned short"] = "global::System.UInt16",
            ["unsigned int"] = "global::System.UInt32",
            ["unsigned long long"] = "global::System.UInt64",
            // 整数类型
            ["short"] = "global::System.Int16",
            ["int"] = "global::System.Int32",
            ["long long"] = "global::System.Int64",
            // C 的 long / unsigned long 宽度随目标平台变化（LLP64 为 4 字节、LP64 为 8 字节），
            // 不能按名字固定映射：CLong 的底层字段固定是 Int32，在 LP64 上承接不了 8 字节的 long，
            // 而且它没有任何转换运算符，长度实参的强转 `(CLong)span.Length` 直接无法编译（CS0030）。
            // 这类宽度相关的整型统一由 MapType 按 CXType.SizeOf 落到定宽类型，与常量映射
            // （ConstantIntegerValue）的既有口径一致

            // 字符类型
            ["char"] = "global::System.Byte", // C 标准 char 类型，通常为有符号 但在 C# 里通常对应为无符号 byte 类型
            // wchar_t 的宽度与目标平台有关，由 MapType 按实际大小处理
            ["char8_t"] = "global::System.Byte",
            ["char16_t"] = "global::System.Char",
            ["char32_t"] = "global::System.UInt32",

            // 浮点类型
            ["_Float16"] = "global::System.Half",
            ["float"] = "global::System.Single",
            ["double"] = "global::System.Double",

            // 布尔类型由 MapType 依据 CXType_Bool 处理，以便附加 MarshalAs(UnmanagedType.I1)

            // 指针类型
            ["void*"] = "global::System.IntPtr",

            // 平台相关整数类型
            ["size_t"] = "global::System.UIntPtr",
            ["intptr_t"] = "global::System.IntPtr",
            ["uintptr_t"] = "global::System.UIntPtr",
            ["ptrdiff_t"] = "global::System.IntPtr",
            ["ssize_t"] = "global::System.IntPtr",
            ["intmax_t"] = "global::System.Int64",
            ["uintmax_t"] = "global::System.UInt64",
        },
    };

    public static Option<string> LibraryNameOption { get; } = new("--library-name", ["-l"])
    {
        Description = "LibraryImport 使用的原生库名",
        DefaultValueFactory = _ => "native",
    };

    public static Option<FileInfo?> LibraryManifestOption { get; } = new("--library-manifest")
    {
        Description = "导出符号到共享库名的映射清单",
        DefaultValueFactory = _ => null,
    };

    public static Option<DirectoryInfo> TypeDefineOutputOption { get; } = new("--type-define-output")
    {
        Description = "类型定义输出目录",
        DefaultValueFactory = _ => new DirectoryInfo(Path.Combine("Generated", "type_define")),
    };

    public static Option<DirectoryInfo> NativeMethodOutputOption { get; } = new("--native-method-output")
    {
        Description = "原生方法输出目录",
        DefaultValueFactory = _ => new DirectoryInfo(Path.Combine("Generated", "native_method")),
    };

    public static Option<DirectoryInfo> ManagedMethodOutputOption { get; } = new("--managed-method-output")
    {
        Description = "托管方法输出目录",
        DefaultValueFactory = _ => new DirectoryInfo(Path.Combine("Generated", "managed_method")),
    };

    public static Option<DirectoryInfo> ConstantOutputOption { get; } = new("--constant-output")
    {
        Description = "常量输出目录",
        DefaultValueFactory = _ => new DirectoryInfo(Path.Combine("Generated", "constant")),
    };

    public static Option<string> NamespaceOption { get; } = new("--namespace", ["-n"])
    {
        Description = "生成 C# 代码的命名空间",
        DefaultValueFactory = _ => "OBSharp.Interop.Generated",
    };

    public static Option<string> NativeMethodAccessibilityOption { get; } = new("--native-method-accessibility")
    {
        Description = "原生方法的访问修饰符",
        DefaultValueFactory = _ => "private",
    };

    public static Option<string> DefaultNativeMethodsClassNameOption { get; } = new("--default-native-methods-class-name")
    {
        Description = "默认的原生方法类名",
        DefaultValueFactory = _ => "NativeMethods",
    };

    public static Option<string[]> TrimPrefixesOption { get; } = new("--trim-prefix")
    {
        Description = "生成托管标识符时剥掉的原生前缀，可指定多项",
        Arity = ArgumentArity.ZeroOrMore,
        AllowMultipleArgumentsPerToken = true,
        DefaultValueFactory = _ => [],
    };

    public static Option<bool> ImportSystemHeadersOption { get; } = new("--import-system-headers")
    {
        Description = "把 -isystem 传入的系统头当成别的库：不收集其中的导出函数，其中的类型只按已有托管名引用、不生成定义。默认关闭",
        DefaultValueFactory = _ => false,
    };

    public static Option<string[]> ImportTrimPrefixesOption { get; } = new("--import-trim-prefix")
    {
        Description = "计算导入类型名时要剥掉的原生前缀，通常等于另一趟的 --trim-prefix；省略时沿用 --trim-prefix",
        Arity = ArgumentArity.ZeroOrMore,
        AllowMultipleArgumentsPerToken = true,
        DefaultValueFactory = _ => [],
    };

    public static Option<string[]> KeywordsOption { get; } = new("--keywords")
    {
        Description = "C# 关键字列表；生成标识符时避免与这些关键字冲突",
        Arity = ArgumentArity.ZeroOrMore,
        AllowMultipleArgumentsPerToken = true,
        DefaultValueFactory = _ => [
            "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked", "class", "const",
            "continue", "decimal", "default", "delegate", "do", "double", "else", "enum", "event", "explicit", "extern",
            "false", "finally", "fixed", "float", "for", "foreach", "goto", "if", "implicit", "in", "int", "interface",
            "internal", "is", "lock", "long", "namespace", "new", "null", "object", "operator", "out", "override",
            "params", "private", "protected", "public", "readonly", "ref", "return", "sbyte", "sealed", "short",
            "sizeof", "stackalloc", "static", "string", "struct", "switch", "this", "throw", "true", "try", "typeof",
            "uint", "ulong", "unchecked", "unsafe", "ushort", "using", "virtual", "void", "volatile", "while",
        ],
    };

    public static Option<int> MethodsPerFileOption { get; } = new("--methods-per-file")
    {
        Description = "每个托管方法文件最多包含的方法或属性数量",
        DefaultValueFactory = _ => 128,
    };

    public static Option<bool> QuietOption { get; } = new("--quiet")
    {
        Description = "不输出中文进度信息；由 CMake 等以 ANSI 捕获输出的构建系统调用时可避免日志乱码。默认关闭",
        DefaultValueFactory = _ => false,
    };

    public static IEnumerable<Option> ConfigureOptions()
    {
        yield return HeaderOption;
        yield return HeaderDirectoryOption;
        yield return HeaderExcludeOption;
        yield return StringMarshallerNameOption;
        yield return ReturnStringMarshallerNameOption;
        yield return FourByteBooleanOption;
        yield return SafeHandleMarshallerNameOption;
        yield return NativeTypeNameAttributeNameOption;
        yield return TypeMapOption;
        yield return LibraryNameOption;
        yield return LibraryManifestOption;
        yield return TypeDefineOutputOption;
        yield return NativeMethodOutputOption;
        yield return ManagedMethodOutputOption;
        yield return ConstantOutputOption;
        yield return NamespaceOption;
        yield return NativeMethodAccessibilityOption;
        yield return DefaultNativeMethodsClassNameOption;
        yield return TrimPrefixesOption;
        yield return ImportSystemHeadersOption;
        yield return ImportTrimPrefixesOption;
        yield return KeywordsOption;
        yield return MethodsPerFileOption;
        yield return QuietOption;
    }
}