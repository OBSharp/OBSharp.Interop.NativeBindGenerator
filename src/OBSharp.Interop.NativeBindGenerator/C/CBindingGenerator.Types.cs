using System.Globalization;

using ClangSharp.Interop;

using Humanizer;

namespace OBSharp.Interop.NativeBindGenerator.C;

public partial class CBindingGenerator
{
    private void ProcessTypes(IEnumerable<CXType> types)
    {
        foreach (var type in types)
        {
            try
            {
                EnsureTypeName(type);
            }
            catch (NotSupportedException ex)
            {
                Console.Error.WriteLine($"跳过类型 {type.Spelling}：{ex.Message}");
            }
        }
    }

    // ---- 类型映射 ----

    private MappedType MapType(CXType type, TypeUsage usage)
    {
        string spelling = type.Spelling.ToString();
        if (_typeNameMap.TryGetValue(spelling, out string? mappedName))
            return new(mappedName, [], spelling);

        // typedef 链上的已知类型（例如 const size_t、typedef 过的整型）同样按配置映射
        if (TryMapTypedef(type, out string? typedefMapped))
            return new(typedefMapped!, [], spelling);

        var shape = Unwrap(type);
        switch (shape.kind)
        {
            case CXTypeKind.CXType_Void:
                return new("void", [], spelling);

            case CXTypeKind.CXType_Bool:
                return usage is TypeUsage.Parameter or TypeUsage.Return
                    ? new(
                        "bool",
                        [options.FourByteBoolean ? "MarshalAs(UnmanagedType.Bool)" : "MarshalAs(UnmanagedType.I1)"],
                        spelling)
                    : new("bool", [], spelling);

            case CXTypeKind.CXType_WChar:
                // wchar_t 的宽度由目标平台决定：Windows 为 2 字节，Linux/macOS 为 4 字节
                return new(shape.SizeOf is 4 ? "uint" : "char", [], spelling);

            case CXTypeKind.CXType_Enum:
                return new(EnsureEnumName(shape.Declaration), [], spelling);

            case CXTypeKind.CXType_Record:
                {
                    var declaration = shape.Declaration;
                    if (declaration.Definition.IsNull)
                        throw new NotSupportedException($"类型 {spelling} 只有前向声明，不能按值使用");

                    return new(EnsureRecordName(declaration), [], spelling);
                }

            case CXTypeKind.CXType_Pointer:
                return MapPointer(shape, usage, spelling);

            case CXTypeKind.CXType_ConstantArray:
            case CXTypeKind.CXType_IncompleteArray:
            case CXTypeKind.CXType_VariableArray:
                // 数组在参数位置会退化为指针
                return new(MapType(shape.ArrayElementType, TypeUsage.Nested).Type + "*", [], spelling);

            case CXTypeKind.CXType_FunctionProto:
            case CXTypeKind.CXType_FunctionNoProto:
                return MapFunctionPointer(shape, spelling);

            case CXTypeKind.CXType_Unexposed:
                return MapType(shape.CanonicalType, usage);

            default:
                if (ScalarName(shape) is { } scalar)
                    return new(scalar, [], spelling);

                throw new NotSupportedException($"类型 {spelling} 暂不支持");
        }
    }

    private MappedType MapPointer(CXType pointer, TypeUsage usage, string spelling)
    {
        var pointee = pointer.PointeeType;
        var canonicalPointee = pointee.CanonicalType;

        if (canonicalPointee.kind is CXTypeKind.CXType_FunctionProto or CXTypeKind.CXType_FunctionNoProto)
            return MapFunctionPointer(canonicalPointee, spelling);

        if (usage is TypeUsage.Parameter or TypeUsage.Return
            && (pointee.IsConstQualified || canonicalPointee.IsConstQualified)
            && canonicalPointee.kind is CXTypeKind.CXType_Char_S
                or CXTypeKind.CXType_Char_U
                or CXTypeKind.CXType_UChar
                or CXTypeKind.CXType_SChar)
        {
            return new(
                "string?",
                CharMarshalling(usage is TypeUsage.Return
                    ? options.ReturnStringMarshallerName
                    : options.StringMarshallerName),
                spelling);
        }

        if (usage is TypeUsage.Parameter or TypeUsage.Return
            && (pointee.IsConstQualified || canonicalPointee.IsConstQualified)
            && canonicalPointee.kind is CXTypeKind.CXType_Char16)
        {
            return new(
                "string?",
                CharMarshalling(usage is TypeUsage.Return
                    ? options.ReturnUtf16StringMarshallerName
                    : options.Utf16StringMarshallerName),
                spelling);
        }

        if (usage is TypeUsage.Field)
            return new("nint", [], spelling);

        if (canonicalPointee.kind is CXTypeKind.CXType_Void)
            return new("nint", [], spelling);

        if (canonicalPointee.kind is CXTypeKind.CXType_Record)
        {
            // 记录指针。注意返回语句必须留在**同一语句块**里：插入到 switch 分支顶层会让
            // switch 的成功分支之一没有返回值（CS0161）。包装类型先行判定，但同样收敛到末尾的返回
            var declaration = canonicalPointee.Declaration;
            if (TryMapWrapper(declaration, usage, spelling) is { } wrapperMapped)
                return wrapperMapped;

            // 句柄的创建/释放函数需要原始指针，不能被包装成 SafeHandle
            if (!declaration.Definition.IsNull || usage is TypeUsage.Nested
                || IsHandleFunction(declaration))
            {
                // 有完整定义的记录按裸指针
                return !declaration.Definition.IsNull ? new(EnsureRecordName(declaration) + "*", [], spelling)
                    : new("nint", [], spelling);
            }

            // 返回值方向由 .NET 内置的 SafeHandleMarshaller<T>.ManagedToUnmanagedOut 处理：
            // 该 marshaller 只声明了 ManagedToUnmanagedIn，若给返回值加可空封送会产生 SYSLIB1051
            if (usage is TypeUsage.Return)
                return new(EnsureRecordName(declaration), [], spelling);

            // SafeHandle 及其派生类都不允许为 null，空值用 Xxx.Null 表达；
            // 形参直接写具体句柄类型：LibraryImport 对 SafeHandle 派生类型自带封送，不需要 MarshalUsing
            string handleName = EnsureRecordName(declaration);
            return new(
                handleName,
                [],
                spelling,
                handleName);
        }

        if (canonicalPointee.kind is CXTypeKind.CXType_Enum)
            return new(EnsureEnumName(canonicalPointee.Declaration) + "*", [], spelling);

        return new(MapType(pointee, TypeUsage.Nested).Type + "*", [], spelling);
    }

    private MappedType MapFunctionPointer(CXType function, string spelling)
    {
        if (IsVariadic(function))
            throw new NotSupportedException("变参函数指针无法映射到 C# 函数指针");

        List<string> parts = [];
        int count = function.NumArgTypes;
        for (int i = 0; i < count; i++)
            parts.Add(MapType(function.GetArgType((uint)i), TypeUsage.Nested).Type);
        parts.Add(MapType(function.ResultType, TypeUsage.Nested).Type);

        string convention = function.FunctionTypeCallingConv switch
        {
            CXCallingConv.CXCallingConv_X86StdCall => "Stdcall",
            CXCallingConv.CXCallingConv_X86FastCall => "Fastcall",
            CXCallingConv.CXCallingConv_X86ThisCall => "Thiscall",
            _ => "Cdecl",
        };

        return new($"delegate* unmanaged[{convention}]<{string.Join(", ", parts)}>", [], spelling);
    }

