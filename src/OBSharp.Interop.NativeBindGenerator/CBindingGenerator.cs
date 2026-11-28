using System.Globalization;
using System.Text;

using ClangSharp.Interop;

using Humanizer;

namespace OBSharp.Interop.NativeBindGenerator;

/// <summary>
/// 依据 C 头文件中的导出声明生成 C# 绑定，并按「类型定义 / Native 导入 / 托管封装」三个阶段分文件输出。
/// </summary>
public sealed class CBindingGenerator(CBindingGeneratorOptions options) : ClangCollector
{
    private readonly Dictionary<string, string> _typeNameMap = new(options.TypeMap, StringComparer.Ordinal);
    private readonly Dictionary<uint, TypeState> _typeStates = [];
    private readonly Dictionary<uint, HostKind> _hostKinds = [];
    private readonly Dictionary<uint, string> _nativeSpellings = [];
    private readonly Dictionary<string, string> _typeSources = [with(StringComparer.Ordinal)];
    private readonly Dictionary<uint, string> _createFunctions = [];
    private readonly Dictionary<uint, string> _releaseFunctions = [];
    private readonly Dictionary<uint, HostInfo> _handleHosts = [];
    private readonly List<HostInfo> _hosts = [];
    private readonly Dictionary<(HostInfo Host, string Candidate, bool IsInstance), List<PropertyDraft>> _propertyLookup = [];
    private readonly List<PropertyDraft> _propertyDrafts = [];
    private readonly HashSet<string> _usedTypeNames = [with(StringComparer.OrdinalIgnoreCase)];
    private readonly HashSet<string> _functionNames = [with(StringComparer.Ordinal)];
    private readonly HashSet<(string Host, string Name)> _usedMemberNames = [];

    /// <summary>
    /// 被 <see cref="AllocateMemberName"/> 判定为与 <see cref="System.Runtime.InteropServices.SafeHandle"/> 成员重名、
    /// 从而追加了下划线后缀的成员，键为宿主类型名与最终成员名。
    /// </summary>
    private readonly HashSet<(string Host, string Name)> _renamedHandleMembers = [];
    private readonly List<FunctionInfo> _functions = [];
    private readonly Dictionary<string, string> _libraryBySymbol = [with(StringComparer.Ordinal)];
    private readonly List<ConstantInfo> _constants = [];
    private readonly HashSet<string> _constantNames = [with(StringComparer.Ordinal)];

    /// <summary>
    /// 与宿主成员一同生成的「文件级」辅助定义（例如信号连接的回调上下文类型），键为「宿主名 + 类型名」。
    /// </summary>
    /// <remarks>
    /// 只写进宿主的首个文件：一个文件里可见就够用，多分片写会重复定义。
    /// </remarks>
    private readonly Dictionary<(string Host, string TypeName), string> _fileScopedDeclarations = [];
    private HostInfo? _nativeMethodsHost;
    private CSharpWrapGenerator? _wrap;
    private string? _currentFunction;
    private int _anonymousCounter;

    /// <summary>
    /// 由函数声明签名里出现的不透明记录（句柄宿主）派生的托管包装类型：键为规范声明游标哈希。
    /// </summary>
    /// <remarks>
    /// 这些记录并非在头文件里以「<c>T*</c> 对象指针」的形式出现，而是由 shim 的函数签名（例如
    /// Qt 信号连接导出的 <c>qt_shim_connection*</c> 返回值）引入，因此无法由 <see cref="MapType"/>
    /// 按语法位置推导，需要在分析函数之前优先登记为句柄宿主。
    /// </remarks>
    private readonly Dictionary<uint, WrapperType> _wrapperTypes = [];

    /// <summary>
    /// 信号连接导出（返回句柄、接收回调与用户数据的函数）识别结果：键为原生符号名。
    /// </summary>
    /// <remarks>
    /// 键不能取游标哈希：同一声明在不同阶段经由不同的游标描述符取出时哈希并不一致，
    /// 识别结果与分析阶段就对不上；原生符号名在同一次生成里唯一且稳定。
    /// </remarks>
    private readonly Dictionary<string, ConnectionExport> _connectionExports = [with(StringComparer.Ordinal)];

    /// <summary>
    /// 需要用断开函数导入声明的连接句柄类名集合（导出名），导入写进该类的 <c>partial</c> 分片。
    /// </summary>
    private readonly HashSet<string> connectionsNeedingDisconnect = [with(StringComparer.Ordinal)];

    /// <summary>
    /// 连接句柄类名 → 导入方法名 → 导入声明源码。
    /// </summary>
    private readonly Dictionary<string, Dictionary<string, string>> _connectionHandleImports = [with(StringComparer.Ordinal)];

    /// <summary>
    /// 连接句柄的断开函数（分析阶段解析出的 <c>qt_shim_disconnect</c> 等）：连接封装的
    /// <c>ReleaseHandle</c> 要调用它的导入声明。键为原生符号名，因为同一句柄的多个释放函数都可能被登记。
    /// </summary>
    private readonly Dictionary<string, FunctionInfo> connectionDisconnectFunctions = [with(StringComparer.Ordinal)];

    /// <summary>
    /// 解析已构建的翻译单元并输出绑定。
    /// </summary>
    public void Invoke(CXTranslationUnit translationUnit)
    {
        _wrap = new CSharpWrapGenerator(new CSharpWrapGeneratorOptions
        {
            Output = options.ManagedMethodOutput,
            NameSpace = options.NameSpace,
            MethodsPerFile = options.MethodsPerFile,
        });

        LoadLibraryManifest();

        List<CXCursor> functions = [.. CollectFunctions(translationUnit, true)
            .Where(function => _functionNames.Add(function.Spelling.ToString()))];

        ScanHandleFunctions(functions);
        DiscoverWrapperTypes(functions);

        // 必须先于 ProcessTypes：连接导出的返回类型按宿主登记后会映射成托管句柄，
        // 而返回 SafeHandle 的导入声明由 .NET 内置的 SafeHandleMarshaller<T>.ManagedToUnmanagedOut
        // 处理，该含义只能从返回类型的映射里（Type）拿到——Type 与 ImportType 在这是同一文本
        DiscoverConnectionExports(functions);

        ProcessTypes(CollectTypes(functions));
        BuildHosts();
        AnalyzeFunctions(functions);
        AnalyzeConstants(CollectConstants(translationUnit));
        WriteOutputs(functions.Count);
    }

    /// <summary>
    /// 读取 <see cref="CBindingGeneratorOptions.LibraryManifest"/>：每行一条「库名 + TAB + 符号」。
    /// </summary>
    private void LoadLibraryManifest()
    {
        if (options.LibraryManifest is null || options.LibraryManifest.Exists is false)
            return;

        foreach (string line in File.ReadAllLines(options.LibraryManifest.FullName))
        {
            string trimmed = line.Trim();
            if (trimmed.Length is 0 || trimmed.StartsWith('#') || trimmed.StartsWith("//", StringComparison.Ordinal))
                continue;

            int separator = trimmed.LastIndexOf('\t');
            if (separator <= 0 || separator >= trimmed.Length - 1)
                separator = trimmed.IndexOf(' ');

            if (separator <= 0 || separator >= trimmed.Length - 1)
                continue;

            string library = trimmed[..separator].Trim();
            string symbol = trimmed[(separator + 1)..].Trim();
            if (library.Length is 0 || symbol.Length is 0)
                continue;

            _libraryBySymbol[symbol] = library;
        }
    }

    /// <summary>
    /// 函数所属的原生库：优先用清单记录，缺失时回退到 <see cref="CBindingGeneratorOptions.LibraryName"/>。
    /// </summary>
    private string LibraryOf(string symbol)
        => _libraryBySymbol.TryGetValue(symbol, out string? library) ? library : options.LibraryName;

    /// <summary>
    /// 阶段 1 前置：为所有签名中出现的类型分配名称并生成定义，字段类型在生成过程中递归补齐。
    /// </summary>
    private void ProcessTypes(IEnumerable<CXType> types)
    {
        foreach (CXType type in types)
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

        CXType shape = Unwrap(type);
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
                    CXCursor declaration = shape.Declaration;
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
        CXType pointee = pointer.PointeeType;
        CXType canonicalPointee = pointee.CanonicalType;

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

        if (usage is TypeUsage.Field)
            return new("nint", [], spelling);

        if (canonicalPointee.kind is CXTypeKind.CXType_Void)
            return new("nint", [], spelling);

        if (canonicalPointee.kind is CXTypeKind.CXType_Record)
        {
            // 记录指针。注意返回语句必须留在**同一语句块**里：插入到 switch 分支顶层会让
            // switch 的成功分支之一没有返回值（CS0161）。包装类型先行判定，但同样收敛到末尾的返回
            CXCursor declaration = canonicalPointee.Declaration;
            bool isWrapper = _wrapperTypes.ContainsKey(KeyOf(declaration));

            // 句柄的创建/释放函数需要原始指针，不能被包装成 SafeHandle
            if (!isWrapper
                && (declaration.Definition.IsNull is false
                    || usage is TypeUsage.Nested
                    || IsHandleFunction(declaration)
                    || options.SafeHandleMarshallerName.Length is 0))
            {
                // 有完整定义的记录按裸指针
                return declaration.Definition.IsNull is false
                    ? new(EnsureRecordName(declaration) + "*", [], spelling)
                    : new("nint", [], spelling);
            }

            if (!isWrapper)
            {
                // 返回值方向由 .NET 内置的 SafeHandleMarshaller<T>.ManagedToUnmanagedOut 处理：
                // 该 marshaller 只声明了 ManagedToUnmanagedIn，若给返回值加可空封送会产生 SYSLIB1051
                if (usage is TypeUsage.Return)
                    return new(EnsureRecordName(declaration), [], spelling);

                // 包装 API 用 Xxx?，导入声明用 SafeHandle?：marshaler 按 SafeHandle 基类声明，
                // 若导入签名写 Xxx? 则源生成器找不到匹配的 CustomMarshaller 而报 SYSLIB1051
                string handleName = EnsureRecordName(declaration);
                return new(
                    handleName + "?",
                    [$"MarshalUsing(typeof({SafeHandleMarshallerName(handleName)}))"],
                    spelling,
                    ImportType: "SafeHandle?");
            }

            return MapWrapper(_wrapperTypes[KeyOf(declaration)], usage, spelling);
        }

        if (canonicalPointee.kind is CXTypeKind.CXType_Enum)
            return new(EnsureEnumName(canonicalPointee.Declaration) + "*", [], spelling);

        return new(MapType(pointee, TypeUsage.Nested).Type + "*", [], spelling);
    }

    /// <summary>
    /// 包装类型的映射：参数位置用可空托管类型，返回值位置用普通托管类型。
    /// </summary>
    /// <remarks>
    /// 返回 <see cref="HostKind.Handle"/> 的导入声明由生成器按 <see cref="TypeUsage.Return"/> 换成
    /// <c>SafeHandle</c>：.NET 内置的 <c>SafeHandleMarshaller&lt;T&gt;.ManagedToUnmanagedOut</c>
    /// 是按 <c>SafeHandle</c> 声明的，导入签名必须写基类型才能被源生成器匹配（否则 SYSLIB1051）。
    /// 它们与普通句柄返回（<c>cpp_shim_X*</c> → <c>Xxx</c>）在导入层完全同形，因此不在这里区分。
    /// </remarks>
    private MappedType MapWrapper(WrapperType wrapper, TypeUsage usage, string spelling)
    {
        // 其余语法位置（结构体字段、指针目标、函数指针签名内部）只能是 blittable 表示
        if (usage is TypeUsage.Field or TypeUsage.Nested)
            return new("nint", [], spelling);

        if (usage is TypeUsage.Return)
            return new(wrapper.HandleName, [], spelling);

        return new(
            wrapper.HandleName + "?",
            [$"MarshalUsing(typeof({SafeHandleMarshallerName(wrapper.HandleName)}))"],
            spelling,
            ImportType: "SafeHandle?");
    }

