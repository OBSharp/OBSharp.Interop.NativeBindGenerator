using System.CommandLine;
using System.CommandLine.Parsing;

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
        Description = "指定要解析的头文件。可以重复指定，也可以在同一个参数中给出多个文件。",
        Arity = ArgumentArity.ZeroOrMore,
        AllowMultipleArgumentsPerToken = true,
        DefaultValueFactory = _ => [],
    };

    public static Option<string> StringMarshallerNameOption { get; } = new("--string-marshaller")
    {
        Description = "指定 const char* 参数使用的自定义 marshaller 类型名。",
        DefaultValueFactory = _ => "global::System.Runtime.InteropServices.Marshalling.Utf8StringMarshaller",
    };

    public static Option<string> ReturnStringMarshallerNameOption { get; } = new("--return-string-marshaller")
    {
        Description = "指定 const char* 返回值使用的自定义 marshaller 类型名。返回借用字符串时应使用只复制、不释放的 marshaller。",
        DefaultValueFactory = _ => "global::System.Runtime.InteropServices.Marshalling.Utf8StringMarshaller",
    };

    public static Option<string> Utf16StringMarshallerNameOption { get; } = new("--utf16-string-marshaller")
    {
        Description = "指定 const char16_t* 参数使用的自定义 marshaller 类型名。",
        DefaultValueFactory = _ => "global::System.Runtime.InteropServices.Marshalling.Utf16StringMarshaller",
    };

    public static Option<string> ReturnUtf16StringMarshallerNameOption { get; } = new("--return-utf16-string-marshaller")
    {
        Description = "指定 const char16_t* 返回值使用的自定义 marshaller 类型名。",
        DefaultValueFactory = _ => "global::System.Runtime.InteropServices.Marshalling.Utf16StringMarshaller",
    };

    public static Option<bool> FourByteBooleanOption { get; } = new("--four-byte-boolean")
    {
        Description = "指定 bool 按 4 字节封送。未指定时按 1 字节封送。",
        DefaultValueFactory = _ => false,
    };


    public static Option<string?> NativeTypeNameAttributeNameOption { get; } = new("--native-type-name-attribute")
    {
        Description = "指定用于记录原生类型名的自定义特性类型名。未指定时在注释中记录原生类型名。",
        DefaultValueFactory = _ => null,
    };

    public static Option<string> SafeHandleBaseTypeOption { get; } = new("--safe-handle-base-type")
    {
        Description = "指定生成的句柄类所派生的基类型。该类型必须派生自 SafeHandle。",
        DefaultValueFactory = _ => "global::System.Runtime.InteropServices.SafeHandle",
    };

    public static Option<Dictionary<string, string>> TypeMapOption { get; } = new("--map-type")
    {
        Description = "指定原生类型到托管类型的映射，格式为 原生类型=托管类型。可以重复指定，指定的项覆盖内置映射。",
        Arity = ArgumentArity.ZeroOrMore,
        AllowMultipleArgumentsPerToken = true,
        DefaultValueFactory = _ => CreateDefaultTypeMap(),
        CustomParser = ParseTypeMap,
    };

    public static Option<string> LibraryNameOption { get; } = new("--library-name", ["-l"])
    {
        Description = "指定 LibraryImport 使用的原生库名。",
        DefaultValueFactory = _ => "native",
    };

    public static Option<FileInfo?> LibraryManifestOption { get; } = new("--library-manifest")
    {
        Description = "指定导出符号到共享库名的映射清单文件路径。",
        DefaultValueFactory = _ => null,
    };

    public static Option<DirectoryInfo> TypeDefinitionOutputOption { get; } = new("--type-definition-output")
    {
        Description = "指定类型定义产物的输出目录。",
        DefaultValueFactory = _ => new DirectoryInfo(Path.Combine("Generated", "type_define")),
    };

    public static Option<DirectoryInfo> NativeMethodOutputOption { get; } = new("--native-method-output")
    {
        Description = "指定原生导入声明产物的输出目录。",
        DefaultValueFactory = _ => new DirectoryInfo(Path.Combine("Generated", "native_method")),
    };

    public static Option<DirectoryInfo> ManagedMethodOutputOption { get; } = new("--managed-method-output")
    {
        Description = "指定托管封装产物的输出目录。",
        DefaultValueFactory = _ => new DirectoryInfo(Path.Combine("Generated", "managed_method")),
    };

    public static Option<DirectoryInfo> ConstantOutputOption { get; } = new("--constant-output")
    {
        Description = "指定常量产物的输出目录。",
        DefaultValueFactory = _ => new DirectoryInfo(Path.Combine("Generated", "constant")),
    };

    public static Option<string> NamespaceOption { get; } = new("--namespace", ["-n"])
    {
        Description = "指定生成代码的命名空间。",
        DefaultValueFactory = _ => "OBSharp.Interop.Generated",
    };

    public static Option<string> NativeMethodAccessibilityOption { get; } = new("--native-method-accessibility")
    {
        Description = "指定原生导入方法的访问修饰符。",
        DefaultValueFactory = _ => "private",
    };

    public static Option<string> DefaultNativeMethodsClassNameOption { get; } = new("--default-native-methods-class-name")
    {
        Description = "指定无法归属到具体类型的函数所使用的类名。",
        DefaultValueFactory = _ => "NativeMethods",
    };

    public static Option<string[]> TrimPrefixesOption { get; } = new("--trim-prefix")
    {
        Description = "指定生成托管标识符时要剥掉的原生前缀。可以重复指定。",
        Arity = ArgumentArity.ZeroOrMore,
        AllowMultipleArgumentsPerToken = true,
        DefaultValueFactory = _ => [],
    };

    public static Option<bool> ExcludeSystemHeadersOption { get; } = new("--exclude-system-headers")
    {
        Description = "指定把以 -isystem 传入的头文件视为外部库。启用后不生成这些头文件中的导出函数与类型定义，其中的类型只按外部库的托管名引用。",
        DefaultValueFactory = _ => false,
    };

    public static Option<string[]> ExternalTrimPrefixesOption { get; } = new("--external-trim-prefix")
    {
        Description = "指定引用外部库类型时要剥掉的原生前缀。省略时沿用 --trim-prefix。",
        Arity = ArgumentArity.ZeroOrMore,
        AllowMultipleArgumentsPerToken = true,
        DefaultValueFactory = _ => [],
    };

    public static Option<string[]> ExcludeSymbolsOption { get; } = new("--exclude-symbol")
    {
        Description = "指定不生成绑定的原生导出符号；由调用方自行手写维护这些 API。只跳过该符号的函数声明，签名里出现的类型仍会正常生成。",
        Arity = ArgumentArity.ZeroOrMore,
        AllowMultipleArgumentsPerToken = true,
        DefaultValueFactory = _ => [],
    };

    public static Option<string[]> KeywordsOption { get; } = new("--keywords")
    {
        Description = "指定生成标识符时要避开的 C# 关键字列表。",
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
        Description = "指定每个产物文件包含的方法或属性数量上限。",
        DefaultValueFactory = _ => 128,
    };

    public static Option<bool> QuietOption { get; } = new("--quiet")
    {
        Description = "指定不输出进度信息。由以 ANSI 捕获输出的构建系统调用时可以避免日志乱码。",
        DefaultValueFactory = _ => false,
    };

    public static IEnumerable<Option> ConfigureOptions()
    {
        yield return HeaderOption;
        yield return StringMarshallerNameOption;
        yield return ReturnStringMarshallerNameOption;
        yield return Utf16StringMarshallerNameOption;
        yield return ReturnUtf16StringMarshallerNameOption;
        yield return FourByteBooleanOption;

        yield return SafeHandleBaseTypeOption;
        yield return NativeTypeNameAttributeNameOption;
        yield return TypeMapOption;
        yield return LibraryNameOption;
        yield return LibraryManifestOption;
        yield return TypeDefinitionOutputOption;
        yield return NativeMethodOutputOption;
        yield return ManagedMethodOutputOption;
        yield return ConstantOutputOption;
        yield return NamespaceOption;
        yield return NativeMethodAccessibilityOption;
        yield return DefaultNativeMethodsClassNameOption;
        yield return TrimPrefixesOption;
        yield return ExcludeSystemHeadersOption;
        yield return ExternalTrimPrefixesOption;
        yield return ExcludeSymbolsOption;
        yield return KeywordsOption;
        yield return MethodsPerFileOption;
        yield return QuietOption;
    }

    /// <summary>
    /// 内置的原生类型到托管类型映射表；用户经 <c>--map-type</c> 给出的项叠加在它之上。
    /// </summary>
    private static Dictionary<string, string> CreateDefaultTypeMap()
        => new()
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
            // 而且它没有任何转换运算符，长度实参的强转 (CLong)span.Length 直接无法编译（CS0030）。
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
        };

    /// <summary>
    /// 解析 <c>--map-type</c> 的取值：每一项形如 <c>原生类型=托管类型</c>，叠加在内置映射之上。
    /// </summary>
    private static Dictionary<string, string> ParseTypeMap(ArgumentResult result)
    {
        var map = CreateDefaultTypeMap();
        foreach (var token in result.Tokens)
        {
            var entry = token.Value.AsSpan();
            int separator = entry.IndexOf('=');
            if (separator < 0)
            {
                result.AddError($"--map-type 的取值缺少 =，应为 原生类型=托管类型 的形式：{token.Value}");
                continue;
            }

            var native = entry[..separator].Trim();
            if (native.Length is 0)
            {
                result.AddError($"--map-type 的原生类型不能为空：{token.Value}");
                continue;
            }

            var managed = entry[(separator + 1)..].Trim();
            if (managed.Length is 0)
            {
                result.AddError($"--map-type 的托管类型不能为空：{token.Value}");
                continue;
            }

            map[native.ToString()] = managed.ToString();
        }

        return map;
    }
}