    private static string[] CharMarshalling(string marshallerName)
        => marshallerName.Length is 0
            ? ["MarshalAs(UnmanagedType.LPUTF8Str)"]
            : [$"MarshalUsing(typeof({marshallerName}))"];



    /// <summary>
    /// 在 typedef 链上查找 <see cref="ICBindingGeneratorOptions.TypeMap"/> 中的名称，处理 <c>const size_t</c> 等写法。
    /// </summary>
    private bool TryMapTypedef(CXType type, out string? mapped)
    {
        mapped = null;
        var current = type;
        for (int guard = 0; guard is < 64; guard++)
        {
            switch (current.kind)
            {
                case CXTypeKind.CXType_Elaborated:
                    current = current.NamedType;
                    break;
                case CXTypeKind.CXType_Attributed:
                    current = current.ModifiedType;
                    break;
                case CXTypeKind.CXType_Typedef:
                    {
                        var declaration = current.Declaration;
                        if (declaration.IsNull)
                        {
                            current = current.CanonicalType;
                            break;
                        }

                        if (_typeNameMap.TryGetValue(declaration.Spelling.ToString(), out mapped))
                            return true;

                        current = declaration.TypedefDeclUnderlyingType;
                        break;
                    }
                default:
                    return false;
            }
        }

        return false;
    }

    /// <summary>
    /// 剥去 typedef、elaborated、attributed 等语法糖；已知 typedef 名称在 <see cref="MapType"/> 入口处已经拦截。
    /// </summary>
    private static CXType Unwrap(CXType type)
    {
        while (true)
        {
            switch (type.kind)
            {
                case CXTypeKind.CXType_Elaborated:
                    type = type.NamedType;
                    continue;
                case CXTypeKind.CXType_Attributed:
                    type = type.ModifiedType;
                    continue;
                case CXTypeKind.CXType_Typedef:
                    {
                        var declaration = type.Declaration;
                        if (declaration.IsNull)
                            return type.CanonicalType;

                        type = declaration.TypedefDeclUnderlyingType;
                        continue;
                    }
                case CXTypeKind.CXType_Unexposed:
                case (CXTypeKind)177: // CXType_Paren
                    type = type.CanonicalType;
                    continue;
                default:
                    return type;
            }
        }
    }

    /// <summary>
    /// 判断函数类型是否为「真正的」变参函数，即带省略号 <c>...</c> 的声明。
    /// </summary>
    /// <remarks>
    /// 不能直接用 <see cref="CXType.IsFunctionTypeVariadic"/>：libclang 把 <c>int (*f)()</c> 这类
    /// 未声明形参表的旧式声明（K&amp;R 风格，<see cref="CXTypeKind.CXType_FunctionNoProto"/>）
    /// 也报告为变参。这与 <c>int (*f)(void)</c>（<see cref="CXTypeKind.CXType_FunctionProto"/>，没有变参）
    /// 在本意上等价，按变参处理会把整个结构体连同一串函数一起判成无法映射。
    /// 因此只有原型声明才可能是变参，未声明形参表的一律按定参处理。
    /// </remarks>
    private static bool IsVariadic(CXType function)
        => function.kind is CXTypeKind.CXType_FunctionProto
            && function.IsFunctionTypeVariadic;

    /// <summary>
    /// 标量类型到 C# 类型的映射；宽度随平台变化的 <c>long</c> / <c>unsigned long</c> 按实际字节数落位。
    /// </summary>
    private static string? ScalarName(CXType type)
        => type.kind switch
        {
            CXTypeKind.CXType_Char_S or CXTypeKind.CXType_Char_U or CXTypeKind.CXType_UChar => "byte",
            CXTypeKind.CXType_SChar => "sbyte",
            CXTypeKind.CXType_WChar or CXTypeKind.CXType_Char16 => "char",
            CXTypeKind.CXType_Char32 => "uint",
            CXTypeKind.CXType_Short => "short",
            CXTypeKind.CXType_UShort => "ushort",
            CXTypeKind.CXType_Int => "int",
            CXTypeKind.CXType_UInt => "uint",
            // C 的 long 宽度由目标平台决定：Windows 为 4 字节，Linux/macOS 为 8 字节
            CXTypeKind.CXType_Long => type.SizeOf is 4 ? "int" : "long",
            CXTypeKind.CXType_ULong => type.SizeOf is 4 ? "uint" : "ulong",
            CXTypeKind.CXType_LongLong => "long",
            CXTypeKind.CXType_ULongLong => "ulong",
            CXTypeKind.CXType_Float => "float",
            CXTypeKind.CXType_Double => "double",
            CXTypeKind.CXType_Half or CXTypeKind.CXType_Float16 => "Half",
            _ => null,
        };

    // ---- 名称 ----

    private protected static uint KeyOf(CXCursor declaration)
        => declaration.CanonicalCursor.Hash;

    /// <summary>
    /// 取得原生类型名；匿名类型优先使用为其命名的 typedef，否则使用合成名称。
    /// </summary>
    private string NativeTypeName(CXCursor declaration)
    {
        string spelling = declaration.Spelling.ToString();
        if (!declaration.IsAnonymous && spelling.Length is not 0)
            return spelling;

        var typedef = declaration.TypedefNameForAnonDecl;
        return typedef.IsNull
            ? $"anonymous_{++_anonymousCounter}"
            : typedef.Spelling.ToString();
    }

    private string EnsureTypeName(CXType type)
    {
        var shape = Unwrap(type);
        return shape.kind switch
        {
            CXTypeKind.CXType_Record => EnsureRecordName(shape.Declaration),
            CXTypeKind.CXType_Enum => EnsureEnumName(shape.Declaration),
            _ => MapType(shape, TypeUsage.Nested).Type,
        };
    }

    /// <summary>
    /// 声明位于系统头时，按另一趟已经生成的托管名引用它；不属于系统头或未开启外部库排除时返回 <c>null</c>。
    /// </summary>
    /// <remarks>
    /// 只分配名字、不写类型文件：调用方用 <c>-isystem</c> 划出的头文件属于外部库，
    /// 那些类型由另一趟生成在本命名空间之外，本趟的产物靠 C# 外层命名空间解析找到它们。
    /// 名字仍占用 <see cref="_usedTypeNames"/>，因此本趟自己的类型不会与外部库的名字撞车。
    /// </remarks>
    private string? TryImportType(CXCursor declaration, string conflictSuffix)
    {
        if (!options.ExcludeSystemHeaders)
            return null;

        uint key = KeyOf(declaration);
        if (_externalTypes.TryGetValue(key, out string? existing))
            return existing;

        if (!declaration.Location.IsInSystemHeader)
            return null;

        string name = AllocateManagedTypeName(
            EscapeIdentifier(TrimExternalPrefix(NativeTypeName(declaration)).Pascalize()),
            conflictSuffix);
        _externalTypes[key] = name;
        return name;
    }