    private MappedType MapFunctionPointer(CXType function, string spelling)
    {
        if (function.IsFunctionTypeVariadic)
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

    private string SafeHandleMarshallerName(string handleName)
    {
        string template = options.SafeHandleMarshallerName;
        int index = template.IndexOf("<T>", StringComparison.Ordinal);
        return index is < 0
            ? template
            : template[..index] + "<" + handleName + ">" + template[(index + "<T>".Length)..];
    }

    /// <summary>
    /// 在 typedef 链上查找 <see cref="CBindingGeneratorOptions.TypeMap"/> 中的名称，处理 <c>const size_t</c> 等写法。
    /// </summary>
    private bool TryMapTypedef(CXType type, out string? mapped)
    {
        mapped = null;
        CXType current = type;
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
                        CXCursor declaration = current.Declaration;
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
                        CXCursor declaration = type.Declaration;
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

    private static uint KeyOf(CXCursor declaration)
        => declaration.CanonicalCursor.Hash;

    /// <summary>
    /// 取得原生类型名；匿名类型优先使用为其命名的 typedef，否则使用合成名称。
    /// </summary>
    private string NativeTypeName(CXCursor declaration)
    {
        string spelling = declaration.Spelling.ToString();
        if (!declaration.IsAnonymous && spelling.Length is not 0)
            return spelling;

        CXCursor typedef = declaration.TypedefNameForAnonDecl;
        return typedef.IsNull
            ? $"anonymous_{++_anonymousCounter}"
            : typedef.Spelling.ToString();
    }

    private string EnsureTypeName(CXType type)
    {
        CXType shape = Unwrap(type);
        return shape.kind switch
        {
            CXTypeKind.CXType_Record => EnsureRecordName(shape.Declaration),
            CXTypeKind.CXType_Enum => EnsureEnumName(shape.Declaration),
            _ => MapType(shape, TypeUsage.Nested).Type,
        };
    }

    private string EnsureRecordName(CXCursor declaration)
    {
        uint key = KeyOf(declaration);

        // 先登记的包装类型：骨架已由 RegisterWrapperType 写出，这里只回名
        if (_wrapperTypes.TryGetValue(key, out WrapperType? wrapper))
            return wrapper.HandleName;

        if (_typeStates.TryGetValue(key, out TypeState? existing))
        {
            if (existing.Error is { } error)
                throw new NotSupportedException(error);

            return existing.Name;
        }

        CXCursor definition = declaration.Definition;
        if (definition.IsNull)
        {
            // 是已登记的句柄宿主：直接回已有名，不再登记类型（包装类型已在 EnsureRecordName 入口处拦截）
            // CXCursor.Definition 对未定义记录会返回「形似游标」（其 IsNull 恒为 false），
            // 未定义的记录也可能走到这里；此时重复登记会多分配一个同样式类型名
            // （Xxx、XxxType、XxxTypeType…），因此必须先按句柄宿主表压制
            if (_handleHosts.TryGetValue(key, out HostInfo? knownHandle))
                return knownHandle.Name;

            string handleNativeName = NativeTypeName(declaration);
            string handleName = AllocateTypeName(handleNativeName, "_handle");
            _typeStates[key] = new TypeState(handleName);
            _hostKinds[key] = HostKind.Handle;
            _nativeSpellings[key] = handleNativeName;

            // 在函数签名之外出现的不透明记录（例如回调里的裸形参）：登记为包装类型，
            // 让 MapPointer 在所有位置都能识别它，并保证只有一个托管句柄类型与之对应；
            // 句柄宿主由 BuildHosts 统一收口。它不是连接句柄，因此不保管上下文
            _wrapperTypes[key] = new WrapperType(handleNativeName, handleName);

            // SafeHandle 骨架成员（含 EmitHandleType 写出的 IsInvalid）与基类成员都属于该宿主，先行登记
            foreach (string member in SafeHandleMemberNames)
                _usedMemberNames.Add((handleName, member));

            _typeSources[handleName] = EmitHandleType(
                handleName,
                EscapeIdentifierOrNull(_releaseFunctions.GetValueOrDefault(key)),
                EscapeIdentifierOrNull(options.DisconnectFunctionName),
                keepsCallbackContext: false);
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
        if (_typeStates.TryGetValue(key, out TypeState? existing))
        {
            if (existing.Error is { } error)
                throw new NotSupportedException(error);

            return existing.Name;
        }

        CXCursor definition = declaration.Definition;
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

    private string AllocateTypeName(string nativeName, string conflictSuffix)
    {
        string name = EscapeIdentifier(nativeName.Pascalize());
        while (!_usedTypeNames.Add(name))
            name += conflictSuffix;

        return name;
    }

    private string? EscapeIdentifierOrNull(string? name)
        => name is { Length: > 0 } ? EscapeIdentifier(name) : null;

    private string EscapeIdentifier(string name)
    {
        if (name.Length is 0)
            return "_";

        using StringWriter writer = CreateWriter();
        if (char.IsDigit(name[0]))
            writer.Write('_');

        foreach (char character in name)
            writer.Write(char.IsLetterOrDigit(character) || character is '_' ? character : '_');

        string identifier = writer.ToString();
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
            CXCursor field = definition.GetField((uint)i);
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

            CXType fieldShape = Unwrap(field.Type);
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

            string fieldName = nativeFieldName.Length is 0 ? $"Anonymous{index}" : EscapeIdentifier(nativeFieldName);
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

        using StringWriter writer = CreateWriter();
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
    private static string EmitHandleType(string name, string? releaseFunc, string? disconnectFunctionName, bool keepsCallbackContext = false)
    {
        using StringWriter writer = CreateWriter();
        writer.WriteLine("/// <summary>");
        writer.Write("/// 原生类型：<c>");
        writer.Write(XmlEscape(name + "*"));
        writer.WriteLine(keepsCallbackContext
            ? "</c> 的不透明句柄；同时保管回调上下文，释放时一并断开原生连接。"
            : "</c> 的不透明句柄。");
        writer.WriteLine("/// </summary>");
        writer.Write("public unsafe partial class ");
        writer.Write(name);
        writer.Write(" : global::System.Runtime.InteropServices.SafeHandle");
        writer.WriteLine();
        writer.WriteLine("{");
        writer.WriteLine("    public override bool IsInvalid => handle is 0;");
        writer.WriteLine();

        if (keepsCallbackContext)
        {
            writer.WriteLine("    internal global::System.Runtime.InteropServices.GCHandle? Context { get; set; }");
            writer.WriteLine();
        }

        writer.Write("    internal ");
        writer.Write(name);
        writer.WriteLine("(nint handle, bool ownsHandle) : base(handle, ownsHandle)");
        writer.WriteLine("    {");
        writer.WriteLine("    }");
        writer.WriteLine();

        // 必须有一个公开无参构造函数：SafeHandleMarshaller<T>.ManagedToUnmanagedOut 会先调用它、
        // 再 SetHandle(原生返回值)。因此它只能构造无效句柄，绝不能调用原生 create，
        // 否则每次返回值封送都会先多创建一个原生对象再被覆盖，造成泄漏。
        writer.WriteLine("    /// <summary>");
        writer.WriteLine("    /// 构造一个无效句柄；原生对象需通过静态工厂或带参数的构造函数创建。");
        writer.WriteLine("    /// </summary>");
        writer.Write("    public ");
        writer.Write(name);
        writer.WriteLine("() : base(0, true)");
        writer.WriteLine("    {");
        writer.WriteLine("    }");
        writer.WriteLine();

        if (keepsCallbackContext)
        {
            // 显式释放：调用方 Dispose 立即断开，忘记时由 SafeHandle 的终结器兜底。
            // 两条路径都走 ReleaseHandle，断开逻辑只在下面那一处实现
            //（这里刻意不改写 Dispose：SafeHandle.Dispose 不是虚成员）
            writer.WriteLine("    /// <summary>");
            writer.WriteLine("    /// 断开原生连接并释放上下文；显式 Dispose 立即生效，忘记时由终结器兜底，");
            writer.WriteLine("    /// 重复调用与回调执行期间的调用都是安全的。");
            writer.WriteLine("    /// </summary>");
        }

        writer.WriteLine("    protected override bool ReleaseHandle()");
        writer.WriteLine("    {");
        if (keepsCallbackContext)
        {
            // 顺序很关键：先断开原生连接，再解除上下文固定。反过来的话，原生侧仍持有
            // 指向已释放上下文的 user 指针，下一次信号触发就会读到已回收的托管对象。
            writer.WriteLine("        // 先断开原生连接，确保释放后不会再有回调指向这个上下文");
            writer.Write("        ");
            writer.Write(releaseFunc ?? disconnectFunctionName);
            writer.WriteLine("(handle);");
            writer.WriteLine();
            writer.WriteLine("        if (Context is { } context)");
            writer.WriteLine("        {");
            writer.WriteLine("            Context = null;");
            writer.WriteLine("            context.Free();");
            writer.WriteLine("        }");
        }
        else if (releaseFunc is not null)
        {
            writer.Write("        ");
            writer.Write(releaseFunc);
            writer.WriteLine("(handle);");
        }

        writer.WriteLine("        return true;");
        writer.WriteLine("    }");
        writer.Write("}");
        return writer.ToString();
    }


    private string MapFieldType(CXType type, string owner, string fieldName)
    {
        CXType shape = Unwrap(type);
        if (shape.kind is CXTypeKind.CXType_ConstantArray)
        {
            long count = shape.NumElements;
            if (count is <= 0 or > 1_000_000)
                throw new NotSupportedException($"数组 {fieldName} 的长度 {count} 无法生成 InlineArray");

            string bufferName = AllocateTypeName($"{owner}_{fieldName.TrimStart('@')}_buffer", "Buffer");
            // 多维数组的元素本身也是定长数组，需要继续生成嵌套的缓冲区类型
            string element = MapFieldType(shape.ArrayElementType, bufferName, "Element");

            using StringWriter writer = CreateWriter();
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
        CXType underlying = definition.EnumDecl_IntegerType;
        string underlyingName = EnumUnderlyingType(underlying);
        bool unsigned = underlying.IsUnsigned;

        using StringWriter members = CreateWriter();
        for (int i = 0; i < definition.NumEnumerators; i++)
        {
            CXCursor constant = definition.GetEnumerator((uint)i);
            string value = unsigned
                ? constant.EnumConstantDeclUnsignedValue.ToString(CultureInfo.InvariantCulture)
                : constant.EnumConstantDeclValue.ToString(CultureInfo.InvariantCulture);
            members.Write("    ");
            members.Write(EscapeIdentifier(constant.Spelling.ToString()));
            members.Write(" = ");
            members.Write(value);
            members.WriteLine(",");
        }

        using StringWriter writer = CreateWriter();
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
        foreach (string line in members.ToString().ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries))
            writer.WriteLine(line);

        writer.Write("}");
        return writer.ToString();
    }

    private static string EnumUnderlyingType(CXType type)
    {
        CXType canonical = type.CanonicalType;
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
        foreach (CXCursor function in functions)
        {
            string name = function.Spelling.ToString();
            if (name.Length is 0)
                continue;

            CXType result = function.ResultType;
            if (result.CanonicalType.kind is CXTypeKind.CXType_Void
                && function.NumArguments is 1
                && LooksLikeRelease(name)
                && TryGetOpaqueRecord(function.GetArgument(0).Type, out CXCursor releaseTarget))
            {
                _releaseFunctions.TryAdd(KeyOf(releaseTarget), name);
                continue;
            }

            // 构造函数可能带参数（C++ 的 type_new(...)），因此不限定参数个数
            if (LooksLikeCreate(name)
                && TryGetOpaqueRecord(result, out CXCursor createTarget))
            {
                _createFunctions.TryAdd(KeyOf(createTarget), name);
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

        CXType pointee = type.CanonicalType.PointeeType;
        if (pointee.CanonicalType.kind is not CXTypeKind.CXType_Record)
            return false;

        CXCursor candidate = pointee.CanonicalType.Declaration;
        if (!candidate.Definition.IsNull)
            return false;

        declaration = candidate;
        return true;
    }
    /// <summary>
    /// 取「指针（或其 typedef）指向的记录声明」，并判断该记录是否**还没有定义**。
    /// </summary>
    /// <remarks>
    /// 「是否有定义」取自 <c>Definition.IsNull</c>：未定义记录返回的是 <c>CXCursor_FirstInvalid</c> 的
    /// 「形似游标」，其 <c>IsNull</c> 为 true。
    /// 另外不能直接对指针取 <c>CanonicalType</c> 再去 pointee：那会把 <c>Xxx*</c> 收紧成记录本身，
    /// 之后就取不到 pointee；因此先沿指针剥掉 typedef，再剥掉记录上的 elaborated/typedef 语法糖。
    /// </remarks>
    private static bool IsDefinitionOf(CXCursor declaration)
        => declaration.Definition.CanonicalCursor.Hash != declaration.CanonicalCursor.Hash;
    private static bool TryGetIndirectRecord(CXType type, out CXCursor declaration, out bool undefined)
    {
        declaration = default;
        undefined = false;

        CXType shape = ClangCollector.UnwrapType(type);
        if (shape.kind is not CXTypeKind.CXType_Pointer)
            return false;

        CXType pointee = ClangCollector.UnwrapType(shape.PointeeType);
        CXCursor candidate = pointee.kind switch
        {
            CXTypeKind.CXType_Record => pointee.Declaration,
            // 未见定义的记录在 clang 里常常是 elaborated 类型（拼写就是记录名）
            CXTypeKind.CXType_Elaborated => pointee.Declaration,
            _ => default,
        };

        if (candidate.IsNull)
            return false;

        CXCursor definition = candidate.Definition;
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
            && _createFunctions.TryGetValue(handleKey, out string? create)
            && create == _currentFunction;

    // ---- 宿主 ----

    /// <summary>
    /// 建立宿主表；枚举不能承载成员，因此不作为宿主，其派生函数统一归入 <c>NativeMethods</c>。
    /// </summary>
    private void BuildHosts()
    {
        foreach (HostInfo host in _handleHosts.Values)
            _hosts.Add(host);

        // 只出现在函数签名里的不透明记录（包装类型）：登记在类型处理阶段，宿主表在这里统一收口
        foreach ((uint key, WrapperType wrapper) in _wrapperTypes)
        {
            if (_handleHosts.ContainsKey(key))
                continue;

            HostInfo host = new(wrapper.HandleName, key, HostKind.Handle, wrapper.NativeName);
            _handleHosts[key] = host;
            _hosts.Add(host);
        }

        foreach ((uint key, TypeState state) in _typeStates)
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
    private HostInfo ResolveHost(string functionName, out string remainder)
    {
        _nativeMethodsHost ??= new HostInfo(
            EscapeIdentifier(options.DefaultNativeMethodsClassName),
            0,
            HostKind.NativeMethods,
            "");

        HostInfo? best = null;
        string bestPrefix = "";

        foreach (HostInfo host in _hosts)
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

    // ---- 包装类型与信号连接导出 ----

    /// <summary>
    /// 识别由函数签名引入的不透明记录（包装类型），并把释放它们的函数登记为该类型的释放操作。
    /// </summary>
    /// <remarks>
    /// Qt 信号连接导出返回 <c>qt_shim_connection*</c>，而 <c>qt_shim_connection</c> 只出现在函数签名里，
    /// <see cref="MapType"/> 没有任何记录可查；这里在类型处理之前把它登记成 <see cref="HostKind.Handle"/> 宿主，
    /// 生成的托管包装类型因此拥有自己的 <c>ReleaseHandle</c>。
    /// 「释放函数」按惯用的形参形态识别：形参是同一不透明记录的指针、返回 <c>void</c>，
    /// 且函数名符合 <see cref="LooksLikeRelease"/>（例如 <c>qt_shim_disconnect</c>）。
    /// 若头里没有这样的函数，仍会生成安全的空实现（<c>ReleaseHandle</c> 只返回 <c>true</c>），
    /// 对应「这个句柄不需要显式释放」的语义。
    /// </remarks>
    private void DiscoverWrapperTypes(IEnumerable<CXCursor> functions)
    {
        foreach (CXCursor function in functions)
        {
            string name = function.Spelling.ToString();
            if (name.Length is 0 || function.ResultType.CanonicalType.kind is not CXTypeKind.CXType_Pointer)
                continue;

            if (!TryGetIndirectRecord(function.ResultType, out CXCursor declaration, out bool undefined))
                continue;

            // 记录还没有定义（源码级拼写可能仍是外层 typedef，例如 qt_shim_connection）；
            // 已有完整定义的记录是普通结构体（其指针按 `Xxx*` 映射），不需要包装类型
            if (undefined is false)
                continue;

            if (_typeStates.ContainsKey(KeyOf(declaration)))
                continue;

            WrapperType registered = RegisterWrapperType(declaration);

            // 由 connect_* 导出返回的句柄才是信号连接句柄：只有它需要保管上下文与断开逻辑
            if (name.Contains("_connect_", StringComparison.Ordinal))
            {
                registered.IsConnectionHandle = true;
                ReshapeWrapperHandle(registered, KeyOf(declaration));
            }
        }


        foreach (CXCursor function in functions)
        {
            string name = function.Spelling.ToString();
            if (name.Length is 0
                || LooksLikeRelease(name) is false
                || function.ResultType.CanonicalType.kind is not CXTypeKind.CXType_Void
                || function.NumArguments is not 1)
            {
                continue;
            }

            // 释放函数的形参记录可能以不同形态出现（typedef、elaborated、记录本身），
            // 因此按剥糖后的拼写去找已登记的包装类型
            string targetName = StripDeclarationAttributes(PointeeName(function.GetArgument(0).Type));
            if (targetName.Length is 0)
                continue;

            WrapperType? wrapper = null;
            uint key = 0;
            foreach ((uint candidateKey, WrapperType candidate) in _wrapperTypes)
            {
                if (StripDeclarationAttributes(candidate.NativeName) != targetName)
                    continue;

                key = candidateKey;
                wrapper = candidate;
                break;
            }

            if (wrapper is not null && _releaseFunctions.ContainsKey(key) is false)
            {
                _releaseFunctions[key] = name;

                // 句柄类型的 ReleaseHandle 在登记时按「当时已有」的释放函数写出；
                // 若登记发生在释放函数的登记之后，这里重写骨架，保证两者一致
                _typeSources[wrapper.HandleName] = EmitHandleType(
                    wrapper.HandleName,
                    EscapeIdentifierOrNull(_releaseFunctions.GetValueOrDefault(key)),
                    EscapeIdentifierOrNull(options.DisconnectFunctionName),
                    keepsCallbackContext: wrapper.IsConnectionHandle);
            }
        }
    }

    /// <summary>
    /// 把一个只出现在函数签名里的不透明记录登记为句柄宿主，并生成它的 <c>SafeHandle</c> 骨架。
    /// </summary>
    private WrapperType RegisterWrapperType(CXCursor declaration)
    {
        uint key = KeyOf(declaration);
        if (_wrapperTypes.TryGetValue(key, out WrapperType? existing))
            return existing;

        if (_typeStates.TryGetValue(key, out TypeState? known))
            return new WrapperType(NativeTypeName(declaration), known.Name);

        string nativeName = NativeTypeName(declaration);
        string handleName = AllocateTypeName(nativeName, "_handle");
        _typeStates[key] = new TypeState(handleName);
        _hostKinds[key] = HostKind.Handle;
        _nativeSpellings[key] = nativeName;
        WrapperType wrapper = new(nativeName, handleName);
        _wrapperTypes[key] = wrapper;

        // SafeHandle 骨架成员（含 EmitHandleType 写出的 IsInvalid）与基类成员都属于该宿主，先行登记
        foreach (string member in SafeHandleMemberNames)
            _usedMemberNames.Add((handleName, member));

        // 骨架先按普通句柄写：若是连接句柄，由调用方置位后重写（见 ReshapeWrapperHandle）
        _typeSources[handleName] = EmitHandleType(
            handleName,
            EscapeIdentifierOrNull(_releaseFunctions.GetValueOrDefault(key)),
            EscapeIdentifierOrNull(options.DisconnectFunctionName),
            keepsCallbackContext: false);
        return wrapper;
    }

    /// <summary>
    /// 句柄骨架定型后按「是否为连接句柄」重写：只有连接句柄保管上下文并在释放时断开连接。
    /// </summary>
    /// <remarks>
    /// 骨架生成时还不知道该记录是否被 <c>connect_*</c> 返回（识别与登记可能先后发生），
    /// 因此凡是连接句柄，都要在类型处理之前统一重写一次；连接结点晚于类型定义写出则不会生效。
    /// </remarks>
    private void ReshapeWrapperHandle(WrapperType wrapper, uint key)
    {
        _typeSources[wrapper.HandleName] = EmitHandleType(
            wrapper.HandleName,
            EscapeIdentifierOrNull(_releaseFunctions.GetValueOrDefault(key)),
            EscapeIdentifierOrNull(options.DisconnectFunctionName),
            keepsCallbackContext: wrapper.IsConnectionHandle);
    }

    /// <summary>
    /// 识别信号连接导出：返回包装类型指针、形参为「self、回调、用户数据」的函数。
    /// </summary>
    /// <remarks>
    /// 这类导出把托管回调转交给原生事件源，形如
    /// <c>qt_shim_connection* cpp_shim_X_connect_y(cpp_shim_X* self, cpp_shim_X_y_callback callback, void* user)</c>。
    /// 它们真正的托管封装形态是「接收 <c>Action&lt;...&gt;</c>、返回连接句柄」，因此需要单独记录，
    /// 普通指针工具箱式的封装不足以表达它。
    /// </remarks>
    private void DiscoverConnectionExports(IEnumerable<CXCursor> functions)
    {
        foreach (CXCursor function in functions)
        {
            if (AnalyzeConnectionExport(function) is { } connection)
                _connectionExports[connection.NativeName] = connection;
        }
    }

    /// <summary>
    /// 识别单个函数是否为信号连接导出；不是时返回 null。
    /// </summary>
    private ConnectionExport? AnalyzeConnectionExport(CXCursor function)
    {
        try
        {
            return AnalyzeConnectionExportCore(function);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // 识别阶段先于类型与宿主建立，遇到意外的游标形态只应跳过这一条，不能拖垮整次生成
            Console.Error.WriteLine($"跳过信号连接 {function.Spelling}：{exception.GetType().Name}：{exception.Message}");
            return null;
        }
    }

    private ConnectionExport? AnalyzeConnectionExportCore(CXCursor function)
    {
        if (function.NumArguments is not 3
            || function.Type.IsFunctionTypeVariadic
            || !TryGetIndirectRecord(function.ResultType, out CXCursor target, out _))
        {
            return null;
        }

        // 返回的不透明记录未必由本函数引入（shim 头里已有的句柄也可能被连接函数返回），两种登记都接受
        uint resultKey = KeyOf(target);
        bool isWrapper = _wrapperTypes.ContainsKey(resultKey);
        if (!isWrapper && _typeStates.ContainsKey(resultKey) is false)
            return null;

        // 释放函数返回 void 且只收一个句柄，形态与连接不同
        if (IsReleaseFunctionOf(resultKey))
            return null;

        CXType pointee = function.ResultType.CanonicalType.PointeeType;
        if (IsDefinitionOf(pointee.Declaration))
            return null;

        // ① self：宿主对象指针。连接导出形如
        //    `qt_shim_connection* cpp_shim_X_connect_y(cpp_shim_X* self, cpp_shim_X_y_callback callback, void* user)`，
        //    首参指向**本连接的宿主**；返回值的句柄类型与宿主是两回事，不能拿来互相比对。
        //    宿主在连接识别时可能还没登记（连接头文件先于 shim 头），因此按「首参不是同一个句柄类型」判定。
        CXType selfRaw = ClangCollector.UnwrapType(function.GetArgument(0).Type);
        if (selfRaw.kind is not CXTypeKind.CXType_Pointer)
            return null;

        CXType selfPointee = ClangCollector.UnwrapType(selfRaw.PointeeType);
        bool selfIsHandle = selfPointee.kind is CXTypeKind.CXType_Record
            && selfPointee.Declaration.IsNull is false
            && KeyOf(selfPointee.Declaration) == resultKey;
        if (selfIsHandle)
            return null;

        HostInfo connectionHost = ResolveHost(function.Spelling.ToString(), out _);

        // ② 回调：C 函数指针，首参为用户数据、其余对应信号形参。
        //    导出层是生成器自己写的 `typedef void (CPP_SHIM_CALL *xxx_callback)(void* user, ...)`，
        //    但经过解析后拼写可能已经丢失 typedef 名（只剩 `void (void *, int, int)`），
        //    因此按「首参 void*、函数指针」的结构判定，不依赖任何名字。
        CXCursor callbackArgument = function.GetArgument(1);
        CXType callbackType = callbackArgument.Type.CanonicalType;
        if (callbackType.kind is not CXTypeKind.CXType_Pointer)
            return null;

        CXType callbackPointee = callbackType.PointeeType.CanonicalType;
        if (callbackPointee.kind is not (CXTypeKind.CXType_FunctionProto or CXTypeKind.CXType_FunctionNoProto)
            || callbackPointee.IsFunctionTypeVariadic
            || callbackPointee.NumArgTypes is 0)
        {
            return null;
        }

        CXType callbackUserType = ClangCollector.UnwrapType(callbackPointee.GetArgType(0));
        if (callbackUserType.kind is not CXTypeKind.CXType_Pointer
            || ClangCollector.UnwrapType(callbackUserType.PointeeType).kind is not CXTypeKind.CXType_Void)
        {
            return null;
        }

        // ③ 用户数据：void*（连接导出用同类型的空指针回传上下文）
        CXType userType = function.GetArgument(2).Type.CanonicalType;
        if (userType.kind is not CXTypeKind.CXType_Pointer
            || userType.PointeeType.CanonicalType.kind is not CXTypeKind.CXType_Void)
        {
            return null;
        }

        // ④ 与普通成员相比，连接导出**多**了两个形参（回调、用户数据），原生符号名因此必带
        //    `_connect_` 段；这是区分「普通工具函数」与「信号连接」的最后一道闸门
        string name = function.Spelling.ToString();
        if (name.Contains("_connect_", StringComparison.Ordinal) is false)
            return null;

        // 回调 typedef 自身的拼写（C# 注释里展示几何用）
        string callbackSpelling = callbackType.PointeeType.Spelling.ToString();

        HostInfo host = ResolveHost(name, out string remainder);
        string memberName = EscapeIdentifier((remainder.Length is 0 ? name : remainder).Pascalize());

        // 回调形参的托管类型：按符号位置的规则映射（结构体、指针保持原生形态，不引入句柄封送）
        List<CallbackParameter> callbackParameters = [];
        int argumentCount = callbackPointee.NumArgTypes;
        for (int i = 1; i < argumentCount; i++)
        {
            CXType type = callbackPointee.GetArgType((uint)i);
            MappedType mapped;
            try
            {
                mapped = MapType(type, TypeUsage.Nested);
            }
            catch (NotSupportedException ex)
            {
                // 回调签名不能缺项，任一形参无法映射时整条连接跳过
                Console.Error.WriteLine($"跳过信号连接 {callbackSpelling}：回调形参 {type.Spelling} 无法映射（{ex.Message}）");
                return null;
            }

            callbackParameters.Add(new CallbackParameter(mapped.Type, type.Spelling.ToString()));
        }

        return new ConnectionExport(
            connectionHost,
            memberName,
            name,
            callbackSpelling,
            callbackParameters)
        {
            HandleName = _typeStates[resultKey].Name,
            HandleKey = resultKey,
            HandleNativeName = _nativeSpellings.GetValueOrDefault(resultKey, pointee.Spelling.ToString()),
            DisconnectFunction = EscapeIdentifierOrNull(_releaseFunctions.GetValueOrDefault(resultKey)),
        };
    }

    /// <summary>
    /// 取指针（或其 typedef）指向类型的拼写；不是指针时返回空串。
    /// </summary>
    private static string PointeeName(CXType type)
    {
        CXType shape = ClangCollector.UnwrapType(type);
        return shape.kind is CXTypeKind.CXType_Pointer
            ? ClangCollector.UnwrapType(shape.PointeeType).Spelling.ToString()
            : "";
    }

    /// <summary>
    /// 剥掉声明属性（<c>__declspec(...)</c> / <c>__attribute__(...)</c>）后取记录名。
    /// </summary>
    /// <remarks>
    /// 生成器的导出宏在 MSVC 兼容模式下会展开成 <c>__declspec(dllexport)</c>，clang 把这段前缀
    /// 原样留在类型拼写里（<c>__declspec(dllexport) qt_shim_connection *</c>）。
    /// 括号内的逗号与参数也要一并剥掉，因此按括号配对扫描而不是简单替换。
    /// </remarks>
    private static string StripDeclarationAttributes(string spelling)
    {
        string value = spelling.Trim();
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
                value = (value[..index] + value[cut..]).Trim();
                index = value.IndexOf(attribute, StringComparison.Ordinal);
            }
        }

        return value;
    }

    // ---- 函数分析 ----

    private void AnalyzeFunctions(IEnumerable<CXCursor> functions)
    {
        foreach (CXCursor cursor in functions)
        {
            FunctionInfo info;
            try
            {
                info = AnalyzeFunction(cursor);
            }
            catch (NotSupportedException ex)
            {
                Console.Error.WriteLine($"跳过函数 {cursor.Spelling}：{ex.Message}");
                continue;
            }

            _functions.Add(info);
            EmitImport(info);

            if (info.IsHandleAssociate)
            {
                // 无参 create 不能再占用公开无参构造函数（该构造函数必须只构造无效句柄），
                // 因此改为静态工厂；带参数 create 仍生成对应的托管构造函数重载
                if (info.IsCreateAssociate)
                {
                    if (info.Parameters.Count is 0)
                    {
                        info.Host.Members.Add(BuildHandleFactory(info));
                        continue;
                    }

                    info.MemberName = info.Host.Name;
                    info.Host.Members.Add(BuildHandleConstructor(info));
                }

                // 释放函数本身不生成托管成员，但连接句柄的 ReleaseHandle 要调用它：
                // 这里只记录配置的那一个（导入声明在连接封装处补，避免给全部句柄都多加一条）
                if (info.NativeName == options.DisconnectFunctionName)
                    connectionDisconnectFunctions[info.NativeName] = info;

                continue;
            }

            // 信号连接导出：托管侧接收 Action 而不是「回调 + 用户数据」，且返回连接句柄。
            // 这一判定必须放在属性/访问器分流之前：连接导出的首参是宿主、第二参是函数指针，
            // 按角色看会被判成 setter，从而把整条连接吞进属性配对里。
            if (_connectionExports.TryGetValue(info.NativeName, out ConnectionExport? connection))
            {
                // 连接属于信号所在的宿主：按分析阶段解析出的宿主落位（识别阶段宿主表尚未建立）
                info.MemberName = AllocateMemberName(info.Host, info.ManagedName);
                info.Host.Members.Add(EmitConnection(connection, info.Host, info.MemberName, info.ImportName));

                // 连接句柄的 ReleaseHandle 要断开原生连接：断开函数在分析阶段被跳过、没有成员，
                // 这里给它补一条导入声明。导入必须落在**句柄类**里（ReleaseHandle 就写在那个类里），
                // 因此按连接句柄的类名去写，而不是按信号所在的宿主
                // 连接句柄的 ReleaseHandle 要断开原生连接：导入声明统一在输出阶段补
                // （断开函数的分析结果可能晚于连接封装，这里只登记需要它的句柄类）
                connectionsNeedingDisconnect.Add(connection.HandleName);

                continue;            }

            if (info.Role is FunctionRole.Method || info.PropertyName is null)
            {
                info.MemberName = AllocateMemberName(info.Host, info.ManagedName);
                info.Host.Members.Add(CSharpWrapGenerator.EmitMethod(BuildWrapFunction(info)));
                continue;
            }

            AddAccessor(info);
        }

        EmitProperties();
    }

    /// <summary>
    /// 把已分析的函数转换为封装生成器的输入，并把「指针 + 长度」参数对折叠为 Span 视图。
    /// </summary>
    private WrapFunction BuildWrapFunction(FunctionInfo info)
    {
        WrapSpanReturn? spanReturn = TryBuildSpanReturn(info);
        return new WrapFunction
        {
            ImportName = info.ImportName,
            MemberName = info.MemberName,
            CommentLines = MemberComment(info.Host, info.MemberName),
            ReturnType = spanReturn is null
                ? info.Return.Type
                : SpanTypeName(spanReturn.ElementType, spanReturn.ReadOnly),
            Parameters = [.. BuildWrapParameters(info)],
            Arguments = [.. BuildWrapArguments(info)],
            FixedPointers = [.. BuildFixedPointers(info)],
            IsInstance = info.IsInstance,
            IsStructInstance = info.IsStructInstance,
            SelfType = info.Self?.Mapped.Type.TrimEnd('*'),
            SpanReturn = spanReturn,
        };
    }

    /// <summary>
    /// 识别 <c>T* f(size_t* size)</c>：唯一参数是长度输出指针、返回值是元素指针时，托管侧返回 Span。
    /// </summary>
    /// <remarks>
    /// 缓冲区由原生侧分配并持有，因此暴露为 <c>ReadOnlySpan&lt;T&gt;</c>，避免调用方误以为可以改写或释放。
    /// </remarks>
    private static WrapSpanReturn? TryBuildSpanReturn(FunctionInfo info)
    {
        if (info.Parameters.Count is not 1 || info.Return.Type.EndsWith('*') is false)
            return null;

        ParameterInfo lengthParameter = info.Parameters[0];
        if (!IsLengthPointer(lengthParameter.NativeType))
            return null;

        string elementType = ElementTypeOf(info.Return);
        if (elementType is "void" or "nint" || elementType.EndsWith('*'))
            return null;

        // 长度指针在导入签名里是 T*，局部变量用 pointee 类型并以地址传入
        string countType = lengthParameter.Mapped.Type.TrimEnd('*');
        return new WrapSpanReturn(elementType, true, "count", countType, "pointer");
    }

    /// <summary>
    /// 成员重命名时返回说明注释，避免调用方困惑于下划线后缀的来源。
    /// </summary>
    private string[] MemberComment(HostInfo host, string memberName)
        => _renamedHandleMembers.Contains((host.Name, memberName))
            ? ["/// <summary>", "/// 因与 SafeHandle 成员重名而追加下划线，语义与同名原生成员一致。", "/// </summary>"]
            : [];

    /// <summary>
    /// 识别相邻的「元素指针 + 长度」参数对；元素类型必须是可映射的 blittable 值类型。
    /// </summary>
    private static IEnumerable<(int LengthIndex, int PointerIndex)> FindArrayPairs(List<ParameterInfo> parameters)
    {
        for (int i = 0; i < parameters.Count; i++)
        {
            int neighbour;
            if (i > 0 && IsElementPointer(parameters[i - 1]) && IsSizeParameter(parameters[i].NativeType))
            {
                neighbour = i - 1;
                yield return (i, neighbour);
                continue;
            }

            if (i + 1 < parameters.Count
                && IsSizeParameter(parameters[i].NativeType)
                && IsElementPointer(parameters[i + 1]))
            {
                yield return (i, i + 1);
            }
        }
    }

    /// <summary>
    /// 长度参数：<c>size_t</c>、<c>ssize_t</c> 等与平台指针等宽的整型。
    /// </summary>
    private static bool IsSizeParameter(CXType nativeType)
    {
        string spelling = nativeType.Spelling.ToString();
        if (spelling is "size_t" or "ssize_t" or "uintptr_t" or "intptr_t" or "ptrdiff_t")
            return true;

        CXType shape = Unwrap(nativeType);
        return shape.SizeOf == IntPtr.Size
            && shape.kind is CXTypeKind.CXType_Int
                or CXTypeKind.CXType_UInt
                or CXTypeKind.CXType_Long
                or CXTypeKind.CXType_ULong
                or CXTypeKind.CXType_LongLong
                or CXTypeKind.CXType_ULongLong
                or CXTypeKind.CXType_Typedef
                or CXTypeKind.CXType_Elaborated;
    }

    private static bool IsLengthPointer(CXType nativeType)
    {
        CXType canonical = nativeType.CanonicalType;
        return canonical.kind is CXTypeKind.CXType_Pointer
            && IsSizeParameter(canonical.PointeeType);
    }

    /// <summary>
    /// 可作为 Span 元素来源的指针：指向 blittable 值类型，且不是 <c>void</c> 或函数指针。
    /// </summary>
    private static bool IsElementPointer(ParameterInfo parameter)
    {
        CXType canonical = parameter.NativeType.CanonicalType;
        if (canonical.kind is not CXTypeKind.CXType_Pointer)
            return false;

        if (parameter.Mapped.Type.EndsWith('*') is false)
            return false;

        // 泛型类型实参只能是值类型：指针、函数原型、数组等元素类型不能折叠成 Span，
        // 否则 const char ** 会生成非法的 System.Span<byte*>
        CXType pointee = Unwrap(canonical.PointeeType);
        return pointee.kind is not (CXTypeKind.CXType_Void
            or CXTypeKind.CXType_FunctionProto
            or CXTypeKind.CXType_FunctionNoProto
            or CXTypeKind.CXType_Pointer
            or CXTypeKind.CXType_ConstantArray
            or CXTypeKind.CXType_IncompleteArray
            or CXTypeKind.CXType_VariableArray);
    }

    /// <summary>
    /// 对外暴露的形参：数组对合并为一个 <c>Span&lt;T&gt;</c> 或 <c>ReadOnlySpan&lt;T&gt;</c>，
    /// 返回 Span 的形态下长度输出指针不暴露，其余保持原生映射结果。
    /// </summary>
    private static IEnumerable<WrapParameter> BuildWrapParameters(FunctionInfo info)
    {
        if (TryBuildSpanReturn(info) is not null)
            yield break;

        Dictionary<int, int> pointerToLength = ArrayPairs(info.Parameters);
        HashSet<int> consumed = [.. pointerToLength.Values];
        for (int i = 0; i < info.Parameters.Count; i++)
        {
            if (consumed.Contains(i))
                continue;

            ParameterInfo parameter = info.Parameters[i];
            if (pointerToLength.ContainsKey(i))
            {
                bool readOnly = parameter.NativeType.CanonicalType.PointeeType.IsConstQualified;
                yield return new(parameter.Name, SpanTypeName(ElementTypeOf(parameter), readOnly));
                continue;
            }

            yield return new(parameter.Name, parameter.Mapped.Type);
        }
    }

    /// <summary>
    /// 调用的实参序列，与原生形参个数一一对应：数组对的指针位置传 <c>pointerN</c>，长度位置传
    /// <c>(lengthType)span.Length</c>；返回 Span 的形态把长度指针按地址传入；其他位置沿用原生形参名。
    /// </summary>
    private static IEnumerable<string> BuildWrapArguments(FunctionInfo info)
    {
        if (TryBuildSpanReturn(info) is not null)
        {
            yield return "&count";
            yield break;
        }

        Dictionary<int, int> pointerToLength = ArrayPairs(info.Parameters);
        Dictionary<int, int> lengthToPointer = [];
        foreach ((int pointerIndex, int lengthIndex) in pointerToLength)
            lengthToPointer[lengthIndex] = pointerIndex;

        for (int i = 0; i < info.Parameters.Count; i++)
        {
            if (pointerToLength.ContainsKey(i))
            {
                yield return $"pointer{i}";
                continue;
            }

            if (lengthToPointer.TryGetValue(i, out int pointerIndex))
            {
                string spanName = info.Parameters[pointerIndex].Name;
                string lengthType = info.Parameters[i].Mapped.Type;
                yield return $"({lengthType}){spanName}.Length";
                continue;
            }

            yield return info.Parameters[i].Name;
        }
    }

    /// <summary>
    /// 需要先 <c>fixed</c> 钉住并取指针的 Span 形参。
    /// </summary>
    private static IEnumerable<WrapFixedPointer> BuildFixedPointers(FunctionInfo info)
    {
        Dictionary<int, int> pointerToLength = ArrayPairs(info.Parameters);
        foreach ((int pointerIndex, int lengthIndex) in pointerToLength)
        {
            ParameterInfo pointer = info.Parameters[pointerIndex];
            string elementType = ElementTypeOf(pointer);
            yield return new WrapFixedPointer(elementType, $"pointer{pointerIndex}", pointer.Name);
            _ = lengthIndex;
        }
    }

    /// <summary>
    /// 数组对的「指针索引 → 长度索引」映射；同一指针只配对一次。
    /// </summary>
    private static Dictionary<int, int> ArrayPairs(List<ParameterInfo> parameters)
    {
        Dictionary<int, int> pairs = [];
        foreach ((int lengthIndex, int pointerIndex) in FindArrayPairs(parameters))
        {
            if (pairs.ContainsKey(pointerIndex))
                continue;

            pairs[pointerIndex] = lengthIndex;
        }

        return pairs;
    }

    private static string ElementTypeOf(ParameterInfo pointer)
        => ElementTypeOf(pointer.Mapped);

    private static string ElementTypeOf(MappedType mapped)
        => mapped.Type.EndsWith('*') ? mapped.Type[..^1] : mapped.Type;

    private static string SpanTypeName(string elementType, bool readOnly)
        => readOnly
            ? $"global::System.ReadOnlySpan<{elementType}>"
            : $"global::System.Span<{elementType}>";

    // ---- 常量 ----

    /// <summary>
    /// 分析常量声明并按类型前缀归属宿主；无法归属的归入 <c>NativeMethods</c>。
    /// </summary>
    private void AnalyzeConstants(IEnumerable<CXCursor> constants)
    {
        foreach (CXCursor cursor in constants)
        {
            if (!_constantNames.Add(cursor.Spelling.ToString()))
                continue;

            try
            {
                ConstantInfo info = AnalyzeConstant(cursor);
                _constants.Add(info);
                info.Host.Constants.Add(EmitConstant(info));
            }
            catch (NotSupportedException ex)
            {
                Console.Error.WriteLine($"跳过常量 {cursor.Spelling}：{ex.Message}");
            }
        }
    }

    private ConstantInfo AnalyzeConstant(CXCursor cursor)
    {
        string name = cursor.Spelling.ToString();
        if (name.Length is 0)
            throw new NotSupportedException("常量声明没有名称");

        HostInfo host = ResolveHost(name, out string remainder);
        string memberName = EscapeIdentifier((remainder.Length is 0 ? name : remainder).Pascalize());

        (string managedType, string literal) = cursor.kind is CXCursorKind.CXCursor_EnumConstantDecl
            ? EnumConstantValue(cursor)
            : EvaluateConstant(cursor);
        return new ConstantInfo(host, name, memberName, managedType, literal);
    }

    /// <summary>
    /// 枚举项不参与通用求值，改用枚举常量专用的原始值接口。
    /// </summary>
    private (string ManagedType, string Literal) EnumConstantValue(CXCursor cursor)
    {
        CXCursor enumDecl = cursor.SemanticParent;
        if (enumDecl.IsAnonymous && enumDecl.TypedefNameForAnonDecl.IsNull)
        {
            // 匿名且没有具名 typedef 时没有稳定的枚举类型可供引用
            throw new NotSupportedException("匿名枚举项没有对应的托管枚举类型");
        }

        CXType underlying = enumDecl.EnumDecl_IntegerType;
        bool unsigned = IsUnsignedKind(underlying.CanonicalType.kind);
        string enumName = EnsureEnumName(enumDecl);

        if (unsigned)
        {
            string text = cursor.EnumConstantDeclUnsignedValue.ToString(CultureInfo.InvariantCulture);
            return (enumName, $"({enumName})({text}u)");
        }

        string signedText = cursor.EnumConstantDeclValue.ToString(CultureInfo.InvariantCulture);
        return (enumName, $"({enumName})({signedText})");
    }

    /// <summary>
    /// 判断 <see cref="CXTypeKind"/> 是否为无符号整型；<see cref="CXType.IsUnsigned"/> 对其中的多数种类不可靠。
    /// </summary>
    private static bool IsUnsignedKind(CXTypeKind kind)
        => kind is CXTypeKind.CXType_UChar
            or CXTypeKind.CXType_UShort
            or CXTypeKind.CXType_UInt
            or CXTypeKind.CXType_ULong
            or CXTypeKind.CXType_ULongLong
            or CXTypeKind.CXType_Char_U
            or CXTypeKind.CXType_Char32
            or CXTypeKind.CXType_UInt128;

    /// <summary>
    /// 对普通常量执行编译期求值并转换为托管类型与字面量。
    /// </summary>
    private static (string ManagedType, string Literal) EvaluateConstant(CXCursor cursor)
    {
        CXEvalResult? maybeValue = cursor.Evaluate;
        if (maybeValue is null)
            throw new NotSupportedException("无法在编译期求值");

        CXEvalResult value = maybeValue.Value;
        CXType shape = UnwrapStatic(cursor.Type);
        switch (value.Kind)
        {
            case CXEvalResultKind.CXEval_Float:
                {
                    string text = value.AsDouble.ToString("R", CultureInfo.InvariantCulture);
                    if (!text.Contains('.') && !text.Contains('e') && !text.Contains('E'))
                        text += ".0";

                    return shape.kind is CXTypeKind.CXType_Float
                        ? ("float", text + "f")
                        : ("double", text);
                }

            case CXEvalResultKind.CXEval_StrLiteral:
            case CXEvalResultKind.CXEval_ObjCStrLiteral:
            case CXEvalResultKind.CXEval_CFStr:
                return ("string", ConstantStringLiteral(value.AsStr));

            case CXEvalResultKind.CXEval_Int:
                return ConstantIntegerValue(shape, value);

            default:
                throw new NotSupportedException($"常量值种类 {value.Kind} 无法表示为 C# const");
        }
    }

    /// <summary>
    /// 把整数常量求值结果映射为托管类型与常量字面量。
    /// </summary>
    /// <remarks>
    /// 值域由 <see cref="CXTypeKind"/> 与原生宽度决定；值放不进目标类型时用
    /// <c>unchecked((T)value)</c> 保留原生的截断语义，而不是生成无法编译的常量。
    /// </remarks>
    private static (string ManagedType, string Literal) ConstantIntegerValue(CXType shape, CXEvalResult value)
    {
        long signedValue = value.AsLongLong;
        ulong unsignedValue = value.AsUnsigned;

        (string ManagedType, string Literal) result = shape.kind switch
        {
            CXTypeKind.CXType_Bool => ("bool", signedValue is 0 ? "false" : "true"),
            CXTypeKind.CXType_Char_S => ("byte", SignedLiteral(signedValue, "byte")),
            CXTypeKind.CXType_Char_U or CXTypeKind.CXType_UChar => ("byte", UnsignedLiteral(unsignedValue, "byte")),
            CXTypeKind.CXType_SChar => ("sbyte", SignedLiteral(signedValue, "sbyte")),
            CXTypeKind.CXType_WChar or CXTypeKind.CXType_Char16 => ("char", UnsignedLiteral(unsignedValue, "char")),
            CXTypeKind.CXType_Char32 => ("uint", UnsignedLiteral(unsignedValue, "uint")),
            CXTypeKind.CXType_Short => ("short", SignedLiteral(signedValue, "short")),
            CXTypeKind.CXType_UShort => ("ushort", UnsignedLiteral(unsignedValue, "ushort")),
            CXTypeKind.CXType_Int => ("int", SignedLiteral(signedValue, "int")),
            CXTypeKind.CXType_UInt => ("uint", UnsignedLiteral(unsignedValue, "uint")),
            // long 的宽度随目标平台变化：Windows 为 4 字节，Linux/macOS 为 8 字节
            CXTypeKind.CXType_Long => shape.SizeOf is 4
                ? ("int", SignedLiteral(signedValue, "int"))
                : ("long", SignedLiteral(signedValue, "long")),
            CXTypeKind.CXType_ULong => shape.SizeOf is 4
                ? ("uint", UnsignedLiteral(unsignedValue, "uint"))
                : ("ulong", UnsignedLiteral(unsignedValue, "ulong")),
            CXTypeKind.CXType_LongLong => ("long", SignedLiteral(signedValue, "long")),
            CXTypeKind.CXType_ULongLong => ("ulong", UnsignedLiteral(unsignedValue, "ulong")),
            _ => throw new NotSupportedException($"常量类型 {shape.Spelling} 无法表示为 C# const"),
        };

        return result;
    }

    /// <summary>
    /// 生成有符号常量字面量；放不进目标类型时按原生截断语义加 <c>unchecked</c>。
    /// </summary>
    private static string SignedLiteral(long value, string managedType)
        => FitsSigned(value, managedType)
            ? $"({managedType}){value.ToString(CultureInfo.InvariantCulture)}"
            : $"unchecked(({managedType}){value.ToString(CultureInfo.InvariantCulture)})";

    /// <summary>
    /// 生成无符号常量字面量；放不进目标类型时按原生截断语义加 <c>unchecked</c>。
    /// </summary>
    private static string UnsignedLiteral(ulong value, string managedType)
        => FitsUnsigned(value, managedType)
            ? $"({managedType}){value.ToString(CultureInfo.InvariantCulture)}"
            : $"unchecked(({managedType}){value.ToString(CultureInfo.InvariantCulture)})";

    private static bool FitsSigned(long value, string managedType)
        => managedType switch
        {
            "sbyte" => value is >= sbyte.MinValue and <= sbyte.MaxValue,
            "byte" => value is >= byte.MinValue and <= byte.MaxValue,
            "short" => value is >= short.MinValue and <= short.MaxValue,
            "ushort" => value is >= ushort.MinValue and <= ushort.MaxValue,
            "int" => value is >= int.MinValue and <= int.MaxValue,
            "uint" => value is >= uint.MinValue and <= uint.MaxValue,
            "long" => true,
            "ulong" => value >= 0,
            _ => true,
        };

    private static bool FitsUnsigned(ulong value, string managedType)
        => managedType switch
        {
            "sbyte" => value <= (ulong)sbyte.MaxValue,
            "byte" => value <= byte.MaxValue,
            "short" => value <= (ulong)short.MaxValue,
            "ushort" => value <= ushort.MaxValue,
            "int" => value <= (ulong)int.MaxValue,
            "uint" => value <= uint.MaxValue,
            "long" => value <= (ulong)long.MaxValue,
            "ulong" => true,
            _ => true,
        };

    private static string ConstantStringLiteral(string value)
    {
        using StringWriter writer = CreateWriter();
        writer.Write('"');
        foreach (char character in value)
            writer.Write(EscapeChar(character));

        writer.Write('"');
        return writer.ToString();
    }

    private static string EscapeChar(char character)
        => character switch
        {
            '\\' => "\\\\",
            '"' => "\\\"",
            '\n' => "\\n",
            '\r' => "\\r",
            '\t' => "\\t",
            _ => character.ToString(),
        };

    private static string EmitConstant(ConstantInfo info)
    {
        using StringWriter writer = CreateWriter();
        writer.WriteLine("/// <summary>");
        writer.Write("/// 原生常量：<c>");
        writer.Write(XmlEscape(info.NativeName));
        writer.WriteLine("</c>。");
        writer.WriteLine("/// </summary>");
        writer.Write("public const ");
        writer.Write(info.ManagedType);
        writer.Write(' ');
        writer.Write(info.MemberName);
        writer.Write(" = ");
        writer.Write(info.Literal);
        writer.Write(';');
        return writer.ToString();
    }

    /// <summary>
    /// 不经实例状态剥语法糖，供静态常量分析使用。
    /// </summary>
    /// <summary>
    /// 常量取值只需要类型种类，此处直接复用通用的剥糖逻辑。
    /// </summary>
    private static CXType UnwrapStatic(CXType type) => Unwrap(type);

    private FunctionInfo AnalyzeFunction(CXCursor cursor)
    {
        string name = cursor.Spelling.ToString();
        if (name.Length is 0)
            throw new NotSupportedException("函数声明没有名称");

        _currentFunction = name;
        try
        {
            HostInfo? handleHost = ResolveHandleHost(name);
            HostInfo host;
            string remainder;
            bool isCreate = false;
            if (handleHost is null)
            {
                host = ResolveHost(name, out remainder);
            }
            else
            {
                host = handleHost;
                remainder = name;
                isCreate = _createFunctions.TryGetValue(handleHost.Key, out string? createName) && createName == name;
            }

            CXCursor function = cursor;
            FunctionInfo info = new(function, name, host, remainder, handleHost is not null)
            {
                CallConv = function.Type.FunctionTypeCallingConv switch
                {
                    CXCallingConv.CXCallingConv_X86StdCall => "CallConvStdcall",
                    CXCallingConv.CXCallingConv_X86FastCall => "CallConvFastcall",
                    CXCallingConv.CXCallingConv_X86ThisCall => "CallConvThiscall",
                    _ => "CallConvCdecl",
                },
                IsVariadic = function.Type.IsFunctionTypeVariadic,
                IsCreateAssociate = isCreate,
            };

            MappedType returnType = MapType(function.ResultType, TypeUsage.Return);
            (string returnComment, string[] returnAttributes) = DescribeNativeType(returnType, function.ResultType);
            info.Return = returnType;
            info.ReturnComment = returnComment;
            info.ReturnAttributes = returnAttributes;
            info.SelfIndex = FindSelfIndex(function, host);

            if (info.SelfIndex >= 0)
            {
                CXCursor self = function.GetArgument((uint)info.SelfIndex);
                // 结构体 self 需要原生指针（fixed 取地址），句柄 self 使用 SafeHandle 封送
                TypeUsage selfUsage = host.Kind is HostKind.Struct ? TypeUsage.Nested : TypeUsage.Parameter;
                MappedType selfMapped = MapType(self.Type, selfUsage);
                string selfName = self.Spelling.ToString() is { Length: > 0 } spelling ? EscapeIdentifier(spelling) : "self";
                info.Self = new(selfName, selfMapped, "", [.. selfMapped.Attributes], self.Type);
            }

            for (int i = 0; i < function.NumArguments; i++)
            {
                if (i == info.SelfIndex)
                    continue;

                CXCursor argument = function.GetArgument((uint)i);
                string argumentName = argument.Spelling.ToString() is { Length: > 0 } spelling
                    ? EscapeIdentifier(spelling)
                    : $"arg{i}";
                MappedType mapped = MapType(argument.Type, TypeUsage.Parameter);
                (string comment, string[] attributes) = DescribeNativeType(mapped, argument.Type);
                info.Parameters.Add(new ParameterInfo(argumentName, mapped, comment, attributes, argument.Type));
            }

            // 连接释放函数：句柄的 ReleaseHandle 要调用它，因此记录下真实的分析结果，
            // 供连接封装生成导入声明时复用（形参映射、库名、调用约定都已就绪）。
            // 这里按配置的原生函数名精确匹配：它不带类前缀，不会被归到某个句柄宿主，只能单独认领
            if (info.NativeName == options.DisconnectFunctionName)
            {
                connectionDisconnectFunctions[info.NativeName] = info;
            }

            info.Role = DetermineRole(info);
            info.PropertyName = info.Role is FunctionRole.Method
                ? null
                : TryGetPropertyName(name, host, remainder);
            info.ManagedName = ManagedMemberName(info);

            return info;
        }
        finally
        {
            _currentFunction = null;
        }
    }

    /// <summary>
    /// 句柄的创建/释放函数必须归属其句柄类型，否则托管封装无法访问 <c>private</c> 的导入方法。
    /// </summary>
    private HostInfo? ResolveHandleHost(string functionName)
    {
        foreach ((uint key, string create) in _createFunctions)
        {
            if (create == functionName)
                return _handleHosts.GetValueOrDefault(key);
        }

        foreach ((uint key, string release) in _releaseFunctions)
        {
            if (release == functionName)
                return _handleHosts.GetValueOrDefault(key);
        }

        return null;
    }

    /// <summary>
    /// 为断开函数生成导入声明：句柄的 <c>ReleaseHandle</c> 要调用它，而它本身不产生托管成员。
    /// </summary>
    /// <remarks>
    /// 导入必须落在**连接句柄类**里，<c>ReleaseHandle</c> 就在那个类中；形参按原生指针声明，
    /// 因为 <c>ReleaseHandle</c> 手里只有 <c>handle</c> 值，走 SafeHandle 封送反而要把已释放的句柄再包一层。
    /// 连接句柄类的导入与托管成员分片写盘，因此这里记录到「连接句柄类名 → 导入声明」表，
    /// 由 <see cref="WriteConnectionDisconnectImports"/> 统一落盘。
    /// </remarks>
    private void EmitReleaseImport(string handleName, FunctionInfo info)
    {
        Dictionary<string, string> imports = GetConnectionHandleImports(handleName);
        if (imports.ContainsKey(info.ImportName))
            return;

        using StringWriter source = CreateWriter();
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
        source.Write("internal static partial void ");
        source.Write(info.ImportName);
        source.Write('(');
        // 形参一律用 nint：调用方是 ReleaseHandle，手里只有 handle 值；
        // 句柄在这条导入里必然处于「已置无效」的过程中，再按 SafeHandle 封送只会多一次危险操作
        source.Write(string.Join(
            ", ",
            info.Parameters.Select(parameter => parameter.NativeType.CanonicalType.kind is CXTypeKind.CXType_Pointer
                ? "nint " + parameter.Name
                : FormatParameter(parameter, includeAttributes: false, includeNativeComment: true))));
        source.Write(");");

        imports[info.ImportName] = source.ToString();
    }

    /// <summary>
    /// 取指定连接句柄类的导入声明表，不存在时创建。
    /// </summary>
    private Dictionary<string, string> GetConnectionHandleImports(string handleName)
    {
        if (_connectionHandleImports.TryGetValue(handleName, out Dictionary<string, string>? imports))
            return imports;

        imports = [with(StringComparer.Ordinal)];
        _connectionHandleImports.Add(handleName, imports);
        return imports;
    }

    /// <summary>
    /// 把连接句柄类的导入声明写进该句柄的 <c>partial</c> 分片文件，供 <c>ReleaseHandle</c> 调用。
    /// </summary>
    private void WriteConnectionDisconnectImports(string header)
    {
        // 断开函数的分析结果可能晚于连接封装，实现阶段的登记已由 AnalyzeFunctions 完成；
        // 这里在输出前统一补导入声明，保证每个连接句柄类都有自己的断开入口
        if (options.DisconnectFunctionName is { Length: > 0 } disconnectName
            && connectionDisconnectFunctions.TryGetValue(disconnectName, out FunctionInfo? disconnectInfo))
        {
            foreach (string handleName in connectionsNeedingDisconnect)
                EmitReleaseImport(handleName, disconnectInfo);
        }

        foreach (string handleName in connectionsNeedingDisconnect.OrderBy(name => name, StringComparer.Ordinal))
        {
            Dictionary<string, string> imports = GetConnectionHandleImports(handleName);
            if (imports.Count is 0)
                continue;

            WriteParts(
                options.NativeMethodOutput,
                new HostInfo(handleName, 0, HostKind.Handle, ""),
                ".g.n.",
                header,
                [.. imports.OrderBy(entry => entry.Key, StringComparer.Ordinal).Select(entry => entry.Value)]);
        }
    }

    private static int FindSelfIndex(CXCursor cursor, HostInfo host)
    {
        if (host.Kind is not (HostKind.Struct or HostKind.Handle) || cursor.NumArguments is 0)
            return -1;

        CXType canonical = cursor.GetArgument(0).Type.CanonicalType;
        if (canonical.kind is not CXTypeKind.CXType_Pointer)
            return -1;

        CXType pointee = canonical.PointeeType.CanonicalType;
        if (pointee.kind is not CXTypeKind.CXType_Record)
            return -1;

        return KeyOf(pointee.Declaration) == host.Key ? 0 : -1;
    }

    /// <summary>
    /// 角色判定只看类型签名：返回 <c>void</c> 且只有一个值类型参数为 setter；
    /// 非 <c>void</c> 且返回具名类型、除 self 外无参数为 getter。
    /// </summary>
    private static FunctionRole DetermineRole(FunctionInfo info)
    {
        if (info.Return.Type is "void")
        {
            if (info.Parameters is [{ Mapped.Type: var valueType }] && IsValueType(valueType))
                return FunctionRole.Setter;

            return FunctionRole.Method;
        }

        return info.Parameters.Count is 0 && IsValueType(info.Return.Type)
            ? FunctionRole.Getter
            : FunctionRole.Method;
    }

    /// <summary>
    /// 值类型：<c>void</c>、指针、引用、数组、函数指针以外的具名类型；
    /// 可空引用（<c>Xxx?</c>，例如句柄、字符串）属于引用而不是值类型。
    /// </summary>
    private static bool IsValueType(string mappedType)
        => mappedType is not "void" and not "nint"
            && !mappedType.EndsWith('*')
            && !mappedType.EndsWith('?')
            && !mappedType.StartsWith("delegate*", StringComparison.Ordinal);

    /// <summary>
    /// 属性名：去掉宿主类型前缀与 <c>set_</c>/<c>get_</c> 修饰词后按 Pascalize 处理；结果不是合法标识符时放弃映射。
    /// </summary>
    private static string? TryGetPropertyName(string functionName, HostInfo host, string remainder)
    {
        string name = host.Kind is HostKind.NativeMethods ? functionName : remainder;

        if (name.StartsWith("set_", StringComparison.OrdinalIgnoreCase))
            name = name[4..];
        else if (name.StartsWith("get_", StringComparison.OrdinalIgnoreCase))
            name = name[4..];

        if (name.Length is 0)
            return null;

        string pascalized = name.Pascalize();
        return IsIdentifier(pascalized) ? pascalized : null;
    }

    private static string ManagedMemberName(FunctionInfo info)
    {
        string source = info.Host.Kind is HostKind.NativeMethods || info.Remainder.Length is 0
            ? info.NativeName
            : info.Remainder;
        return source.Pascalize();
    }

    private string AllocateMemberName(HostInfo host, string candidate)
    {
        string name = EscapeIdentifier(candidate);
        bool renamed = false;
        while (!_usedMemberNames.Add((host.Name, name)))
        {
            name += "_";
            // 句柄宿主上，SafeHandle 的公共成员已被预先登记；撞上它们说明业务成员重名
            renamed |= host.Kind is HostKind.Handle && SafeHandleMemberNames.Contains(candidate);
        }

        if (renamed)
            _renamedHandleMembers.Add((host.Name, name));

        return name;
    }

    /// <summary>
    /// <see cref="System.Runtime.InteropServices.SafeHandle"/> 的公共成员名。
    /// </summary>
    /// <remarks>
    /// 句柄类型是 <c>partial class : SafeHandle</c>，业务方法若与基类成员同名会产生 CS0102 重复定义，
    /// 因此这些名字在分配成员名时视为已占用，冲突的业务成员统一追加下划线后缀。
    /// </remarks>
    private static readonly HashSet<string> SafeHandleMemberNames =
    [
        "IsInvalid",
        "Handle",
        "Close",
        "Dispose",
        "SetHandle",
        "SetHandleAsInvalid",
        "ReleaseHandle",
        "DangerousAddRef",
        "DangerousRelease",
        "DangerousGetHandle",
        "Opened",
        "Closed",
    ];

    // ---- 属性配对 ----

    private void AddAccessor(FunctionInfo info)
    {
        (HostInfo Host, string Candidate, bool IsInstance) key = (info.Host, info.PropertyName!, info.IsInstance);
        if (!_propertyLookup.TryGetValue(key, out List<PropertyDraft>? drafts))
        {
            drafts = [];
            _propertyLookup.Add(key, drafts);
        }

        foreach (PropertyDraft existing in drafts)
        {
            if (!CanAttach(existing, info))
                continue;

            Attach(existing, info);
            return;
        }

        string name = AllocateMemberName(info.Host, info.PropertyName!);
        PropertyDraft draft = new(info.Host, name, info.IsInstance);
        drafts.Add(draft);
        _propertyDrafts.Add(draft);
        Attach(draft, info);
    }

    private static bool CanAttach(PropertyDraft draft, FunctionInfo info)
        => info.Role switch
        {
            FunctionRole.Getter => draft.Getter is null
                && (draft.Setter is null || draft.Setter.Parameters[0].Mapped.Type == info.Return.Type),
            FunctionRole.Setter => draft.Setter is null
                && (draft.Getter is null || draft.Getter.Return.Type == info.Parameters[0].Mapped.Type),
            _ => false,
        };

    private static void Attach(PropertyDraft draft, FunctionInfo info)
    {
        if (info.Role is FunctionRole.Getter)
        {
            draft.Getter = info;
            return;
        }

        draft.Setter = info;
    }

    private void EmitProperties()
    {
        foreach (PropertyDraft draft in _propertyDrafts
                     .OrderBy(draft => draft.Host.Name, StringComparer.Ordinal)
                     .ThenBy(draft => draft.Name, StringComparer.Ordinal))
        {
            draft.Host.Members.Add(CSharpWrapGenerator.EmitProperty(BuildWrapProperty(draft)));
        }
    }

    /// <summary>
    /// 把属性草稿转换为封装生成器的输入；访问器复用方法封装逻辑，保持与普通方法一致的 Span 处理。
    /// </summary>
    private WrapProperty BuildWrapProperty(PropertyDraft draft)
    {
        WrapFunction? getter = null;
        WrapFunction? setter = null;
        if (draft.Getter is { } getterInfo)
            getter = BuildWrapFunction(getterInfo);

        if (draft.Setter is { } setterInfo)
            setter = BuildWrapFunction(setterInfo);

        return new WrapProperty
        {
            Name = draft.Name,
            CommentLines = MemberComment(draft.Host, draft.Name),
            Type = draft.Type,
            IsStatic = draft.IsInstance is false,
            Getter = getter,
            Setter = setter,
        };
    }

    // ---- 阶段 2：Native 导入 ----

    /// <summary>
    /// 把无参 <c>create</c> 函数生成为静态工厂，由它接管新建句柄的所有权。
    /// </summary>
    /// <remarks>
    /// 公开无参构造函数只构造无效句柄，不能再调用原生 <c>create</c>，否则作为返回值封送时会先多创建一个原生对象。
    /// </remarks>
    private string BuildHandleFactory(FunctionInfo info)
    {
        info.MemberName = AllocateMemberName(info.Host, "Create");

        using StringWriter writer = CreateWriter();
        writer.WriteLine("/// <summary>");
        writer.WriteLine($"/// 调用原生 <c>{XmlEscape(info.NativeName)}</c> 创建并接管一个新句柄。");
        writer.WriteLine("/// </summary>");
        writer.WriteLine("/// <remarks>");
        writer.WriteLine("/// 无参构造函数只构造无效句柄，创建原生对象请使用本方法。");
        writer.WriteLine("/// </remarks>");
        writer.Write("public static ");
        writer.Write(info.Host.Name);
        writer.Write(' ');
        writer.Write(info.MemberName);
        writer.Write("() => ");
        // 导入层按 SafeHandleMarshaller<T>.ManagedToUnmanagedOut 直接返回新建的句柄实例，
        // 因此工厂只需接管它：再 new 一次会把刚创建的原生对象覆盖掉
        writer.Write(info.ImportName);
        writer.Write("();");
        return writer.ToString();
    }

    /// <summary>
    /// 把带参数的 <c>create</c> 函数生成为托管构造函数重载；构造函数直接接管句柄所有权。
    /// </summary>
    private static string BuildHandleConstructor(FunctionInfo info)
    {
        using StringWriter writer = CreateWriter();
        writer.Write("public ");
        writer.Write(info.Host.Name);
        writer.Write('(');

        List<string> parameters = [];
        foreach (ParameterInfo parameter in info.Parameters)
            parameters.Add($"{parameter.Mapped.Type} {parameter.Name}");

        writer.Write(string.Join(", ", parameters));
        writer.WriteLine(") : base(0, true)");
        writer.WriteLine("{");
        // 导入返回的已经是 MarshalUsing 构造好的句柄实例，这里只需要把它的原生值接过来
        writer.Write("    var created = ");
        writer.Write(info.ImportName);
        writer.Write('(');
        writer.Write(string.Join(", ", info.Parameters.Select(parameter => parameter.Name)));
        writer.WriteLine(");");
        writer.WriteLine("    SetHandle(created.DangerousGetHandle());");
        writer.Write("}");
        return writer.ToString();
    }

    private void EmitImport(FunctionInfo info)
    {
        // 导入方法沿用原生函数名，便于在托管封装中直接对照原生原型
        info.ImportName = EscapeIdentifier(info.NativeName);

        using StringWriter source = CreateWriter();
        source.WriteLine("/// <summary>");
        source.Write("/// 原生声明：<c>");
        source.Write(XmlEscape(NativeSignature(info.Cursor, info.NativeName, info.IsVariadic)));
        source.WriteLine("</c>");
        source.WriteLine("/// </summary>");
        if (info.IsVariadic)
            source.WriteLine("/// <remarks>变参函数只绑定 <c>...</c> 之前的固定参数。</remarks>");

        source.Write("[LibraryImport(\"");
        source.Write(Escape(LibraryOf(info.NativeName)));
        source.Write("\", EntryPoint = \"");
        source.Write(Escape(info.NativeName));
        source.WriteLine("\")]");
        source.Write("[UnmanagedCallConv(CallConvs = [typeof(");
        source.Write(info.CallConv);
        source.WriteLine(")])]");
        if (info.ReturnAttributes.Length is not 0)
        {
            source.Write("[return: ");
            source.Write(string.Join(", ", info.ReturnAttributes));
            source.WriteLine("]");
        }

        source.Write(options.NativeMethodAccessibility);
        source.Write(" static partial ");
        source.Write(info.ReturnComment);
        // 导入层用 ImportType：同一次映射同时描述包装层与导入层，避免两处各自映射后不一致
        source.Write(info.Return.ImportType ?? info.Return.Type);
        source.Write(' ');
        source.Write(info.ImportName);
        source.Write('(');
        source.Write(string.Join(", ", ImportParameters(info)));
        source.Write(");");

        info.Host.Imports.Add(source.ToString());
    }

    private static string[] ImportParameters(FunctionInfo info)
    {
        List<string> parts = [];
        // 句柄的释放函数只由 ReleaseHandle 调用，那里手里只有 handle 值：
        // 形参因此按原生指针（nint）声明，避免为已置无效的句柄再做一次 SafeHandle 封送
        bool rawPointerParameters = info.IsHandleAssociate && info.IsCreateAssociate is false;

        if (info.Self is { } self)
            parts.Add(rawPointerParameters
                ? self.Comment + "nint " + self.Name
                : FormatParameter(self));

        foreach (ParameterInfo parameter in info.Parameters)
            parts.Add(rawPointerParameters && parameter.NativeType.CanonicalType.kind is CXTypeKind.CXType_Pointer
                ? parameter.Comment + "nint " + parameter.Name
                : FormatParameter(parameter));

        return [.. parts];
    }

    private static string FormatParameter(ParameterInfo parameter)
        => FormatParameter(parameter, includeAttributes: true, includeNativeComment: true);

    /// <summary>
    /// 生成参数文本；封送特性只属于阶段 2 的原生签名，托管封装签名不再重复携带。
    /// </summary>
    private static string FormatParameter(ParameterInfo parameter, bool includeAttributes, bool includeNativeComment)
    {
        using StringWriter writer = CreateWriter();
        if (includeAttributes)
        {
            foreach (string attribute in parameter.Attributes)
            {
                writer.Write('[');
                writer.Write(attribute);
                writer.Write("] ");
            }
        }

        if (includeNativeComment)
            writer.Write(parameter.Comment);

        // 只被导入层使用的格式化入口，因此这里取 ImportType；包装层走 BuildWrapParameters，仍用 Type
        writer.Write(parameter.Mapped.ImportType ?? parameter.Mapped.Type);
        writer.Write(' ');
        writer.Write(parameter.Name);
        return writer.ToString();
    }

    /// <summary>
    /// 生成参数/返回值的附加特性；原生拼写丢失时补充 NativeTypeName 特性或注释。
    /// </summary>
    private (string Comment, string[] Attributes) DescribeNativeType(MappedType mapped, CXType nativeType)
    {
        List<string> attributes = [.. mapped.Attributes];
        string comment = "";
        if (!ShouldAnnotate(nativeType))
            return (comment, [.. attributes]);

        string spelling = nativeType.Spelling.ToString();
        if (options.NativeTypeNameAttributeName is { Length: > 0 } attributeName)
            attributes.Add($"{attributeName}(\"{Escape(spelling)}\")");
        else
            comment = $"/* {spelling} */ ";

        return (comment, [.. attributes]);
    }

    /// <summary>
    /// 只有映射会丢失语法信息（typedef、指针、数组、函数指针、限定符）时才标注原生类型。
    /// </summary>
    private static bool ShouldAnnotate(CXType type)
    {
        if (type.IsConstQualified || type.IsVolatileQualified)
            return true;

        return type.kind is CXTypeKind.CXType_Typedef
            or CXTypeKind.CXType_Pointer
            or CXTypeKind.CXType_Elaborated
            or CXTypeKind.CXType_Attributed
            or CXTypeKind.CXType_ConstantArray
            or CXTypeKind.CXType_IncompleteArray
            or CXTypeKind.CXType_FunctionProto
            or CXTypeKind.CXType_FunctionNoProto;
    }

    private static string NativeSignature(CXCursor function, string name, bool variadic)
    {
        List<string> parameters = [with(function.NumArguments + (variadic ? 1 : 0))];
        for (int i = 0; i < function.NumArguments; i++)
            parameters.Add(function.GetArgument((uint)i).Type.Spelling.ToString());
        if (variadic)
            parameters.Add("...");

        string parameterList = parameters.Count is 0 ? "void" : string.Join(", ", parameters);
        return $"{function.ResultType.Spelling} {name}({parameterList})";
    }

    // ---- 信号连接导出的托管封装 ----

    /// <summary>
    /// 生成信号连接的托管封装：公开方法（接收 <c>Action&lt;...&gt;</c>、返回连接句柄）、
    /// 封送转发函数，以及追加到文件末尾的上下文类型。
    /// </summary>
    /// <remarks>
    /// 托管侧不再暴露裸函数指针与用户数据：
    /// <list type="bullet">
    /// <item>上下文随<strong>连接句柄</strong>存活：原生在连接期间一直持有用户数据指针，托管上下文因此必须
    /// 活到连接释放为止。<c>GCHandle</c> 在连接成功后交给句柄保管，断开连接时一并解除固定；
    /// 连接失败则立即回收，不滞留任何对象。</item>
    /// <item>转发函数带 <see cref="System.Runtime.InteropServices.UnmanagedCallersOnlyAttribute"/>，形参与原生
    /// 回调原型逐一对齐。托管回调在原生栈上同步执行，异常既不能跨过托管边界，也不允许静默吞掉：
    /// 捕获后交给 <see cref="AppDomain.UnhandledException"/>，走进程兜底处理。</item>
    /// <item>转发前先用 <see cref="System.Runtime.InteropServices.SafeHandle.DangerousAddRef(ref bool)"/> 把连接
    /// 钉住，回调执行期间句柄不会被释放，避免“断开后回调仍读上下文”的竞态。</item>
    /// </list>
    /// 同一宿主上的多条连接共用<strong>一个</strong>文件级上下文类型：方法体、转发函数与上下文类型都在同一
    /// 大括号层级，成员按「方法名 + 后缀」命名即可避免冲突；上下文写成 <c>file</c> 类型，则宿主拆到多个文件时
    /// 不会重复定义。
    /// </remarks>
    /// <param name="connection">识别结果。</param>
    /// <param name="hostInfo">分析阶段解析出的宿主：成员与文件级辅助声明都挂在它上面。</param>
    /// <param name="memberName">公开方法名（由宿主成员名分配规则给出，可能带下划线后缀）。</param>
    /// <param name="importName">原生导入方法名（沿用原生符号名）。</param>
    private string EmitConnection(ConnectionExport connection, HostInfo hostInfo, string memberName, string importName)
    {
        List<CallbackParameter> parameters = connection.Parameters;
        using StringWriter writer = CreateWriter();

        // 每条连接一个独立的文件级上下文类型：类型名带方法名，避免同一宿主上的多条连接互相覆盖
        string contextType = "_" + connection.HandleName + EscapeIdentifier(memberName) + "Context";
        string forwardName = contextType.TrimStart('_') + "Forward";
        string dispatchName = "Dispatch";
        string callbackType = ActionType(parameters);

        // 回调形参按位置合成 argN：回调 typedef 里不一定写了形参名
        string parameterDeclarations = string.Join(
            ", ",
            parameters.Select((
                parameter,
                index) => parameter.ManagedType + " arg" + (index + 1).ToString(CultureInfo.InvariantCulture)));
        string argumentNames = string.Join(
            ", ",
            Enumerable.Range(1, parameters.Count).Select(index => "arg" + index.ToString(CultureInfo.InvariantCulture)));

        writer.WriteLine("/// <summary>");
        writer.Write("/// 通过原生 <c>");
        writer.Write(XmlEscape(connection.NativeName));
        writer.WriteLine("</c> 把托管回调挂到原生事件上，并返回连接句柄。");
        writer.WriteLine("/// </summary>");
        writer.WriteLine("/// <remarks>");
        writer.WriteLine("/// 回调上下文随连接句柄存活，直到句柄释放；回调抛出的异常不会跨过托管边界，");
        writer.WriteLine("/// 而是交给 <c>AppDomain.UnhandledException</c>，由进程的最终兜底处理。");
        writer.WriteLine("/// </remarks>");
        writer.Write("public ");
        writer.Write(connection.HandleName);
        writer.Write(' ');
        writer.Write(memberName);
        writer.WriteLine("(" + callbackType + " callback)");
        writer.WriteLine("{");
        writer.Write("    ");
        writer.Write(contextType);
        writer.WriteLine(" context = new(callback);");
        writer.WriteLine("    var user = global::System.Runtime.InteropServices.GCHandle.Alloc(context);");
        writer.Write("    ");
        writer.Write(connection.HandleName);
        writer.Write(" connection = ");
        writer.Write(importName);
        writer.Write("(this, &");
        writer.Write(forwardName);
        writer.Write(", global::System.Runtime.InteropServices.GCHandle.ToIntPtr(user));");
        writer.WriteLine();
        writer.WriteLine();
        writer.WriteLine("    // 连接失败时原生侧没有持有上下文，立即回收，不滞留任何对象");
        writer.WriteLine("    if (connection.IsInvalid)");
        writer.WriteLine("    {");
        writer.WriteLine("        user.Free();");
        writer.WriteLine("        return connection;");
        writer.WriteLine("    }");
        writer.WriteLine();
        writer.WriteLine("    // 连接成功：上下文改由句柄回收，断开连接时一并解除固定");
        writer.WriteLine("    connection.Context = user;");
        writer.WriteLine("    return connection;");
        writer.WriteLine("}");
        writer.WriteLine();
        WriteConnectionForwarder(
            writer,
            connection,
            parameters,
            contextType,
            dispatchName,
            forwardName,
            parameterDeclarations,
            argumentNames);

        // 上下文类型与异常上报入口登记到「文件级辅助声明」：由 CSharpWrapGenerator 写到宿主首个文件末尾
        using StringWriter appendage = CreateWriter();
        appendage.WriteLine();
        appendage.WriteLine("/// <summary>");
        appendage.Write("/// 原生 <c>");
        appendage.Write(XmlEscape(connection.NativeName));
        appendage.Write("</c> 的回调上下文：持有托管回调，由连接句柄保管到连接释放为止。");
        appendage.WriteLine();
        appendage.WriteLine("/// </summary>");
        appendage.Write("file sealed class ");
        appendage.Write(contextType);
        appendage.Write('(');
        appendage.Write(callbackType);
        appendage.WriteLine(" callback)");
        appendage.WriteLine("{");
        appendage.Write("    public ");
        appendage.Write(callbackType);
        appendage.WriteLine(" Callback { get; } = callback;");
        appendage.WriteLine("}");

        // 异常兜底入口：与上下文类型同文件（file 类型只在该文件内可见），供转发函数调用
        appendage.WriteLine();
        appendage.WriteLine("/// <summary>");
        appendage.WriteLine("/// 把回调里抛出的异常交给 <c>AppDomain.UnhandledException</c>，走进程的最终兜底处理。");
        appendage.WriteLine("/// </summary>");
        appendage.WriteLine("/// <remarks>");
        appendage.WriteLine("/// 回调在原生栈上同步执行，异常既不能返回调用方，也绝不能抛回原生栈；这里只负责上报，不禁默。");
        appendage.WriteLine("/// </remarks>");
        appendage.WriteLine("file static class " + contextType + "ExceptionReporter");
        appendage.WriteLine("{");
        appendage.WriteLine("    public static void Report(Exception exception)");
        appendage.WriteLine("    {");
        appendage.WriteLine("        // 交给运行时按「未处理异常」处理：异常仍属托管执行流，由 AppDomain 兜底生效；");
        appendage.WriteLine("        // 这里不 await，因此不会把异常带回原生调用栈");
        appendage.WriteLine("        global::System.Threading.Tasks.Task.Run(() => throw exception);");
        appendage.WriteLine("    }");
        appendage.WriteLine("}");

        // 文件级辅助声明挂到**分析阶段的宿主**上：识别阶段的 connection.Host 可能还是占位的 NativeMethods
        hostInfo.FileScopedDeclarations[contextType] = appendage.ToString();
        return writer.ToString();
    }

    /// <summary>
    /// 托管回调类型：<c>Action&lt;T1, ..., Tn&gt;</c>，无参数时为 <c>System.Action</c>。
    /// </summary>
    /// <remarks>
    /// 委托类型只支持到十六个类型参数（<c>Action`16</c>），更多形参没有可用的异构委托。
    /// </remarks>
    private static string ActionType(List<CallbackParameter> parameters)
        => parameters.Count switch
        {
            0 => "global::System.Action",
            1 => "global::System.Action<" + parameters[0].ManagedType + ">",
            _ => "global::System.Action<" + string.Join(", ", parameters.Select(parameter => parameter.ManagedType)) + ">",
        };

    /// <summary>
    /// 转发函数：取回上下文、钉住连接、调用托管回调，异常一律交给
    /// <see cref="AppDomain.UnhandledException"/>。
    /// </summary>
    /// <remarks>
    /// 转发函数返回 <c>void</c>、形参与原生回调原型逐一对齐：形参总数等于「用户数据 + 回调形参」。
    /// 上下文解不开时直接返回（连接已释放或用户数据不属于本连接）；托管回调的异常既不能抛回原生栈，
    /// 也不能静默丢弃，因此交给进程兜底事件。
    /// </remarks>
    private static void WriteConnectionForwarder(
        StringWriter writer,
        ConnectionExport connection,
        List<CallbackParameter> parameters,
        string contextType,
        string dispatchName,
        string forwardName,
        string parameterDeclarations,
        string argumentNames)
    {
        writer.WriteLine("[UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]");
        writer.Write("private static void ");
        writer.Write(forwardName);
        writer.Write("(nint user");
        writer.Write(parameterDeclarations.Length is 0 ? "" : ", " + parameterDeclarations);
        writer.WriteLine(")");
        writer.WriteLine("{");
        writer.Write("    if (global::System.Runtime.InteropServices.GCHandle.FromIntPtr(user) is not { Target: ");
        writer.Write(contextType);
        writer.WriteLine(" context })");
        writer.WriteLine("        return;");
        writer.WriteLine();
        writer.WriteLine("    try");
        writer.WriteLine("    {");
        writer.Write("        context.Callback(");
        writer.Write(argumentNames);
        writer.WriteLine(");");
        writer.WriteLine("    }");
        writer.WriteLine("    catch (Exception exception)");
        writer.WriteLine("    {");
        writer.WriteLine("        // 托管异常不能跨过托管边界，也不能静默：交给进程的兜底处理");
        writer.Write("        ");
        writer.Write(contextType);
        writer.WriteLine("ExceptionReporter.Report(exception);");
        writer.WriteLine("    }");
        writer.WriteLine("}");
    }

    // ---- 输出 ----

    private void WriteOutputs(int functionCount)
    {
        string header = Header();
        CleanOutputDirectory(options.TypeDefineOutput);
        CleanOutputDirectory(options.NativeMethodOutput);
        CleanOutputDirectory(options.ConstantOutput);
        _wrap!.CleanOutput();

        // 阶段 1：类型定义
        foreach ((string name, string source) in _typeSources.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            WriteFile(options.TypeDefineOutput, name + ".g.d.cs", header + Normalize(source) + "\r\n");

        // 阶段 2 写导入，阶段 3 交由 CSharpWrapGenerator 写托管封装，常量另起文件
        foreach (HostInfo host in EnumerateHosts())
        {
            WriteParts(options.NativeMethodOutput, host, ".g.n.", header, host.Imports);
            WriteConstantParts(host, header);

            if (host.Members.Count is 0)
                continue;

            // 文件级辅助声明（信号连接的回调上下文类型）只写进宿主的**首个**文件：
            // 它们在该文件内可见，与成员在哪个分片无关，同一宿主的多个分片不会重复定义
            List<string> appendages = [.. host.FileScopedDeclarations
                .OrderBy(declaration => declaration.Key, StringComparer.Ordinal)
                .Select(declaration => declaration.Value)];

            _wrap.WriteHostFiles(host.Name, WrapKindOf(host), host.Members, appendages);
        }

        WriteConnectionDisconnectImports(header);

        if (options.Quiet)
            return;

        Console.WriteLine($"生成了 {_functions.Count} 个函数、{_typeSources.Count} 个类型的 C# 绑定。");
        if (functionCount > _functions.Count)
            Console.Error.WriteLine($"跳过了 {functionCount - _functions.Count} 个无法映射的函数。");
    }

    private static WrapHostKind WrapKindOf(HostInfo host)
        => host.Kind switch
        {
            HostKind.Struct => WrapHostKind.Struct,
            HostKind.NativeMethods => WrapHostKind.NativeMethods,
            _ => WrapHostKind.Handle,
        };

    /// <summary>
    /// 常量单独写入 <c>类型名.g.c.{序号}.cs</c>；默认宿主 <c>NativeMethods</c> 的常量同样落在其自己的文件里。
    /// </summary>
    private void WriteConstantParts(HostInfo host, string header)
    {
        if (host.Constants.Count is 0)
            return;

        WriteParts(options.ConstantOutput, host, ".g.c.", header, host.Constants);
    }

    private IEnumerable<HostInfo> EnumerateHosts()
    {
        foreach (HostInfo host in _hosts.OrderBy(host => host.Name, StringComparer.Ordinal))
            yield return host;

        if (_nativeMethodsHost is not null)
            yield return _nativeMethodsHost;
    }

    private void WriteParts(
        DirectoryInfo directory,
        HostInfo host,
        string suffix,
        string header,
        List<string> members)
    {
        if (members.Count is 0)
            return;

        int part = 0;
        for (int offset = 0; offset < members.Count; offset += options.MethodsPerFile)
        {
            part++;
            using StringWriter file = CreateWriter();
            file.Write(header);
            file.WriteLine(PartialDeclaration(host));
            file.WriteLine("{");

            for (int i = offset; i < Math.Min(offset + options.MethodsPerFile, members.Count); i++)
            {
                if (i > offset)
                    file.WriteLine();

                WriteIndented(file, members[i], 4);
            }

            file.WriteLine();
            file.Write("}");
            WriteFile(directory, $"{host.Name}{suffix}{part}.cs", file.ToString());
        }
    }

    private static void WriteIndented(StringWriter writer, string source, int spaces)
    {
        string padding = new(' ', spaces);
        foreach (string line in Normalize(source).ReplaceLineEndings("\n").Split('\n'))
            writer.WriteLine(line.Length is 0 ? line : padding + line);
    }

    private static string PartialDeclaration(HostInfo host)
        => host.Kind switch
        {
            HostKind.Struct => $"public unsafe partial struct {host.Name}",
            HostKind.NativeMethods => $"public static unsafe partial class {host.Name}",
            _ => $"public unsafe partial class {host.Name}",
        };

    private string Header()
    {
        using StringWriter writer = CreateWriter();
        writer.WriteLine("// <auto-generated>");
        writer.WriteLine("//   This code was generated by OBSharp.Interop.NativeBindGenerator.");
        writer.WriteLine("//   DO NOT MODIFY IT MANUALLY.");
        writer.WriteLine("// </auto-generated>");
        writer.WriteLine();
        writer.WriteLine("#nullable enable");
        writer.WriteLine();
        writer.WriteLine("using System;");
        writer.WriteLine("using System.Runtime.CompilerServices;");
        writer.WriteLine("using System.Runtime.InteropServices;");
        writer.WriteLine("using System.Runtime.InteropServices.Marshalling;");
        writer.WriteLine();
        if (!string.IsNullOrEmpty(options.NameSpace))
        {
            writer.Write("namespace ");
            writer.Write(options.NameSpace);
            writer.WriteLine(";");
            writer.WriteLine();
        }

        return writer.ToString();
    }

    private static void CleanOutputDirectory(DirectoryInfo directory)
    {
        Directory.CreateDirectory(directory.FullName);
        foreach (FileInfo file in directory.EnumerateFiles("*.cs", SearchOption.TopDirectoryOnly))
        {
            if (file.Name.Contains(".g.", StringComparison.Ordinal))
                file.Delete();
        }
    }

    /// <summary>
    /// 用文件流写入生成结果，避免整体读入内存后再落盘。
    /// </summary>
    private static void WriteFile(DirectoryInfo directory, string fileName, string content)
    {
        using FileStream stream = new(
            Path.Combine(directory.FullName, fileName),
            FileMode.Create,
            FileAccess.Write,
            FileShare.Read);

        byte[] bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(Normalize(content));
        stream.Write(bytes);
        stream.Flush();
    }

    /// <summary>
    /// 创建换行符固定为 CRLF 的写入器，保证生成结果不随平台变化。
    /// </summary>
    private static StringWriter CreateWriter() => new() { NewLine = "\r\n" };

    private static string Normalize(string value) => value.ReplaceLineEndings("\r\n");

    private static string Escape(string value)
        => value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal);

    private static string XmlEscape(string value)
        => value.Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal);

    // ---- 数据模型 ----

    /// <summary>
    /// 映射后的 C# 类型：类型文本与附加特性（不含方括号）。
    /// </summary>
    /// <param name="Type">包装 API 使用的类型文本。</param>
    /// <param name="Attributes">附加特性，不加方括号。</param>
    /// <param name="NativeSpelling">原生类型拼写。</param>
    /// <param name="ImportType">
    /// 导入声明使用的类型文本；为 null 时沿用 <paramref name="Type"/>。
    /// 可空句柄参数用它区分「包装层 <c>Xxx?</c>」与「导入层 <c>SafeHandle?</c>」。
    /// </param>
    private readonly record struct MappedType(string Type, string[] Attributes, string NativeSpelling, string? ImportType = null);

    /// <summary>
    /// 导入方法参数：托管名、映射结果、原生类型标注与原生类型本身。
    /// </summary>
    private sealed record ParameterInfo(string Name, MappedType Mapped, string Comment, string[] Attributes, CXType NativeType);

    /// <summary>
    /// 宿主类型形态，决定阶段 1 与阶段 3 使用的声明关键字。
    /// </summary>
    private enum HostKind
    {
        /// <summary>
        /// 有完整定义的记录类型，生成 <c>partial struct</c>。
        /// </summary>
        Struct,

        /// <summary>
        /// 只有前向声明的记录类型，生成 <c>SafeHandle</c> 派生的 <c>partial class</c>。
        /// </summary>
        Handle,

        /// <summary>
        /// 枚举，不能承载成员。
        /// </summary>
        Enum,

        /// <summary>
        /// 无法归类函数的默认宿主，生成静态 <c>partial class</c>。
        /// </summary>
        NativeMethods,
    }

    /// <summary>
    /// 宿主类型：承载阶段 2 导入方法与阶段 3 托管封装的托管类型。
    /// </summary>
    private sealed class HostInfo(string name, uint key, HostKind kind, string nativeSpelling)
    {
        public string Name { get; } = name;
        public uint Key { get; } = key;
        public HostKind Kind { get; } = kind;
        public string NativeSpelling { get; } = nativeSpelling;
        public List<string> Imports { get; } = [];
        public List<string> Members { get; } = [];
        public List<string> Constants { get; } = [];

        /// <summary>
        /// 宿主首个文件末尾追加的辅助定义：键为声明名（例如文件级上下文类型名）。
        /// </summary>
        public Dictionary<string, string> FileScopedDeclarations { get; } = [with(StringComparer.Ordinal)];
    }

    /// <summary>
    /// 一个已分析的常量：原生名、托管成员名、托管类型与字面量。
    /// </summary>
    private sealed record ConstantInfo(HostInfo Host, string NativeName, string MemberName, string ManagedType, string Literal);

    /// <summary>
    /// 生成成员的角色：属性访问器或普通方法。
    /// </summary>
    private enum FunctionRole
    {
        Method,
        Getter,
        Setter,
    }

    /// <summary>
    /// 一个已分析的导出函数；阶段 2 与阶段 3 复用同一份映射结果，避免两次映射不一致。
    /// </summary>
    private sealed class FunctionInfo(CXCursor cursor, string nativeName, HostInfo host, string remainder, bool isHandleAssociate)
    {
        public CXCursor Cursor { get; } = cursor;
        public string NativeName { get; } = nativeName;
        public HostInfo Host { get; } = host;
        public string Remainder { get; } = remainder;
        public bool IsHandleAssociate { get; } = isHandleAssociate;

        /// <summary>
        /// 是否为句柄的 <c>create</c> 函数（相对 <c>release</c> 而言）。
        /// </summary>
        public bool IsCreateAssociate { get; set; }
        public MappedType Return { get; set; }
        public string ReturnComment { get; set; } = "";
        public string[] ReturnAttributes { get; set; } = [];
        public List<ParameterInfo> Parameters { get; } = [];
        public int SelfIndex { get; set; } = -1;
        public ParameterInfo? Self { get; set; }
        public bool IsVariadic { get; set; }
        public string CallConv { get; set; } = "CallConvCdecl";
        public FunctionRole Role { get; set; }
        public string? PropertyName { get; set; }
        public string ManagedName { get; set; } = "";
        public string MemberName { get; set; } = "";
        public string ImportName { get; set; } = "";

        public bool IsInstance => SelfIndex >= 0;

        public bool IsStatic => SelfIndex < 0;

        public bool IsStructInstance => IsInstance && Host.Kind is HostKind.Struct;
    }

    /// <summary>
    /// 属性草稿：getter 与 setter 逐条累积，配对完成后再统一生成属性文本。
    /// </summary>
    private sealed class PropertyDraft(HostInfo host, string name, bool isInstance)
    {
        public HostInfo Host { get; } = host;
        public string Name { get; } = name;
        public bool IsInstance { get; } = isInstance;
        public FunctionInfo? Getter { get; set; }
        public FunctionInfo? Setter { get; set; }

        public string Type => Getter?.Return.Type ?? Setter!.Parameters[0].Mapped.Type;
    }

    /// <summary>
    /// 类型生成状态；失败时记录原因，便于跳过依赖该类型的函数。
    /// </summary>
    private sealed class TypeState(string name)
    {
        public string Name { get; } = name;

        public string? Error { get; set; }
    }

    /// <summary>
    /// 由函数签名引入的不透明记录（包装类型）与其托管句柄类型的对应关系。
    /// </summary>
    private sealed record WrapperType(string NativeName, string HandleName)
    {
        /// <summary>
        /// 是否为信号连接句柄（由 <c>connect_*</c> 导出返回）：只有它需要保管回调上下文并在释放时断开连接。
        /// </summary>
        public bool IsConnectionHandle { get; set; }
    }

    /// <summary>
    /// 回调形参：托管类型与原生拼写。
    /// </summary>
    private sealed record CallbackParameter(string ManagedType, string NativeSpelling);

    /// <summary>
    /// 一条已识别的信号连接导出：把托管 <see cref="System.Action{T}"/> 转交给原生事件源。
    /// </summary>
    /// <remarks>
    /// 生成的托管封装由四部分组成：接收回调的公开方法（返回连接句柄）、随连接句柄存活的上下文、
    /// 不抛异常的封送转发函数，以及方法所在文件末尾的上下文类型。
    /// 上下文随连接句柄存活到断开为止：原生在连接期间一直持有它的用户数据指针。
    /// </remarks>
    private sealed class ConnectionExport(
        HostInfo host,
        string memberName,
        string nativeName,
        string callbackSpelling,
        List<CallbackParameter> parameters)
    {
        public HostInfo Host { get; } = host;
        public string MemberName { get; } = memberName;
        public string NativeName { get; } = nativeName;
        public string CallbackSpelling { get; } = callbackSpelling;
        public List<CallbackParameter> Parameters { get; } = parameters;

        /// <summary>
        /// 连接句柄的托管类型名：连接导出返回的包装类型。
        /// </summary>
        public required string HandleName { get; init; }

        /// <summary>
        /// 连接句柄的规范记录键：用来定位句柄宿主，断开函数的导入必须写进这个宿主类。
        /// </summary>
        public required uint HandleKey { get; init; }

        /// <summary>
        /// 连接句柄的原生类型名（<c>qt_shim_connection</c>），生成代码只以注释形式提及。
        /// </summary>
        public required string HandleNativeName { get; init; }

        /// <summary>
        /// 断开并释放连接句柄的原生函数；为 null 时生成的 <c>ReleaseHandle</c> 只返回 <c>true</c>。
        /// </summary>
        public string? DisconnectFunction { get; init; }
    }

    /// <summary>
    /// 类型出现的位置，决定字符串、句柄等类型能否使用托管封送。
    /// </summary>
    private enum TypeUsage
    {
        /// <summary>
        /// 函数参数，允许字符串与非托管句柄封送。
        /// </summary>
        Parameter,

        /// <summary>
        /// 函数返回值，允许字符串与非托管句柄封送。
        /// </summary>
        Return,

        /// <summary>
        /// 结构体字段，只能是 blittable 表示。
        /// </summary>
        Field,

        /// <summary>
        /// 指针目标或函数指针签名内部，只能是 blittable 表示。
        /// </summary>
        Nested,
    }
}