    private string EnsureRecordName(CXCursor declaration)
    {
        uint key = KeyOf(declaration);

        if (_typeStates.TryGetValue(key, out var existing))
        {
            if (existing.Error is { } error)
                throw new NotSupportedException(error);

            return existing.Name;
        }

        // 系统头里的记录属于别的库：只按另一趟的名字引用，不生成定义（也不登记宿主/句柄）
        if (TryImportType(declaration, "Type") is { } imported)
            return imported;

        var definition = declaration.Definition;
        if (definition.IsNull)
        {
            // 是已登记的句柄宿主：直接回已有名，不再登记类型
            // CXCursor.Definition 对未定义记录会返回「形似游标」（其 IsNull 恒为 false），
            // 未定义的记录也可能走到这里；此时重复登记会多分配一个同样式类型名
            // （Xxx、XxxType、XxxTypeType…），因此必须先按句柄宿主表压制
            if (_handleHosts.TryGetValue(key, out var knownHandle))
                return knownHandle.Name;

            // 由子类登记的包装类型（例如 Qt 的信号连接句柄）已在识别阶段写好了骨架。
            // 头里登记过释放函数（void f(T*)）时，ReleaseHandle 必须真的调用它，否则句柄永远不会释放原生对象
            string? release = ReleaseFunctionOf(key);
            string? baseTypeName = ResolveHandleBaseType(declaration, key);
            string handleName = RegisterWrapperType(
                declaration,
                "_handle",
                (name, nativeName) => EmitHandleType(
                    name,
                    nativeName,
                    EscapeIdentifierOrNull(release),
                    disconnectFunctionName: null,
                    keepsCallbackContext: false,
                    baseTypeName: baseTypeName),
                out _);
            return handleName;
        }

        string nativeName = NativeTypeName(declaration);
        TypeState state = new(AllocateTypeName(nativeName, "Type"));
        _typeStates[key] = state;
        _hostKinds[key] = HostKind.Struct;
        _nativeSpellings[key] = nativeName;
        try
        {
            _typeSources[state.Name] = EmitRecord(definition, state.Name, nativeName);
        }
        catch (NotSupportedException ex)
        {
            state.Error = ex.Message;
            throw;
        }

        return state.Name;
    }

    private string EnsureEnumName(CXCursor declaration)
    {
        uint key = KeyOf(declaration);
        if (_typeStates.TryGetValue(key, out var existing))
        {
            if (existing.Error is { } error)
                throw new NotSupportedException(error);

            return existing.Name;
        }

        // 系统头里的枚举属于别的库：只按另一趟的名字引用
        if (TryImportType(declaration, "Type") is { } imported)
            return imported;

        var definition = declaration.Definition;
        if (definition.IsNull)
            throw new NotSupportedException($"枚举 {declaration.Spelling} 没有完整定义");

        string nativeName = NativeTypeName(declaration);
        TypeState state = new(AllocateTypeName(nativeName, "Type"));
        _typeStates[key] = state;
        _hostKinds[key] = HostKind.Enum;
        _nativeSpellings[key] = nativeName;
        try
        {
            _typeSources[state.Name] = EmitEnum(definition, state.Name);
        }
        catch (NotSupportedException ex)
        {
            state.Error = ex.Message;
            throw;
        }

        return state.Name;
    }

    /// <summary>
    /// 为匿名枚举合成一个具名枚举类型，返回托管类型名；同一枚举多次调用得到同一个名字。
    /// </summary>
    /// <remarks>
    /// C 里的 <c>enum { LOG_ERROR = 100, ... };</c> 没有类型名，枚举项因此没有可引用的托管类型。
    /// 但枚举项之间的公共前缀本身就是这组常量的语义分组（<c>LOG_</c>、<c>OBS_NAL_</c>），
    /// 去掉它之后剩下的部分就是成员名，于是可以合成一个 <c>Log</c> 枚举来承载它。
    /// 生成后枚举项不再单独产出常量：值已经在枚举里，重复的 <c>const</c> 只会多出一套入口。
    /// </remarks>
    private string EnsureAnonymousEnumName(CXCursor declaration)
    {
        uint key = KeyOf(declaration);
        if (_typeStates.TryGetValue(key, out var existing))
        {
            if (existing.Error is { } error)
                throw new NotSupportedException(error);

            return existing.Name;
        }

        string prefix = CommonEnumeratorPrefix(declaration);

        // 系统头里的匿名枚举同样只引用不生成；名字仍按「公共前缀」规则算，与另一趟一致
        if (options.ExcludeSystemHeaders && declaration.Location.IsInSystemHeader)
        {
            string externalName = prefix.Length is 0
                ? EscapeIdentifier(TrimExternalPrefix(NativeTypeName(declaration)).Pascalize())
                : EscapeIdentifier(PascalCaseName(TrimExternalPrefix(prefix)));
            _externalTypes[key] = AllocateManagedTypeName(externalName, prefix.Length is 0 ? "Type" : "Enum");
            return _externalTypes[key];
        }

        TypeState state = new(prefix.Length is 0
            // 枚举项之间没有公共词前缀时没有可用的语义名，退回按声明序号生成的匿名名
            ? AllocateTypeName(NativeTypeName(declaration), "Type")
            : AllocateManagedTypeName(EscapeIdentifier(PascalCaseName(TrimPrefix(prefix))), "Enum"));

        // 原生拼写用「enum <前缀>」这种稳定形式：匿名枚举的真实拼写里带源码绝对路径，
        // 既不跨机器稳定，也会让前后两趟按原生类型配对时对不上
        _nativeSpellings[key] = prefix.Length is 0 ? NativeTypeName(declaration) : "enum " + prefix;
        _typeStates[key] = state;
        _hostKinds[key] = HostKind.Enum;
        try
        {
            _typeSources[state.Name] = EmitAnonymousEnum(declaration, state.Name, prefix);
        }
        catch (NotSupportedException ex)
        {
            state.Error = ex.Message;
            throw;
        }

        return state.Name;
    }

    /// <summary>
    /// 枚举项的最长公共前缀，且回退到最后一个下划线（含），保证前缀停在词边界上。
    /// </summary>
    /// <remarks>
    /// 直接取最长公共前缀会停在词中间：<c>OBS_NAL_SLICE</c> 与 <c>OBS_NAL_SLICE_DPA</c> 的公共前缀是
    /// <c>OBS_NAL_SLICE</c>，成员名会剩下空串与 <c>DPA</c>；回退到最后一个下划线后前缀是 <c>OBS_NAL_</c>，
    /// 成员名才是 <c>SLICE</c> 与 <c>SLICE_DPA</c>。
    /// 一个下划线都没有可回退时返回空串，由调用方退回按声明生成的匿名名。
    /// </remarks>
    private static string CommonEnumeratorPrefix(CXCursor definition)
    {
        int count = definition.NumEnumerators;
        if (count is 0)
            return "";

        string prefix = definition.GetEnumerator(0).Spelling.ToString();
        for (int i = 1; i < count; i++)
        {
            string spelling = definition.GetEnumerator((uint)i).Spelling.ToString();
            int length = 0;
            while (length < prefix.Length && length < spelling.Length && prefix[length] == spelling[length])
                length++;

            prefix = prefix[..length];
        }

        int boundary = prefix.LastIndexOf('_');
        return boundary < 0 ? "" : prefix[..(boundary + 1)];
    }

    /// <summary>
    /// 分配一个全局唯一的托管类型名；重名时追加 <paramref name="conflictSuffix"/> 直到不冲突。
    /// </summary>
    /// <remarks>
    /// 子类生成的公开类型（例如 Qt 事件参数）也走这里，保证与既有类型不重名。
    /// </remarks>
    private protected string AllocateTypeName(string nativeName, string conflictSuffix)
    {
        // 托管类型名去掉配置的前缀；原生拼写（注释与 <c>EntryPoint</c>）保持不变
        string name = EscapeIdentifier(TrimPrefix(nativeName).Pascalize());
        return AllocateManagedTypeName(name, conflictSuffix);
    }

    /// <summary>
    /// 用一个已算好的托管基名分配全局唯一的类型名；重名时追加 <paramref name="conflictSuffix"/> 直到不冲突。
    /// </summary>
    /// <remarks>
    /// 匿名枚举的类型名不是从原生拼写推出来的（匿名类型没有拼写），必须由调用方先算好再交给这里，
    /// 因此把「命名」与「查重」拆成两步。
    /// </remarks>
    private protected string AllocateManagedTypeName(string baseName, string conflictSuffix)
    {
        string name = baseName;
        while (!_usedTypeNames.Add(name))
            name += conflictSuffix;

        return name;
    }

    /// <summary>
    /// 把全大写或蛇形拼写转成帕斯卡命名（<c>LOG_ERROR</c> → <c>LogError</c>，<c>LOG_</c> → <c>Log</c>）。
    /// </summary>
    /// <remarks>
    /// 不能直接用 <c>Pascalize</c>：它只按下划线切词，而全大写单词在「先小写首字母再还原」的往返中恒等，
    /// <c>LOG_ERROR</c> 会得到 <c>LOGERROR</c>（下划线被吃掉、单词没有被拆开）。
    /// 先 <c>Kebaberize</c> 把每个词压成小写并用连字符分隔，再切掉尾部的连字符——枚举项的公共前缀总是回退到
    /// 最后一个下划线，所以输入常以 <c>_</c> 结尾，转换后会留下一个尾部连字符——
    /// 最后 <c>Pascalize</c> 才能得到逐词首字母大写的名字。
    /// </remarks>
    private static string PascalCaseName(string name)
        => name.Kebaberize().Trim('-').Pascalize();

    private protected string? EscapeIdentifierOrNull(string? name)
        => name is { Length: > 0 } ? EscapeIdentifier(name) : null;

    /// <summary>
    /// 前缀的匹配键：去掉下划线并忽略大小写，使 <c>obs</c>、<c>obs_</c>、<c>OBS_</c> 等价。
    /// </summary>
    private static string TrimPrefixKey(string prefix)
        => prefix.Replace("_", "", StringComparison.Ordinal).ToUpperInvariant();

    /// <summary>
    /// 按 <see cref="ICBindingGeneratorOptions.TrimPrefixes"/> 逐个剥掉原生前缀，返回剩余部分。
    /// </summary>
    /// <remarks>
    /// 只用于派生<b>托管标识符</b>：原生符号名、<c>EntryPoint</c>、库名与注释仍然使用原始拼写。
    /// 逐个剥掉而不是只剥一个，是为了让 <c>obs_</c> 与 <c>obs_source_</c> 同时给出时一次生效。
    /// 两种情况下这一条前缀不剥、保留原名：剥完为空（整个名字就是前缀），以及剥完以数字开头
    /// （<c>obs123</c> → <c>123</c>）。后者说明前缀与名字之间没有词边界，剥掉只会剩下
    /// <c>_123</c> 这种看不出出处的标识符。
    /// </remarks>
    private protected string TrimPrefix(string name)
        => StripPrefixes(name, _trimPrefixes);

    /// <summary>
    /// 按 <see cref="ICBindingGeneratorOptions.ExternalTrimPrefixes"/> 剥掉原生前缀，用于系统头里的外部库类型。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="TrimPrefix"/> 规则相同，只是前缀集合换成另一趟的：外部库的类型必须与另一趟同名，
    /// 否则外层命名空间解析不到（例如前端趟按 <c>ObsFrontend</c> 剥完会得到 <c>ObsScene</c>）。
    /// </remarks>
    private string TrimExternalPrefix(string name)
        => StripPrefixes(name, _externalTrimPrefixes);

    /// <summary>
    /// 按给定的前缀集合逐个剥掉原生前缀，返回剩余部分。
    /// </summary>
    /// <remarks>
    /// 两种情况下这一条前缀不剥、保留原名：剥完为空（整个名字就是前缀），以及剥完以数字开头
    /// （<c>obs123</c> → <c>123</c>）。后者说明前缀与名字之间没有词边界，剥掉只会剩下
    /// <c>_123</c> 这种看不出出处的标识符。
    /// </remarks>
    private static string StripPrefixes(string name, string[] prefixes)
    {
        string remainder = name;
        foreach (string prefix in prefixes)
        {
            int length = MatchingPrefixLength(remainder, prefix);
            if (length is 0 || length >= remainder.Length)
                continue;

            string candidate = TrimLeadingUnderscores(remainder[length..]);
            if (candidate.Length is 0 || char.IsDigit(candidate[0]))
                continue;

            remainder = candidate;
        }

        return remainder;
    }

    /// <summary>
    /// 若 <paramref name="name"/> 以 <paramref name="prefixKey"/> 开头，返回该前缀在原串中的字符长度；否则返回 0。
    /// </summary>
    /// <remarks>
    /// 原串里的下划线可有可无，逐字符比对时不消耗它们，因此返回的长度能直接用于切片。
    /// 前缀之后必须是词边界：<c>obs</c> 命中 <c>obs_emit</c> 与 <c>obsEmit</c>，
    /// 但不命中 <c>obsidian</c>，避免把不属于前缀的单词从中间切断。
    /// 前缀内部的下划线也不参与比对，因此 <c>cpp_shim_X</c> 会被 <c>cppshim</c> 这类写法剥掉。
    /// </remarks>
    private static int MatchingPrefixLength(string name, string prefixKey)
    {
        // 候选结尾不止一个：下划线在前缀内部时，前缀之后可能紧跟这个名字自己的下划线
        //（枚举项 SAMPLE_X_STATE_IDLE 剥掉 sample 之后应剩下 X_STATE_IDLE，而不是 _STATE_IDLE）
        int index = 0;
        int matched = 0;
        foreach (char expected in prefixKey)
        {
            while (index < name.Length && name[index] is '_')
                index++;

            if (index >= name.Length || char.ToUpperInvariant(name[index]) != expected)
                return 0;

            index++;
            matched = index;
        }

        return matched;
    }

    /// <summary>
    /// 去掉 <paramref name="name"/> 开头的下划线；名字以下划线为主时（例如枚举项）属正常写法。
    /// </summary>
    private static string TrimLeadingUnderscores(string name)
        => name.TrimStart('_');

    private protected string EscapeIdentifier(string name)
    {
        if (name.Length is 0)
            return "_";

        int prefix = char.IsDigit(name[0]) ? 1 : 0;
        string identifier = string.Create(name.Length + prefix, (name, prefix), static (span, state) =>
        {
            if (state.prefix is 1)
                span[0] = '_';

            for (int i = 0; i < state.name.Length; i++)
            {
                char character = state.name[i];
                span[i + state.prefix] = char.IsLetterOrDigit(character) || character is '_' ? character : '_';
            }
        });
        return options.Keywords.Contains(identifier) ? "@" + identifier : identifier;
    }

    private static bool IsIdentifier(string name)
    {
        if (name.Length is 0 || !(char.IsLetter(name[0]) || name[0] is '_'))
            return false;

        foreach (char character in name)
        {
            if (!char.IsLetterOrDigit(character) && character is not '_')
                return false;
        }

        return true;
    }

    // ---- 阶段 1：类型定义 ----

    private string EmitRecord(CXCursor definition, string name, string nativeName)
    {
        long size = definition.Type.SizeOf;
        if (size is <= 0)
            throw new NotSupportedException($"类型 {name} 的大小未知，无法生成布局");

        List<string> members = [];
        Dictionary<long, string> bitFieldStorages = [];
        int index = 0;

        for (int i = 0; i < definition.NumFields; i++)
        {
            var field = definition.GetField((uint)i);
            index++;
            long offset = field.OffsetOfField / 8;
            string nativeFieldName = field.Spelling.ToString();

            if (field.IsBitField)
            {
                // 位域没有直接对应物，按存储单元暴露为私有字段，保证结构体大小与偏移正确。
                // OffsetOfField 是位偏移，需要向下对齐到存储单元的起点，否则同一单元内的多个位域会生成重叠字段。
                long storageSize = field.Type.SizeOf;
                long storageOffset = storageSize is > 0 ? offset / storageSize * storageSize : offset;
                string storage = BitFieldStorage(field.Type);
                if (bitFieldStorages.TryAdd(storageOffset, storage))
                {
                    // 匿名位域（含零宽位域）只影响布局，没有可暴露的名称为其标注
                    string label = field.IsUnnamedBitfield ? "（匿名）" : nativeFieldName;
                    members.Add($"    // 位域 {label} 无法直接映射，按 {storage} 存储单元处理");
                    members.Add($"    [FieldOffset({storageOffset})] private {storage} _bitfield{storageOffset};");
                }

                continue;
            }

            var fieldShape = Unwrap(field.Type);
            if (fieldShape.kind is CXTypeKind.CXType_IncompleteArray)
            {
                members.Add($"    // 柔性数组字段 {nativeFieldName} 长度不固定，已跳过");
                continue;
            }

            if (fieldShape.kind is CXTypeKind.CXType_ConstantArray && fieldShape.NumElements is <= 0)
            {
                members.Add($"    // 零长度数组字段 {nativeFieldName} 不占据存储空间，已跳过");
                continue;
            }

            string fieldName = nativeFieldName.Length is 0
                ? $"Anonymous{index}"
                : EscapeIdentifier(TrimPrefix(nativeFieldName));
            string fieldType = MapFieldType(field.Type, name, fieldName);
            members.Add("    /// <summary>");
            members.Add($"    /// 原生字段类型：<c>{XmlEscape(field.Type.Spelling.ToString())}</c>。");
            members.Add("    /// </summary>");
            members.Add($"    [FieldOffset({offset})] public {fieldType} {fieldName};");
        }

        string rawType = definition.Type.Spelling.ToString();
        if (rawType.Contains("(unnamed", StringComparison.Ordinal)
            || rawType.Contains("(anonymous", StringComparison.Ordinal))
        {
            // 匿名类型的内置拼写包含源码绝对路径，改为稳定的合成名称
            string keyword = definition.kind is CXCursorKind.CXCursor_UnionDecl ? "union" : "struct";
            rawType = $"{keyword} {nativeName}";
        }

        using var writer = CreateWriter();
        writer.WriteLine("/// <summary>");
        writer.Write("/// 原生类型：<c>");
        writer.Write(XmlEscape(rawType));
        writer.WriteLine("</c>。");
        writer.WriteLine("/// </summary>");
        writer.Write("[StructLayout(LayoutKind.Explicit, Size = ");
        writer.Write(size.ToString(CultureInfo.InvariantCulture));
        writer.WriteLine(")]");
        writer.Write("public unsafe partial struct ");
        writer.WriteLine(name);
        writer.WriteLine("{");
        foreach (string member in members)
            writer.WriteLine(member);

        writer.Write("}");
        return writer.ToString();
    }

    /// <summary>
    /// 生成句柄类型（<c>SafeHandle</c> 派生类）。
    /// </summary>
    /// <remarks>
    /// 信号连接的宿主句柄还要保管回调的 <c>GCHandle</c>：原生在连接期间一直持有这个用户数据指针，
    /// 因此上下文必须活到连接断开为止，由 <c>ReleaseHandle</c> 在断开原生连接后解除固定。
    /// </remarks>
    /// <param name="name">托管类型名（可能已剥掉前缀）。</param>
    /// <param name="nativeName">
    /// 原生记录名；注释按它写，前缀剥离不影响注释，便于与头文件对照。为空时用托管名。
    /// </param>
    /// <param name="releaseFunc">普通句柄的释放函数；为 null 时 <c>ReleaseHandle</c> 只返回 <c>true</c>。</param>
    /// <param name="disconnectFunctionName">连接句柄的断开函数（与释放函数相同时可只给后者）。</param>
    /// <param name="keepsCallbackContext">是否保管回调上下文（信号连接句柄）。</param>
    /// <param name="baseTypeName"></param>
    private protected string EmitHandleType(
        string name,
        string nativeName,
        string? releaseFunc,
        string? disconnectFunctionName,
        bool keepsCallbackContext = false,
        string? baseTypeName = null)
    {
        string escapedNative = XmlEscape((nativeName.Length is 0 ? name : nativeName) + "*");
        string summarySuffix = keepsCallbackContext
            ? "的不透明句柄；同时保管回调上下文，释放时一并断开原生连接。"
            : "的不透明句柄。";
        // 基类型优先使用 C++ 父类；否则回退到 --safe-handle-base-type 指定的基类
        string baseType = baseTypeName ?? options.SafeHandleBaseType;
        // 显式转成 nint：句柄还可能有一个吃枚举的 create 构造函数，字面量 0 在两个重载之间会有二义性（CS0121）
        string newModifier = baseTypeName is not null ? "new " : string.Empty;
        string contextMember = keepsCallbackContext
            ? "\r\n    internal GCHandle? Context { get; set; }\r\n"
            : string.Empty;
        string releaseSummary = keepsCallbackContext
            ? """
                /// <summary>
                /// 断开原生连接并释放上下文；显式 Dispose 立即生效，忘记时由终结器兜底，
                /// 重复调用与回调执行期间的调用都是安全的。
                /// </summary>

            """
            : string.Empty;
        string releaseBody = keepsCallbackContext
            ? $$"""
                    // 先断开原生连接，确保释放后不会再有回调指向这个上下文
                    {{releaseFunc ?? disconnectFunctionName}}(handle);

                    if (Context is { } context)
                    {
                        Context = null;
                        context.Free();
                    }
            """
            : releaseFunc is not null
                ? $"        {releaseFunc}(handle);"
                : string.Empty;

        string releaseBlock = releaseBody.Length is 0
            ? "        return true;"
            : $"{releaseBody}\r\n        return true;";

        return $$"""
            /// <summary>
            /// 原生类型：<c>{{escapedNative}}</c> {{summarySuffix}}
            /// </summary>
            public unsafe partial class {{name}} : {{baseType}}
            {
                public override bool IsInvalid => handle is 0;

                /// <summary>
                /// 表示「空句柄」的共享实例；句柄类型不可为 null，需要表达缺省值时用它。
                /// </summary>
                public static {{newModifier}}{{name}} Null => field ??= new((nint)0, false);
            {{contextMember}}
                /// <summary>
                /// 用指定的原生指针构造句柄。
                /// </summary>
                /// <param name="handle">原生对象指针；<c>0</c> 表示无效句柄。</param>
                /// <param name="ownsHandle">
                /// 是否接管所有权。<c>true</c> 时释放句柄即释放并断开原生对象；
                /// <c>false</c> 时句柄只借用原生对象，释放不产生原生副作用。
                /// </param>
                public {{name}}(nint handle, bool ownsHandle) : base(handle, ownsHandle)
                {
                }

                /// <summary>
                /// 构造一个无效句柄；原生对象需通过静态工厂或带参数的构造函数创建。
                /// </summary>
                public {{name}}() : base(0, false)
                {
                }

            {{releaseSummary}}    protected override bool ReleaseHandle()
                {
            {{releaseBlock}}
                }
            }
            """;
    }

    private string MapFieldType(CXType type, string owner, string fieldName)
    {
        var shape = Unwrap(type);
        if (shape.kind is CXTypeKind.CXType_ConstantArray)
        {
            long count = shape.NumElements;
            if (count is <= 0 or > 1_000_000)
                throw new NotSupportedException($"数组 {fieldName} 的长度 {count} 无法生成 InlineArray");

            string bufferName = AllocateTypeName($"{owner}_{fieldName.AsSpan().TrimStart('@')}_buffer", "Buffer");
            // 多维数组的元素本身也是定长数组，需要继续生成嵌套的缓冲区类型
            string element = MapFieldType(shape.ArrayElementType, bufferName, "Element");

            using var writer = CreateWriter();
            writer.WriteLine("/// <summary>");
            writer.Write("/// 定长数组缓冲区：<c>");
            writer.Write(XmlEscape(shape.Spelling.ToString()));
            writer.WriteLine("</c>。");
            writer.WriteLine("/// </summary>");
            writer.Write("[InlineArray(");
            writer.Write(count.ToString(CultureInfo.InvariantCulture));
            writer.WriteLine(")]");
            writer.Write("public partial struct ");
            writer.WriteLine(bufferName);
            writer.WriteLine("{");
            writer.Write("    private ");
            writer.Write(element);
            writer.WriteLine(" _element0;");
            writer.Write("}");
            _typeSources[bufferName] = writer.ToString();
            return bufferName;
        }

        return MapType(type, TypeUsage.Field).Type;
    }

    private static string BitFieldStorage(CXType type)
    {
        long size = type.SizeOf;
        bool unsigned = type.IsUnsigned;
        return (size, unsigned) switch
        {
            (1, true) => "byte",
            (1, false) => "sbyte",
            (2, true) => "ushort",
            (2, false) => "short",
            (8, true) => "ulong",
            (8, false) => "long",
            (_, true) => "uint",
            _ => "int",
        };
    }

    private string EmitEnum(CXCursor definition, string name)
    {
        var underlying = definition.EnumDecl_IntegerType;
        string underlyingName = EnumUnderlyingType(underlying);
        bool unsigned = underlying.IsUnsigned;

        using var writer = CreateWriter();
        writer.WriteLine("/// <summary>");
        writer.Write("/// 原生类型：<c>");
        writer.Write(XmlEscape(definition.Type.Spelling.ToString()));
        writer.WriteLine("</c>。");
        writer.WriteLine("/// </summary>");
        writer.Write("public enum ");
        writer.Write(name);
        writer.Write(" : ");
        writer.WriteLine(underlyingName);
        writer.WriteLine("{");

        for (int i = 0; i < definition.NumEnumerators; i++)
        {
            var constant = definition.GetEnumerator((uint)i);
            string value = unsigned
                ? constant.EnumConstantDeclUnsignedValue.ToString(CultureInfo.InvariantCulture)
                : constant.EnumConstantDeclValue.ToString(CultureInfo.InvariantCulture);
            writer.Write("    ");
            writer.Write(EscapeIdentifier(TrimPrefix(constant.Spelling.ToString())));
            writer.Write(" = ");
            writer.Write(value);
            writer.WriteLine(",");
        }

        writer.Write("}");
        return writer.ToString();
    }

    /// <summary>
    /// 生成匿名枚举合成的具名枚举定义：成员名去掉公共前缀后转帕斯卡命名，注释保留原生拼写。
    /// </summary>
    private string EmitAnonymousEnum(CXCursor definition, string name, string prefix)
    {
        var underlying = definition.EnumDecl_IntegerType;
        bool unsigned = underlying.IsUnsigned;
        string underlyingName = EnumUnderlyingType(underlying);

        using var writer = CreateWriter();
        writer.WriteLine("/// <summary>");
        writer.WriteLine($"/// 原生类型：<c>{XmlEscape("enum " + prefix)}</c>（匿名枚举，按枚举项公共前缀命名）。");
        writer.WriteLine("/// </summary>");
        writer.Write("public enum ");
        writer.Write(name);
        writer.Write(" : ");
        writer.WriteLine(underlyingName);
        writer.WriteLine("{");

        for (int i = 0; i < definition.NumEnumerators; i++)
        {
            var constant = definition.GetEnumerator((uint)i);
            string nativeName = constant.Spelling.ToString();
            string memberSuffix = nativeName.Length > prefix.Length ? nativeName[prefix.Length..] : nativeName;
            string value = unsigned
                ? constant.EnumConstantDeclUnsignedValue.ToString(CultureInfo.InvariantCulture)
                : constant.EnumConstantDeclValue.ToString(CultureInfo.InvariantCulture);
            writer.WriteLine("    /// <summary>");
            writer.WriteLine($"    /// 原生枚举项：<c>{XmlEscape(nativeName)}</c>。");
            writer.WriteLine("    /// </summary>");
            writer.WriteLine($"    {EscapeIdentifier(PascalCaseName(TrimPrefix(memberSuffix)))} = {value},");
        }

        writer.Write("}");
        return writer.ToString();
    }

    private static string EnumUnderlyingType(CXType type)
    {
        var canonical = type.CanonicalType;
        long size = canonical.SizeOf;
        bool unsigned = canonical.IsUnsigned;
        return (size, unsigned) switch
        {
            (1, true) => "byte",
            (1, false) => "sbyte",
            (2, true) => "ushort",
            (2, false) => "short",
            (8, true) => "ulong",
            (8, false) => "long",
            (_, true) => "uint",
            _ => "int",
        };
    }

    // ---- 句柄创建/释放函数识别 ----

    private void ScanHandleFunctions(IEnumerable<CXCursor> functions)
    {
        foreach (var function in functions)
        {
            string name = function.Spelling.ToString();
            if (name.Length is 0)
                continue;

            var result = function.ResultType;
            if (result.CanonicalType.kind is CXTypeKind.CXType_Void
                && function.NumArguments is 1
                && LooksLikeRelease(name)
                && TryGetOpaqueRecord(function.GetArgument(0).Type, out var releaseTarget))
            {
                _releaseFunctions.TryAdd(KeyOf(releaseTarget), name);
                continue;
            }

            // 构造函数可能带参数（C++ 的 type_new(...)），因此不限定参数个数
            if (LooksLikeCreate(name)
                && TryGetOpaqueRecord(result, out var createTarget))
            {
                uint createKey = KeyOf(createTarget);
                if (!_createFunctions.TryGetValue(createKey, out var creates))
                    _createFunctions[createKey] = creates = [with(StringComparer.Ordinal)];

                creates.Add(name);
            }
        }
    }

    private static bool LooksLikeRelease(string name)
        => name.Contains("destroy", StringComparison.OrdinalIgnoreCase)
            || name.Contains("release", StringComparison.OrdinalIgnoreCase)
            || name.Contains("close", StringComparison.OrdinalIgnoreCase)
            || name.Contains("delete", StringComparison.OrdinalIgnoreCase)
            || name.Contains("dispose", StringComparison.OrdinalIgnoreCase)
            || name.Contains("finalize", StringComparison.OrdinalIgnoreCase)
            || name.Contains("dealloc", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("_free", StringComparison.OrdinalIgnoreCase);

    private static bool LooksLikeCreate(string name)
        => name.Contains("create", StringComparison.OrdinalIgnoreCase)
            || name.Contains("alloc", StringComparison.OrdinalIgnoreCase)
            || name.Contains("new", StringComparison.OrdinalIgnoreCase)
            || name.Contains("open", StringComparison.OrdinalIgnoreCase);

    private static bool TryGetOpaqueRecord(CXType type, out CXCursor declaration)
    {
        declaration = default;
        if (type.CanonicalType.kind is not CXTypeKind.CXType_Pointer)
            return false;

        var pointee = type.CanonicalType.PointeeType;
        if (pointee.CanonicalType.kind is not CXTypeKind.CXType_Record)
            return false;

        var candidate = pointee.CanonicalType.Declaration;
        if (!candidate.Definition.IsNull)
            return false;

        declaration = candidate;
        return true;
    }

    private static bool TryGetIndirectRecord(CXType type, out CXCursor declaration, out bool undefined)
    {
        declaration = default;
        undefined = false;

        var shape = ClangCollector.UnwrapType(type);
        if (shape.kind is not CXTypeKind.CXType_Pointer)
            return false;

        var pointee = ClangCollector.UnwrapType(shape.PointeeType);
        var candidate = pointee.kind switch
        {
            CXTypeKind.CXType_Record => pointee.Declaration,
            // 未见定义的记录在 clang 里常常是 elaborated 类型（拼写就是记录名）
            CXTypeKind.CXType_Elaborated => pointee.Declaration,
            _ => default,
        };

        if (candidate.IsNull)
            return false;

        var definition = candidate.Definition;
        declaration = candidate;
        undefined = definition.CanonicalCursor.Hash == candidate.CanonicalCursor.Hash;
        return true;
    }

    private bool IsHandleFunction(CXCursor declaration)
    {
        uint key = KeyOf(declaration);
        return IsReleaseFunctionOf(key) || IsCreateFunctionOf(key);
    }

    /// <summary>
    /// 当前被分析的函数是否为该句柄的释放（或创建）函数。
    /// </summary>
    /// <remarks>
    /// <see cref="_currentFunction"/> 只有真正进入分析阶段才非空，这里按「是否登记为该句柄的释放/创建函数」
    /// 直接判定，无需依赖当前函数名：分析阶段内一个函数只可能属于它自己登记的那组函数。
    /// </remarks>
    private bool IsReleaseFunctionOf(uint handleKey)
        => _currentFunction is not null
            && _releaseFunctions.TryGetValue(handleKey, out string? release)
            && release == _currentFunction;

    private bool IsCreateFunctionOf(uint handleKey)
        => _currentFunction is not null
            && _createFunctions.TryGetValue(handleKey, out var creates)
            && creates.Contains(_currentFunction);

    // ---- 宿主 ----

    /// <summary>
    /// 建立宿主表；枚举不能承载成员，因此不作为宿主，其派生函数统一归入 <c>NativeMethods</c>。
    /// </summary>
    private void BuildHosts()
    {
        foreach (var host in _handleHosts.Values)
            _hosts.Add(host);

        // 句柄宿主（含子类在识别阶段登记的包装类型）：登记在类型处理阶段，宿主表在这里统一收口
        foreach ((uint key, var state) in _typeStates)
        {
            if (_hostKinds.GetValueOrDefault(key) is not HostKind.Handle || _handleHosts.ContainsKey(key))
                continue;

            HostInfo host = new(state.Name, key, HostKind.Handle, _nativeSpellings.GetValueOrDefault(key, ""));
            _handleHosts[key] = host;
            _hosts.Add(host);
        }

        foreach ((uint key, var state) in _typeStates)
        {
            if (state.Error is not null || _hostKinds.GetValueOrDefault(key) is not HostKind.Struct)
                continue;

            _hosts.Add(new HostInfo(state.Name, key, HostKind.Struct, _nativeSpellings.GetValueOrDefault(key, "")));
        }

        string nativeMethodsName = EscapeIdentifier(options.DefaultNativeMethodsClassName);
        _nativeMethodsHost = new HostInfo(nativeMethodsName, 0, HostKind.NativeMethods, "");
    }

    /// <summary>
    /// 以最长前缀匹配函数所属宿主；无法匹配时归入 <c>NativeMethods</c>。
    /// </summary>
    /// <remarks>
    /// 宿主表由 <c>BuildHosts</c> 建立，但连接导出的识别早于它，因此这里按需生成默认宿主，
    /// 不能让 <see cref="_nativeMethodsHost"/> 为空。
    /// </remarks>
    private protected HostInfo ResolveHost(string functionName, out string remainder)
    {
        _nativeMethodsHost ??= new HostInfo(
            EscapeIdentifier(options.DefaultNativeMethodsClassName),
            0,
            HostKind.NativeMethods,
            "");

        HostInfo? best = null;
        string bestPrefix = "";

        foreach (var host in _hosts)
        {
            foreach (string prefix in PrefixCandidates(host))
            {
                if (prefix.Length is 0)
                    continue;

                if (prefix.Length <= bestPrefix.Length)
                    continue;

                if (!functionName.StartsWith(prefix + "_", StringComparison.OrdinalIgnoreCase))
                    continue;

                best = host;
                bestPrefix = prefix;
            }
        }

        if (best is null)
        {
            remainder = functionName;
            return _nativeMethodsHost!;
        }

        remainder = functionName[(bestPrefix.Length + 1)..];
        return best;
    }

    private static IEnumerable<string> PrefixCandidates(HostInfo host)
    {
        if (host.NativeSpelling.Length is 0)
            yield break;

        yield return host.NativeSpelling;

        string underscore = host.NativeSpelling.Underscore();
        if (underscore.Length is not 0 && underscore != host.NativeSpelling)
            yield return underscore;
    }

    // ---- 包装类型 ----

    /// <summary>
    /// 普通句柄骨架：头里没有可登记的释放函数，<c>ReleaseHandle</c> 只返回 <c>true</c>。
    /// </summary>
    /// <remarks>
    /// 只出现在函数签名里的不透明记录（回调里的裸指针形参等）走这里；带释放函数的句柄由子类按需重写。
    /// </remarks>
    private protected string EmitPlainHandleType(string name, string nativeName)
        => EmitHandleType(name, nativeName, releaseFunc: null, disconnectFunctionName: null, keepsCallbackContext: false);

    /// <summary>
    /// 子类扩展点：登记释放函数（<c>void f(T*)</c>）后重写句柄骨架，使 <c>ReleaseHandle</c> 与之对应。
    /// </summary>
    private protected void RewriteHandleType(string handleName, Func<string, string> emitSkeleton)
        => _typeSources[handleName] = emitSkeleton(handleName);

    /// <summary>
    /// 子类扩展点：记录一个不透明记录的释放函数，返回是否新登记。
    /// </summary>
    private protected bool TryRegisterReleaseFunction(uint key, string nativeName)
        => _releaseFunctions.TryAdd(key, nativeName);

    /// <summary>
    /// 子类扩展点：把释放函数相关的托管导入声明写进指定宿主的 <c>partial</c> 分片。
    /// </summary>
    private protected void WriteHostImportParts(string hostName, IEnumerable<string> imports)
    {
        List<string> sources = [.. imports];
        if (sources.Count is 0)
            return;

        WriteParts(options.NativeMethodOutput, new HostInfo(hostName, 0, HostKind.Handle, ""), ".g.n.", sources);
    }

    /// <summary>
    /// 子类扩展点：生成一条导入声明（<c>LibraryImport</c> + 调用约定 + 形参列表）。
    /// </summary>
    /// <remarks>
    /// 形参按原生指针写成 <c>nint</c>：句柄的 <c>ReleaseHandle</c> 手里只有 handle 值，
    /// 此时句柄正处于「置无效」的过程中，再按 <c>SafeHandle</c> 封送只会多一次危险操作。
    /// </remarks>
    private protected string BuildImportDeclaration(FunctionInfo info, string memberName, string access)
    {
        using var source = CreateWriter();
        source.WriteLine("/// <summary>");
        source.Write("/// 原生声明：<c>");
        source.Write(XmlEscape(NativeSignature(info.Cursor, info.NativeName, info.IsVariadic)));
        source.WriteLine("</c>");
        source.WriteLine("/// </summary>");
        source.Write("[LibraryImport(\"");
        source.Write(Escape(LibraryOf(info.NativeName)));
        source.Write("\", EntryPoint = \"");
        source.Write(Escape(info.NativeName));
        source.WriteLine("\")]");
        source.Write("[UnmanagedCallConv(CallConvs = [typeof(");
        source.Write(info.CallConv);
        source.WriteLine(")])]");
        source.Write(access);
        source.Write(" static partial void ");
        source.Write(memberName);
        source.Write('(');
        source.Write(string.Join(
            ", ",
            info.Parameters.Select(parameter => parameter.NativeType.CanonicalType.kind is CXTypeKind.CXType_Pointer
                ? "nint " + parameter.Name
                : FormatParameter(parameter, includeAttributes: false, includeNativeComment: true))));
        source.Write(");");
        return source.ToString();
    }

    /// <summary>
    /// 子类扩展点：查已分析的函数（按原生符号名）。
    /// </summary>
    private protected FunctionInfo? FunctionNamed(string nativeName)
    {
        foreach (var function in _functions)
        {
            if (function.NativeName == nativeName)
                return function;
        }

        return null;
    }

    /// <summary>
    /// 子类扩展点：句柄宿主的原生记录能否在回调签名等「只接受 blittable」的位置直接使用。
    /// </summary>
    private protected static bool IsOpaqueRecordSpelling(string spelling)
        => !spelling.StartsWith("struct ", StringComparison.Ordinal) && spelling.Length is not 0;

    /// <summary>
    /// 子类扩展点：文件级辅助声明（例如连接上下文类型）挂到宿主，随宿主的首个文件写出。
    /// </summary>
    private protected static void AddFileScopedDeclaration(HostInfo host, string typeName, string source)
        => host.FileScopedDeclarations[typeName] = source;

    /// <summary>
    /// 子类扩展点：登记一个独立的公开类型，写成 <c>&lt;类型名&gt;.g.d.cs</c>。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="AddFileScopedDeclaration"/> 相对：那种声明只能是 <c>file</c> 级、仅供宿主内部使用；
    /// 需要被调用方直接引用的类型（例如事件参数）走这里，和其他类型定义一样单独成文件。
    /// </remarks>
    private protected void AddPublicType(string name, string source)
        => _typeSources[name] = source;

    /// <summary>
    /// 子类扩展点：往宿主类型**内部**追加一段成员源码（字段、实例属性等）。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="AddFileScopedDeclaration"/> 的区别是位置：那个追加在文件末尾、类之外，
    /// 只能写 <c>file</c> 级类型；实例字段必须落在类内，否则会成为类外的野声明。
    /// </remarks>
    private protected static void AddHostMember(HostInfo host, string source)
        => host.Members.Add(source);

    /// <summary>
    /// 取指针（或其 typedef）指向类型的拼写；不是指针时返回空串。
    /// </summary>
    private protected static string PointeeName(CXType type)
    {
        var shape = ClangCollector.UnwrapType(type);
        return shape.kind is CXTypeKind.CXType_Pointer
            ? ClangCollector.UnwrapType(shape.PointeeType).Spelling.ToString()
            : "";
    }

    /// <summary>
    /// 子类扩展点：判断某个原生记录是否是「签名引入、未定义的不透明记录」；是时返回其声明游标。
    /// </summary>
    private protected static bool TryGetSignatureRecord(CXType type, out CXCursor declaration)
        => TryGetIndirectRecord(type, out declaration, out bool undefined) && undefined;

    /// <summary>
    /// 子类扩展点：记录是否已经被登记过（类型或句柄宿主）。
    /// </summary>
    private protected bool IsRegisteredRecord(CXCursor declaration)
        => _typeStates.ContainsKey(KeyOf(declaration)) || _handleHosts.ContainsKey(KeyOf(declaration));

    /// <summary>
    /// 子类扩展点：原生记录的拼写（去掉声明属性），用于按名字匹配释放函数。
    /// </summary>
    private protected static string RecordNameOf(CXType type)
        => StripDeclarationAttributes(PointeeName(type));

    /// <summary>
    /// 子类扩展点：断言游标的定义是否为空（未定义记录）。
    /// </summary>
    private protected static bool IsUndefinedRecord(CXCursor declaration)
        => declaration.Definition.IsNull;

    /// <summary>
    /// 子类扩展点：登记过的包装类型（句柄类名）→ 原生拼写，用于找释放函数。
    /// </summary>
    private protected IEnumerable<(uint Key, string HandleName, string NativeName)> WrapperTypes()
    {
        foreach ((uint key, var state) in _typeStates)
        {
            if (_hostKinds.GetValueOrDefault(key) is HostKind.Handle)
                yield return (key, state.Name, _nativeSpellings.GetValueOrDefault(key, ""));
        }
    }

    /// <summary>
    /// 剥掉声明属性（<c>__declspec(...)</c> / <c>__attribute__(...)</c>）后返回记录名。
    /// </summary>
    private static string StripDeclarationAttributes(string spelling)
    {
        var value = spelling.AsSpan().Trim();
        bool modified = false;

        foreach (string attribute in (string[])["__declspec(", "__attribute__(", "__attribute ("])
        {
            int index = value.IndexOf(attribute, StringComparison.Ordinal);
            while (index >= 0)
            {
                int depth = 0;
                int end = index + attribute.Length - 1;
                for (; end < value.Length; end++)
                {
                    if (value[end] is '(')
                        depth++;
                    else if (value[end] is ')' && --depth is 0)
                        break;
                }

                int cut = end < value.Length ? end + 1 : value.Length;
                value = string.Concat(value[..index], value[cut..]).AsSpan().Trim();
                modified = true;
                index = value.IndexOf(attribute, StringComparison.Ordinal);
            }
        }

        return modified || value.Length != spelling.Length ? value.ToString() : spelling;
    }

    // ---- 函数分析 ----

}
