using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

using ClangSharp.Interop;

using Humanizer;

using OBSharp.Interop.NativeBindGenerator.Wrap;

namespace OBSharp.Interop.NativeBindGenerator.C;

/// <summary>
/// 依据 C 头文件中的导出声明生成 C# 绑定，并按「类型定义 / Native 导入 / 托管封装」三个阶段分文件输出。
/// </summary>
/// <remarks>
/// 通用流程（类型、导入、托管封装、常量）都在这里；流程特化的部分由子类通过
/// <see cref="DiscoverExtensions"/>、<see cref="TryMapWrapper"/>、<see cref="EmitExtensionMember"/>
/// 等扩展点接入，Qt 的 C# 绑定见 <c>QtCBindingGenerator</c>。
/// </remarks>
public class CBindingGenerator(ICBindingGeneratorOptions options) : ClangCollector
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly Dictionary<string, string> _typeNameMap = new(options.TypeMap, StringComparer.Ordinal);

    /// <summary>
    /// 由 <see cref="ICBindingGeneratorOptions.TrimPrefixes"/> 推导出的「去掉下划线与大小写」形式，便于宽松匹配。
    /// </summary>
    private readonly string[] _trimPrefixes = [.. options.TrimPrefixes
        .Where(prefix => prefix.Length is not 0)
        .Select(TrimPrefixKey)
        .Where(prefix => prefix.Length is not 0)
        .Distinct(StringComparer.Ordinal)];

    /// <summary>
    /// 计算外部库类型名时使用的前缀集合；<see cref="ICBindingGeneratorOptions.ExternalTrimPrefixes"/> 为空时沿用本趟的。
    /// </summary>
    /// <remarks>
    /// 两趟的前缀通常不同（libobs 趟剥 <c>Obs</c>、前端趟剥 <c>ObsFrontend</c>），而外部库的类型必须沿用
    /// <b>另一趟</b>的名字，所以这里单独维护一份，不能复用 <see cref="_trimPrefixes"/>。
    /// </remarks>
    private readonly string[] _externalTrimPrefixes = [.. (options.ExternalTrimPrefixes.Count is 0
            ? options.TrimPrefixes
            : options.ExternalTrimPrefixes)
        .Where(prefix => prefix.Length is not 0)
        .Select(TrimPrefixKey)
        .Where(prefix => prefix.Length is not 0)
        .Distinct(StringComparer.Ordinal)];

    /// <summary>
    /// 外部库里已由另一趟生成、本趟只引用的类型：原生声明游标哈希 → 托管类型名。
    /// </summary>
    private readonly Dictionary<uint, string> _externalTypes = [];

    private readonly Dictionary<uint, TypeState> _typeStates = [];
    private readonly Dictionary<uint, HostKind> _hostKinds = [];
    private readonly Dictionary<uint, string> _nativeSpellings = [];
    private readonly Dictionary<string, string> _typeSources = [with(StringComparer.Ordinal)];
    /// <summary>
    /// 句柄的 create 函数：同一个句柄可以有多个重载构造函数（cpp/qt 的 type_new__overload__*），
    /// 因此按句柄登记一组名字，不能只留第一个。
    /// </summary>
    private readonly Dictionary<uint, HashSet<string>> _createFunctions = [];
    private readonly Dictionary<uint, string> _releaseFunctions = [];
    private readonly Dictionary<uint, HostInfo> _handleHosts = [];
    private readonly List<HostInfo> _hosts = [];
    private readonly Dictionary<(HostInfo Host, string Candidate, bool IsInstance), List<PropertyDraft>> _propertyLookup = [];
    private readonly List<PropertyDraft> _propertyDrafts = [];
    private readonly HashSet<string> _usedTypeNames = [with(StringComparer.OrdinalIgnoreCase)];
    private readonly HashSet<string> _functionNames = [with(StringComparer.Ordinal)];
    private readonly HashSet<(string Host, string Name)> _usedMemberNames = [];

    /// <summary>
    /// 已分配的方法成员名及其参数类型签名：同名不同签名是合法的 C# 重载，完全相同时才需要消歧。
    /// </summary>
    private readonly Dictionary<(string Host, string Name), List<string>> _methodSignatures = [];

    /// <summary>
    /// 已分配的构造函数签名：同一类型的构造函数不能有两个相同签名，撞车时要退回静态方法。
    /// </summary>
    private readonly Dictionary<string, List<string>> _constructorSignatures = [with(StringComparer.Ordinal)];

    /// <summary>
    /// 逻辑成员名 → 实际消歧后的名字：同一逻辑名的所有重载共用一个落选名，
    /// 否则会排出 X_、X__、X___ 这种越叠越多的下划线。
    /// </summary>
    private readonly Dictionary<(string Host, string Candidate), string> _methodNameOverrides = [];

    /// <summary>
    /// 因与基类成员（<see cref="object"/> 与 <see cref="System.Runtime.InteropServices.SafeHandle"/>）重名
    /// 而追加了下划线后缀的成员，键为宿主类型名与最终成员名。
    /// </summary>
    private readonly HashSet<(string Host, string Name)> _renamedBaseMembers = [];
    private readonly List<FunctionInfo> _functions = [];

    /// <summary>
    /// 被 <see cref="ICBindingGeneratorOptions.ExcludeSymbols"/> 跳过、由调用方手写维护的函数数。
    /// 不计入「无法映射」的跳过统计。
    /// </summary>
    private int _excludedFunctionCount;
    private readonly Dictionary<string, string> _libraryBySymbol = [with(StringComparer.Ordinal)];
    private readonly List<ConstantInfo> _constants = [];
    private readonly HashSet<string> _constantNames = [with(StringComparer.Ordinal)];

    private HostInfo? _nativeMethodsHost;
    private CSharpWrapGenerator? _wrap;
    private string? _currentFunction;
    private int _anonymousCounter;

    private readonly Dictionary<string, string> _handleBaseByNativeName = [with(StringComparer.Ordinal)];
    private readonly Dictionary<string, CXCursor> _handleCursorByNativeName = [with(StringComparer.Ordinal)];
    private readonly HashSet<uint> _resolvingHandleBases = [];

    private unsafe void CollectHandleBases(CXTranslationUnit translationUnit)
    {
        var handle = GCHandle.Alloc((Action<CXCursor>)(cursor =>
        {
            if (cursor.kind is not CXCursorKind.CXCursor_TypedefDecl)
                return;

            string name = cursor.Spelling.ToString();
            if (name.Length is 0)
                return;

            var underlying = Unwrap(cursor.TypedefDeclUnderlyingType);
            if (underlying.kind is CXTypeKind.CXType_Record && !underlying.Declaration.IsNull)
                _handleCursorByNativeName.TryAdd(name, underlying.Declaration);

            var attrHandle = GCHandle.Alloc((Action<CXCursor>)(child =>
            {
                if (child.kind is not CXCursorKind.CXCursor_AnnotateAttr)
                    return;

                string text = child.Spelling.ToString();
                const string prefix = "cpp_shim_base:";
                if (text.StartsWith(prefix, StringComparison.Ordinal))
                    _handleBaseByNativeName[name] = text[prefix.Length..];
            }));
            try
            {
                cursor.VisitChildren(&TypedefAttrVisitor, new CXClientData((nint)attrHandle));
            }
            finally
            {
                attrHandle.Free();
            }
        }));
        try
        {
            translationUnit.Cursor.VisitChildren(&TypedefVisitor, new CXClientData((nint)handle));
        }
        finally
        {
            handle.Free();
        }
    }

    private string? ResolveHandleBaseType(CXCursor declaration, uint key)
    {
        string nativeName = NativeTypeName(declaration);
        if (!_handleBaseByNativeName.TryGetValue(nativeName, out string? baseNativeName))
            return null;

        if (!_handleCursorByNativeName.TryGetValue(baseNativeName, out var baseDecl))
            return null;

        if (!baseDecl.Definition.IsNull)
            return null;

        if (!_resolvingHandleBases.Add(key))
            return null;

        try
        {
            return EnsureRecordName(baseDecl);
        }
        finally
        {
            _resolvingHandleBases.Remove(key);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(global::System.Runtime.CompilerServices.CallConvCdecl)])]
    private static unsafe CXChildVisitResult TypedefVisitor(CXCursor cursor, CXCursor parent, void* clientData)
    {
        if (cursor.kind is CXCursorKind.CXCursor_TypedefDecl)
        {
            var handle = GCHandle.FromIntPtr((nint)clientData);
            if (handle.Target is Action<CXCursor> callback)
                callback(cursor);
        }

        return CXChildVisitResult.CXChildVisit_Continue;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(global::System.Runtime.CompilerServices.CallConvCdecl)])]
    private static unsafe CXChildVisitResult TypedefAttrVisitor(CXCursor cursor, CXCursor parent, void* clientData)
    {
        if (cursor.kind is CXCursorKind.CXCursor_AnnotateAttr)
        {
            var handle = GCHandle.FromIntPtr((nint)clientData);
            if (handle.Target is Action<CXCursor> callback)
                callback(cursor);
        }

        return CXChildVisitResult.CXChildVisit_Continue;
    }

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
        CollectHandleBases(translationUnit);

        List<CXCursor> functions = [.. CollectFunctions(translationUnit, true)
            .Where(function => _functionNames.Add(function.Spelling.ToString()))];

        ScanHandleFunctions(functions);

        // 扩展点先于类型处理：Qt 流程在这里识别信号连接导出，它们返回的句柄类型必须在此之前登记，
        // 否则返回值会按「未定义记录」落到另一套命名
        DiscoverExtensions(functions);

        ProcessTypes(CollectTypes(functions));
        BuildHosts();
        AnalyzeFunctions(functions);
        AnalyzeConstants(CollectConstants(translationUnit));
        WriteOutputs(functions.Count);
    }

    /// <summary>
    /// 子类扩展点：在类型处理之前识别本流程特有的导出形态。
    /// </summary>
    /// <remarks>
    /// 必须在 <see cref="ProcessTypes"/> 之前完成：这类导出返回的不透明记录（例如 Qt 的信号连接句柄）
    /// 只出现在函数签名里，需要先登记成句柄宿主，返回值才映射成托管句柄类型。
    /// 返回 <c>SafeHandle</c> 的导入声明由 .NET 内置的 <c>SafeHandleMarshaller&lt;T&gt;.ManagedToUnmanagedOut</c>
    /// 处理，该语义只能从返回类型的映射里拿到，因此登记时机不能延后。
    /// 基类不做任何识别。
    /// </remarks>
    private protected virtual void DiscoverExtensions(IEnumerable<CXCursor> functions)
    {
    }

    /// <summary>
    /// 子类扩展点：把某个函数生成为本流程特有的托管成员；返回 <c>null</c> 表示按通用规则处理。
    /// </summary>
    /// <remarks>
    /// 调用时 <see cref="FunctionInfo.IsHandleAssociate"/> 已经分流完毕，因此这里只处理业务函数。
    /// 返回非空字符串时由基类直接写入宿主；实现方自己调用
    /// <see cref="AllocateExtensionMemberName"/> 分配成员名。
    /// </remarks>
    private protected virtual string? EmitExtensionMember(FunctionInfo info) => null;

    /// <summary>
    /// 子类扩展点：登记过的「包装类型」（只由函数签名引入的不透明记录）的指针如何映射。
    /// </summary>
    /// <remarks>
    /// 这类记录不在头文件里以 <c>T*</c> 对象指针的形式出现，没有可查的声明，因此无法按语法位置推导；
    /// 识别它们的子类同时决定映射：参数位置用可空托管类型，返回值位置用普通托管类型。
    /// 返回 <c>null</c> 表示不是包装类型，按通用规则继续映射。
    /// </remarks>
    private protected virtual MappedType? TryMapWrapper(CXCursor declaration, TypeUsage usage, string spelling)
    {
        if (!IsWrapperType(declaration))
            return null;

        return MapWrapperType(EnsureRecordName(declaration), usage, spelling);
    }

    /// <summary>
    /// 子类扩展点：登记一个「包装类型」（只由函数签名引入的不透明记录），返回它的托管句柄类型名。
    /// </summary>
    private protected string RegisterWrapperType(
        CXCursor declaration,
        string conflictSuffix,
        Func<string, string, string> emitSkeleton,
        out string nativeName)
    {
        uint key = KeyOf(declaration);
        nativeName = NativeTypeName(declaration);

        if (_typeStates.TryGetValue(key, out var existing))
        {
            if (existing.Error is { } error)
                throw new NotSupportedException(error);

            return existing.Name;
        }

        string handleName = AllocateTypeName(nativeName, conflictSuffix);
        _typeStates[key] = new TypeState(handleName);
        _hostKinds[key] = HostKind.Handle;
        _nativeSpellings[key] = nativeName;

        // SafeHandle 骨架成员（含 IsInvalid）与基类成员都属于该宿主，先行登记
        foreach (string member in SafeHandleMemberNames)
            _usedMemberNames.Add((handleName, member));

        // 骨架由子类按自己的语义写出（例如 Qt 的连接句柄要保管回调上下文）；注释按原生拼写
        _typeSources[handleName] = emitSkeleton(handleName, nativeName);
        return handleName;
    }

    /// <summary>
    /// 子类扩展点：把 Native 类型映射为托管类型（用于回调形参等「只接受 blittable」的位置）。
    /// </summary>
    private protected MappedType MapExtensionType(CXType type, TypeUsage usage)
        => MapType(type, usage);

    /// <summary>
    /// 把已登记的包装类型的指针映射为托管类型。
    /// </summary>
    /// <remarks>
    /// 参数位置用可空托管类型（<c>Xxx?</c>），返回值位置用普通托管类型（<c>Xxx</c>）；
    /// 其余语法位置只能是 blittable 表示。返回 <c>SafeHandle</c> 的导入声明由 .NET 内置的
    /// <c>SafeHandleMarshaller&lt;T&gt;.ManagedToUnmanagedOut</c> 处理，该 marshaller 按 <c>SafeHandle</c>
    /// 基类声明，因此导入签名必须写基类型才能被源生成器匹配（否则 SYSLIB1051）。
    /// </remarks>
    private protected static MappedType MapWrapperType(string handleName, TypeUsage usage, string spelling)
    {
        if (usage is TypeUsage.Field or TypeUsage.Nested)
            return new("nint", [], spelling);

        if (usage is TypeUsage.Return)
            return new(handleName, [], spelling);

        // SafeHandle 及其派生类都不允许为 null：空值由各句柄类型的 Null 静态实例表达，
        // 因此包装 API 与导入声明都用具体类型 / 基类本身，不带 ?
        return new(
            handleName,
            [],
            spelling,
            handleName);
    }

    /// <summary>
    /// 登记过的包装类型能否被映射：句柄宿主（由 <see cref="RegisterWrapperType"/> 登记）即是。
    /// </summary>
    /// <remarks>
    /// 不登记的不透明记录交由 <see cref="MapPointer"/> 的通用规则处理（通常会落到 <c>nint</c>）。
    /// </remarks>
    private protected virtual bool IsWrapperType(CXCursor declaration)
    {
        uint key = KeyOf(declaration);
        return _hostKinds.GetValueOrDefault(key) is HostKind.Handle;
    }

    /// <summary>
    /// 子类扩展点：为扩展登记的宿主（包装类型）取创建/释放函数与导入声明（句柄的 <c>ReleaseHandle</c> 要调用它们）。
    /// </summary>
    private protected string? ReleaseFunctionOf(uint key)
        => _releaseFunctions.GetValueOrDefault(key);

    /// <summary>
    /// 子类扩展点：包装类型的托管句柄类型名到原生拼写。
    /// </summary>
    private protected string NativeSpellingOf(uint key) => _nativeSpellings.GetValueOrDefault(key, "");

    /// <summary>
    /// 供子类解析不透明记录的指针（映射为 SafeHandle）时使用，同时返回该记录的登记名。
    /// </summary>
    /// <remarks>
    /// 未登记的未定义记录会在这里按「签名引入的句柄宿主」登记，与 <see cref="MapPointer"/> 的通用分支
    /// 保持一致，避免同一记录出现两套托管类型名。
    /// </remarks>
    private protected MappedType MapExtensionRecord(CXType type, TypeUsage usage)
        => MapType(type, usage);

    /// <summary>
    /// 子类扩展点：为扩展登记的宿主分配成员名（处理与 <c>SafeHandle</c> 成员重名等情形）。
    /// </summary>
    private protected string AllocateExtensionMemberName(HostInfo host, string candidate)
        => AllocateMemberName(host, candidate);

    /// <summary>
    /// 子类扩展点：连接句柄的导出形态（返回不透明记录、接收回调与用户数据），
    /// 需要基类在解析阶段放行「断开函数」这类不带类前缀的导出名时登记。
    /// </summary>
    /// <remarks>
    /// 只有 Qt 流程会设置它；基类据此把断开函数写进句柄类的导入声明。
    /// </remarks>
    private protected virtual string? ReleaseFunctionName => null;

    /// <summary>
    /// 子类扩展点：把某个函数生成为「接收回调、返回连接句柄」的托管成员；返回 <c>null</c> 表示不处理。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="EmitExtensionMember"/> 分开，是因为连接封装还需要在输出阶段为句柄类补导入声明。
    /// </remarks>
    private protected virtual string? EmitConnectionMember(FunctionInfo info) => null;

    /// <summary>
    /// 子类扩展点：在输出阶段为句柄类补写断开函数的导入声明。
    /// </summary>
    private protected virtual void WriteExtensionImports()
    {
    }


    /// <summary>
    /// 流式读取清单，建立「符号 → 库名」表。
    /// </summary>
    private void LoadLibraryManifest()
    {
        if (options.LibraryManifest is null || !options.LibraryManifest.Exists)
            return;

        foreach (string raw in File.ReadLines(options.LibraryManifest.FullName))
        {
            var trimmed = raw.AsSpan().Trim();
            if (trimmed.Length is 0
                || trimmed.StartsWith('#')
                || trimmed.StartsWith("//", StringComparison.Ordinal))
            {
                continue;
            }

            int separator = trimmed.LastIndexOf('\t');
            if (separator <= 0 || separator >= trimmed.Length - 1)
                separator = trimmed.IndexOf(' ');

            if (separator <= 0 || separator >= trimmed.Length - 1)
                continue;

            var library = trimmed[..separator].Trim();
            var symbol = trimmed[(separator + 1)..].Trim();
            if (library.Length is 0 || symbol.Length is 0)
                continue;

            _libraryBySymbol[symbol.ToString()] = library.ToString();
        }
    }

    /// <summary>
    /// 函数所属的原生库：优先用清单记录，缺失时回退到 <see cref="ICBindingGeneratorOptions.LibraryName"/>。
    /// </summary>
    private string LibraryOf(string symbol)
        => _libraryBySymbol.TryGetValue(symbol, out string? library) ? library : options.LibraryName;

    /// <summary>
    /// 阶段 1 前置：为所有签名中出现的类型分配名称并生成定义，字段类型在生成过程中递归补齐。
    /// </summary>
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
        using var writer = CreateWriter();
        writer.WriteLine("/// <summary>");
        writer.Write("/// 原生类型：<c>");
        writer.Write(XmlEscape((nativeName.Length is 0 ? name : nativeName) + "*"));
        writer.WriteLine(keepsCallbackContext
            ? "</c> 的不透明句柄；同时保管回调上下文，释放时一并断开原生连接。"
            : "</c> 的不透明句柄。");
        writer.WriteLine("/// </summary>");
        writer.Write("public unsafe partial class ");
        writer.Write(name);
        // 基类型优先使用 C++ 父类；否则回退到 --safe-handle-base-type 指定的基类
        writer.Write(" : " + (baseTypeName ?? options.SafeHandleBaseType));
        writer.WriteLine();
        writer.WriteLine("{");
        writer.WriteLine("    public override bool IsInvalid => handle is 0;");
        writer.WriteLine();
        // SafeHandle 及其派生类不能为 null：缺省 / 无值统一用 Null 这个共享实例表达
        writer.WriteLine("    /// <summary>");
        writer.WriteLine("    /// 表示「空句柄」的共享实例；句柄类型不可为 null，需要表达缺省值时用它。");
        writer.WriteLine("    /// </summary>");
        // 显式转成 nint：句柄还可能有一个吃枚举的 create 构造函数，字面量 0 在两个重载之间会有二义性（CS0121）
        string newModifier = baseTypeName is not null ? "new " : string.Empty;
        writer.WriteLine("    public static " + newModifier + name + " Null => field ??= new((nint)0, false);");
        writer.WriteLine();

        if (keepsCallbackContext)
        {
            writer.WriteLine("    internal GCHandle? Context { get; set; }");
            writer.WriteLine();
        }

        // 所有权是对外可见的语义：调用方可能只是借用原生对象（ownsHandle: false），
        // 也可能从裸指针接管所有权。两者都必须能表达，所以这个构造函数公开。
        writer.WriteLine("    /// <summary>");
        writer.WriteLine("    /// 用指定的原生指针构造句柄。");
        writer.WriteLine("    /// </summary>");
        writer.WriteLine("    /// <param name=\"handle\">原生对象指针；<c>0</c> 表示无效句柄。</param>");
        writer.WriteLine("    /// <param name=\"ownsHandle\">");
        writer.WriteLine("    /// 是否接管所有权。<c>true</c> 时释放句柄即释放并断开原生对象；");
        writer.WriteLine("    /// <c>false</c> 时句柄只借用原生对象，释放不产生原生副作用。");
        writer.WriteLine("    /// </param>");
        writer.Write("    public ");
        writer.Write(name);
        writer.WriteLine("(nint handle, bool ownsHandle) : base(handle, ownsHandle)");
        writer.WriteLine("    {");
        writer.WriteLine("    }");
        writer.WriteLine();

        // 必须有一个公开无参构造函数：SafeHandleMarshaller<T>.ManagedToUnmanagedOut 会先调用它、
        // 再 SetHandle(原生返回值)。因此它只能构造无效句柄，绝不能调用原生 create，
        // 否则每次返回值封送都会先多创建一个原生对象再被覆盖，造成泄漏。
        // 它同样不拥有任何原生对象（ownsHandle: false）：所有权由带参数的构造函数或静态工厂接管。
        writer.WriteLine("    /// <summary>");
        writer.WriteLine("    /// 构造一个无效句柄；原生对象需通过静态工厂或带参数的构造函数创建。");
        writer.WriteLine("    /// </summary>");
        writer.Write("    public ");
        writer.Write(name);
        writer.WriteLine("() : base(0, false)");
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

    private void AnalyzeFunctions(IEnumerable<CXCursor> functions)
    {
        foreach (var cursor in functions)
        {
            // 调用方接管的符号：不产出导入与封装，由手写代码自行维护。
            // 类型在 CollectTypes 阶段已经收集，因此这些签名里的结构体照常生成。
            if (options.ExcludeSymbols.Contains(cursor.Spelling.ToString()))
            {
                _excludedFunctionCount++;
                continue;
            }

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

                    // 构造函数不能像方法那样靠逻辑名区分重载：同一签名只能有一个。
                    // 撞上基类的 (nint, bool)/( ) 或更早的同签名 create 时，退回静态工厂式方法
                    if (!AddConstructorSignature(info.Host, ConstructorSignature(info)))
                    {
                        info.MemberName = AllocateMethodName(info.Host, info.ManagedName, info);
                        info.Host.Members.Add(CSharpWrapGenerator.EmitMethod(BuildWrapFunction(info)));
                        continue;
                    }

                    info.MemberName = info.Host.Name;
                    info.Host.Members.Add(BuildHandleConstructor(info));
                }

                continue;
            }

            // 扩展点：Qt 流程把信号连接导出生成为「接收 Action、返回连接句柄」的成员。
            // 必须放在属性/访问器分流之前：连接导出的首参是宿主、第二参是函数指针，
            // 按角色看会被判成 setter，从而把整条连接吞进属性配对里。
            if (EmitExtensionMember(info) is { } extension)
            {
                info.Host.Members.Add(extension);
                continue;
            }

            if (info.Role is FunctionRole.Method || info.PropertyName is null)
            {
                info.MemberName = AllocateMethodName(info.Host, info.ManagedName, info);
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
        var spanReturn = TryBuildSpanReturn(info);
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
        if (info.Parameters.Count is not 1 || !info.Return.Type.EndsWith('*'))
            return null;

        var lengthParameter = info.Parameters[0];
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
        => _renamedBaseMembers.Contains((host.Name, memberName))
            ? ["/// <summary>", "/// 因与基类成员重名而追加下划线，语义与同名原生成员一致。", "/// </summary>"]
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

        var shape = Unwrap(nativeType);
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
        var canonical = nativeType.CanonicalType;
        return canonical.kind is CXTypeKind.CXType_Pointer
            && IsSizeParameter(canonical.PointeeType);
    }

    /// <summary>
    /// 可作为 Span 元素来源的指针：指向 blittable 值类型，且不是 <c>void</c> 或函数指针。
    /// </summary>
    private static bool IsElementPointer(ParameterInfo parameter)
    {
        var canonical = parameter.NativeType.CanonicalType;
        if (canonical.kind is not CXTypeKind.CXType_Pointer)
            return false;

        if (!parameter.Mapped.Type.EndsWith('*'))
            return false;

        // 泛型类型实参只能是值类型：指针、函数原型、数组等元素类型不能折叠成 Span，
        // 否则 const char ** 会生成非法的 System.Span<byte*>
        var pointee = Unwrap(canonical.PointeeType);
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

        var pointerToLength = ArrayPairs(info.Parameters);
        HashSet<int> consumed = [.. pointerToLength.Values];
        for (int i = 0; i < info.Parameters.Count; i++)
        {
            if (consumed.Contains(i))
                continue;

            var parameter = info.Parameters[i];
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

        var pointerToLength = ArrayPairs(info.Parameters);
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
        var pointerToLength = ArrayPairs(info.Parameters);
        foreach ((int pointerIndex, int lengthIndex) in pointerToLength)
        {
            var pointer = info.Parameters[pointerIndex];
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
        foreach (var cursor in constants)
        {
            if (!_constantNames.Add(cursor.Spelling.ToString()))
                continue;

            try
            {
                // 匿名枚举项不产出常量：AnalyzeConstant 会把整个枚举合成成一个具名枚举类型并返回 null
                if (AnalyzeConstant(cursor) is not { } info)
                    continue;

                _constants.Add(info);
                info.Host.Constants.Add(EmitConstant(info));
            }
            catch (NotSupportedException ex)
            {
                Console.Error.WriteLine($"跳过常量 {cursor.Spelling}：{ex.Message}");
            }
        }
    }

    private ConstantInfo? AnalyzeConstant(CXCursor cursor)
    {
        string name = cursor.Spelling.ToString();
        if (name.Length is 0)
            throw new NotSupportedException("常量声明没有名称");

        if (cursor.kind is CXCursorKind.CXCursor_EnumConstantDecl)
        {
            var enumDecl = cursor.SemanticParent;
            if (enumDecl.IsAnonymous && enumDecl.TypedefNameForAnonDecl.IsNull)
            {
                // 匿名枚举整组合成一个具名枚举类型，枚举项本身就是它的成员，
                // 不再额外产出一份重复的 const 常量
                EnsureAnonymousEnumName(enumDecl);
                return null;
            }
        }

        var host = ResolveHost(name, out string remainder);
        string trimmed = TrimPrefix(name);
        string memberName = EscapeIdentifier((remainder.Length is 0 ? trimmed : remainder).Pascalize());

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
        var enumDecl = cursor.SemanticParent;
        if (enumDecl.IsAnonymous && enumDecl.TypedefNameForAnonDecl.IsNull)
        {
            // AnalyzeConstant 已把这些枚举项分流给匿名枚举的合成类型，这里只是兜底
            throw new NotSupportedException("匿名枚举项应通过匿名枚举的合成类型处理");
        }

        var underlying = enumDecl.EnumDecl_IntegerType;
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

        var value = maybeValue.Value;
        var shape = UnwrapStatic(cursor.Type);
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
        using var writer = CreateWriter();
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
        using var writer = CreateWriter();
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

        // 符号名里重载标记之后是参数类型后缀：宿主匹配、前缀剥离与属性名推导都只看逻辑名。
        // 原生全名仍用于 EntryPoint、库名与注释，两者不能混用
        string logicalName = LogicalNameOf(name);

        _currentFunction = name;
        try
        {
            var handleHost = ResolveHandleHost(name);
            HostInfo host;
            string remainder;
            bool isCreate = false;
            if (handleHost is null)
            {
                host = ResolveHost(logicalName, out remainder);
            }
            else
            {
                host = handleHost;
                remainder = logicalName;
                isCreate = _createFunctions.TryGetValue(handleHost.Key, out var createNames) && createNames.Contains(name);
            }

            var function = cursor;
            FunctionInfo info = new(function, name, TrimPrefix(logicalName), host, remainder, handleHost is not null)
            {
                CallConv = function.Type.FunctionTypeCallingConv switch
                {
                    CXCallingConv.CXCallingConv_X86StdCall => "CallConvStdcall",
                    CXCallingConv.CXCallingConv_X86FastCall => "CallConvFastcall",
                    CXCallingConv.CXCallingConv_X86ThisCall => "CallConvThiscall",
                    _ => "CallConvCdecl",
                },
                IsVariadic = IsVariadic(function.Type),
                IsCreateAssociate = isCreate,
            };

            var returnType = MapType(function.ResultType, TypeUsage.Return);
            (string returnComment, string[] returnAttributes) = DescribeNativeType(returnType, function.ResultType);
            info.Return = returnType;
            info.ReturnComment = returnComment;
            info.ReturnAttributes = returnAttributes;
            // 句柄的 create/release 关联函数没有 self：构造函数的首参很可能就是同类型的指针
            //（QObject(QObject *parent)），按 self 处理会把形参吃掉，导入与调用两边对不上
            info.SelfIndex = handleHost is null ? FindSelfIndex(function, host) : -1;

            if (info.SelfIndex >= 0)
            {
                var self = function.GetArgument((uint)info.SelfIndex);
                // 结构体 self 需要原生指针（fixed 取地址），句柄 self 使用 SafeHandle 封送
                var selfUsage = host.Kind is HostKind.Struct ? TypeUsage.Nested : TypeUsage.Parameter;
                var selfMapped = MapType(self.Type, selfUsage);
                string selfName = self.Spelling.ToString() is { Length: > 0 } spelling ? EscapeIdentifier(spelling) : "self";
                info.Self = new(selfName, selfMapped, "", [.. selfMapped.Attributes], self.Type);
            }

            for (int i = 0; i < function.NumArguments; i++)
            {
                if (i == info.SelfIndex)
                    continue;

                var argument = function.GetArgument((uint)i);
                string argumentName = argument.Spelling.ToString() is { Length: > 0 } spelling
                    ? EscapeIdentifier(spelling)
                    : $"arg{i}";
                var mapped = MapType(argument.Type, TypeUsage.Parameter);
                (string comment, string[] attributes) = DescribeNativeType(mapped, argument.Type);
                info.Parameters.Add(new ParameterInfo(argumentName, mapped, comment, attributes, argument.Type));
            }

            info.Role = DetermineRole(info);
            info.PropertyName = info.Role is FunctionRole.Method
                ? null
                : TryGetPropertyName(host, remainder, info.TrimmedName, info.Role);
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
        foreach ((uint key, var creates) in _createFunctions)
        {
            if (creates.Contains(functionName))
                return _handleHosts.GetValueOrDefault(key);
        }

        foreach ((uint key, string release) in _releaseFunctions)
        {
            if (release == functionName)
                return _handleHosts.GetValueOrDefault(key);
        }

        return null;
    }

    private static int FindSelfIndex(CXCursor cursor, HostInfo host)
    {
        if (host.Kind is not (HostKind.Struct or HostKind.Handle) || cursor.NumArguments is 0)
            return -1;

        var canonical = cursor.GetArgument(0).Type.CanonicalType;
        if (canonical.kind is not CXTypeKind.CXType_Pointer)
            return -1;

        var pointee = canonical.PointeeType.CanonicalType;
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
    /// 属性名：去掉宿主类型前缀后按 Pascalize 处理，再按角色剥离 <c>Set</c>/<c>Get</c> 修饰词；
    /// 结果不是合法标识符时放弃映射。
    /// </summary>
    private static string? TryGetPropertyName(HostInfo host, string remainder, string trimmedName, FunctionRole role)
    {
        // 宿主匹配用的是原生拼写（前缀此时还在），这里改用剥过前缀的名字：
        // 没有宿主时整名就是成员名，有宿主时余下部分才是
        string name = host.Kind is HostKind.NativeMethods ? trimmedName : remainder;
        int overloadIndex = name.IndexOf("__overload__", StringComparison.Ordinal);
        if (overloadIndex >= 0)
            name = name[..overloadIndex];

        if (name.Length is 0)
            return null;

        string pascalized = name.Pascalize();
        // 先 Pascalize 再按角色剥离 Get / Set 前缀，保留 Has / Is 等语义前缀
        pascalized = role switch
        {
            FunctionRole.Setter => TryStripPrefix(pascalized, "Set"),
            FunctionRole.Getter => TryStripPrefix(pascalized, "Get"),
            _ => pascalized,
        };

        if (pascalized.Length is 0)
            return null;

        return IsIdentifier(pascalized) ? pascalized : null;
    }

    /// <summary>
    /// 仅当前缀后紧跟大写字母时剥离，避免误伤 Setup / Setting 等普通单词。
    /// </summary>
    private static string TryStripPrefix(string value, string prefix)
    {
        if (value.Length > prefix.Length
            && value.StartsWith(prefix, StringComparison.Ordinal)
            && char.IsUpper(value[prefix.Length]))
        {
            return value[prefix.Length..];
        }

        return value;
    }

    private static string ManagedMemberName(FunctionInfo info)
    {
        string source = info.Host.Kind is HostKind.NativeMethods || info.Remainder.Length is 0
            ? info.TrimmedName
            : info.Remainder;
        return source.Pascalize();
    }

    /// <summary>
    /// 原生符号的逻辑成员名：截掉重载标记之后的部分（cpp_shim_X_f__overload__i → cpp_shim_X_f）。
    /// </summary>
    /// <remarks>
    /// 标记由 cpp/qt shim 写在参数类型后缀前面；C 头文件里没有这个标记，名字原样返回。
    /// </remarks>
    private static string LogicalNameOf(string nativeName)
    {
        int index = nativeName.IndexOf(Cpp.CppShimGenerator.OverloadMarker, StringComparison.Ordinal);
        return index < 0 ? nativeName : nativeName[..index];
    }

    /// <summary>
    /// 方法成员名：同名但参数类型不同视为 C# 重载、保留同名；签名完全相同才按旧规则追加下划线。
    /// </summary>
    private string AllocateMethodName(HostInfo host, string candidate, FunctionInfo info)
    {
        // 同一逻辑名的所有重载共用一个落选名
        string name = _methodNameOverrides.TryGetValue((host.Name, candidate), out string? overridden)
            ? overridden
            : EscapeIdentifier(candidate);
        (string Host, string Name) key = (host.Name, name);
        string signature = OverloadSignature(info);
        bool renamed = IsReservedBaseMember(host, name);

        // 与基类成员同名的业务成员即便尚未被占用也必须避让，否则会隐藏 object / SafeHandle 的成员
        if (!renamed && _usedMemberNames.Add(key))
        {
            _methodSignatures[key] = [signature];
            return name;
        }

        // 名字已被占用：只有「同样是方法且签名不同」才能当重载
        if (_methodSignatures.TryGetValue(key, out var signatures) && !signatures.Contains(signature))
        {
            signatures.Add(signature);
            return name;
        }

        // 同名同签名，或与属性/工厂/基类成员撞名：追加下划线消歧
        do
        {
            name += "_";
            key = (host.Name, name);
        }
        while (!_usedMemberNames.Add(key));

        // 记下落选名：下一次同名重载直接复用，不要再叠一层下划线
        _methodNameOverrides.TryAdd((host.Name, candidate), name);

        if (renamed)
            _renamedBaseMembers.Add((host.Name, name));

        return name;
    }

    /// <summary>
    /// 重载签名：只看托管侧形参类型。返回类型不参与重载，实例/静态也不参与——
    /// 同名的实例方法与静态方法在 C# 里同样冲突，必须当作同一签名。
    /// </summary>
    private static string OverloadSignature(FunctionInfo info)
        => string.Join(", ", BuildWrapParameters(info).Select(parameter => NormalizeTypeText(parameter.Type)));

    /// <summary>
    /// 重载比较用的类型文本归一化。
    /// </summary>
    /// <remarks>
    /// 同一个托管类型可能来自两条映射路径：<c>char</c> 走 <c>--map-type</c> 得到
    /// <c>global::System.Byte</c>，<c>quint8</c> 按宽度落到 <c>byte</c>。文本不同但类型相同，
    /// 不归一化就会把两条签名判成不同重载，生成 CS0111。
    /// </remarks>
    private static string NormalizeTypeText(string type)
    {
        foreach ((string longForm, string alias) in PrimitiveAliases)
            type = type.Replace(longForm, alias, StringComparison.Ordinal);

        return type;
    }

    /// <summary>
    /// 登记构造函数签名，返回是否成功（同签名已存在时返回 false，表示不能用构造函数形态）。
    /// </summary>
    /// <remarks>
    /// 基类句柄类型自带 <c>Xxx(nint handle, bool ownsHandle)</c> 与 <c>Xxx()</c> 两个公开构造函数，
    /// 它们占用的签名要先占位，避免 create 生成出同名同签名的构造函数（CS0111）。
    /// </remarks>
    private bool AddConstructorSignature(HostInfo host, string signature)
    {
        if (!_constructorSignatures.TryGetValue(host.Name, out var signatures))
            _constructorSignatures[host.Name] = signatures = ["nint, bool", ""];

        if (signatures.Contains(signature))
            return false;

        signatures.Add(signature);
        return true;
    }

    /// <summary>
    /// 构造函数的签名：形参类型 + 尾部必然存在的 <c>bool ownsHandle</c>。
    /// </summary>
    private static string ConstructorSignature(FunctionInfo info)
        => string.Join(", ", info.Parameters.Select(parameter => NormalizeTypeText(parameter.Mapped.Type))) + ", bool";

    private static readonly (string LongForm, string Alias)[] PrimitiveAliases =
    [
        ("global::System.Byte", "byte"),
        ("global::System.SByte", "sbyte"),
        ("global::System.Int16", "short"),
        ("global::System.UInt16", "ushort"),
        ("global::System.Int32", "int"),
        ("global::System.UInt32", "uint"),
        ("global::System.Int64", "long"),
        ("global::System.UInt64", "ulong"),
        ("global::System.Single", "float"),
        ("global::System.Double", "double"),
        ("global::System.Boolean", "bool"),
        ("global::System.Char", "char"),
        ("global::System.IntPtr", "nint"),
        ("global::System.UIntPtr", "nuint"),
        ("global::System.Object", "object"),
        ("global::System.String", "string"),
    ];

    private string AllocateMemberName(HostInfo host, string candidate)
    {
        string name = EscapeIdentifier(candidate);

        // 与基类成员重名时先让开，再按实际占用情况继续追加后缀
        bool baseClash = IsReservedBaseMember(host, candidate);
        if (baseClash)
            name += "_";

        while (!_usedMemberNames.Add((host.Name, name)))
            name += "_";

        if (baseClash)
            _renamedBaseMembers.Add((host.Name, name));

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

    /// <summary>
    /// <see cref="object"/> 的公共成员名。
    /// </summary>
    /// <remarks>
    /// 生成的成员若与这些名字相同会隐藏基类成员并触发 CS0108（例如原生 <c>xxx_get_type</c>
    /// 会生成 <c>GetType()</c>，与 <see cref="object.GetType"/> 撞名）。
    /// 它们与宿主是否继承 <c>SafeHandle</c> 无关，因此对全部宿主一视同仁地视为保留名。
    /// </remarks>
    private static readonly HashSet<string> ObjectMemberNames =
    [
        "GetType",
        "ToString",
        "Equals",
        "GetHashCode",
        "MemberwiseClone",
        "Finalize",
    ];

    /// <summary>
    /// 成员名是否与基类成员冲突：<see cref="ObjectMemberNames"/>，以及句柄宿主的
    /// <see cref="SafeHandleMemberNames"/>。
    /// </summary>
    private static bool IsReservedBaseMember(HostInfo host, string candidate)
        => ObjectMemberNames.Contains(candidate)
            || (host.Kind is HostKind.Handle && SafeHandleMemberNames.Contains(candidate));

    // ---- 属性配对 ----

    private void AddAccessor(FunctionInfo info)
    {
        (HostInfo Host, string Candidate, bool IsInstance) key = (info.Host, info.PropertyName!, info.IsInstance);
        if (!_propertyLookup.TryGetValue(key, out var drafts))
        {
            drafts = [];
            _propertyLookup.Add(key, drafts);
        }

        foreach (var existing in drafts)
        {
            if (!CanAttach(existing, info))
                continue;

            Attach(existing, info);
            return;
        }

        // 候选名：属性是否真的生成、是否被方法抢先占用，要等所有方法命名完（EmitProperties）再定
        PropertyDraft draft = new(info.Host, info.PropertyName!, info.IsInstance);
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
        foreach (var draft in _propertyDrafts
                     .OrderBy(draft => draft.Host.Name, StringComparer.Ordinal)
                     .ThenBy(draft => draft.Name, StringComparer.Ordinal))
        {
            // 只写属性没有意义：value 只进不出，调用方读不回状态，改回普通方法
            if (draft.Getter is null)
            {
                EmitAccessorAsMethod(draft.Setter!);
                continue;
            }

            // 与基类成员重名时不能生成属性，同样退化成方法（方法路径会追加下划线避让）
            if (IsReservedBaseMember(draft.Host, draft.Name))
            {
                EmitAccessorAsMethod(draft.Getter);
                if (draft.Setter is { } reservedSetter)
                    EmitAccessorAsMethod(reservedSetter);

                continue;
            }

            // 方法已经占用了这个名字（方法可以重载、属性不行）：属性退化成方法，
            // 这样 count() 与 count(QChar, int) 之类才能并进同一个重载集合
            if (!_usedMemberNames.Add((draft.Host.Name, draft.Name)))
            {
                EmitAccessorAsMethod(draft.Getter);
                if (draft.Setter is { } setter)
                    EmitAccessorAsMethod(setter);

                continue;
            }

            draft.Host.Members.Add(CSharpWrapGenerator.EmitProperty(BuildWrapProperty(draft)));
        }
    }

    /// <summary>
    /// 把属性草稿转换为封装生成器的输入；访问器复用方法封装逻辑，保持与普通方法一致的 Span 处理。
    /// </summary>
    /// <summary>
    /// 把访问器降级成普通方法（属性合并失败或只写属性时走这里）。
    /// </summary>
    private void EmitAccessorAsMethod(FunctionInfo info)
    {
        info.MemberName = AllocateMethodName(info.Host, info.ManagedName, info);
        info.Host.Members.Add(CSharpWrapGenerator.EmitMethod(BuildWrapFunction(info)));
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
            IsStatic = !draft.IsInstance,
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

        using var writer = CreateWriter();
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
    /// 把带参数的 <c>create</c> 函数生成为托管构造函数重载；所有权默认由构造函数接管。
    /// </summary>
    private static string BuildHandleConstructor(FunctionInfo info)
    {
        using var writer = CreateWriter();
        writer.WriteLine("/// <summary>");
        writer.WriteLine($"/// 调用原生 <c>{XmlEscape(info.NativeName)}</c> 创建一个新句柄。");
        writer.WriteLine("/// </summary>");
        // 每个形参都要有 <param>：只标注 ownsHandle 会触发 CS1573（其余参数缺少标记）
        foreach (var parameter in info.Parameters)
        {
            string docName = parameter.Name.StartsWith('@') ? parameter.Name[1..] : parameter.Name;
            writer.WriteLine($"/// <param name=\"{docName}\">原生参数：<c>{XmlEscape(parameter.NativeType.Spelling.ToString())}</c>。</param>");
        }

        writer.WriteLine("/// <param name=\"ownsHandle\">是否接管所有权，默认 <c>true</c>；<c>false</c> 时释放句柄不产生原生副作用。</param>");
        writer.Write("public ");
        writer.Write(info.Host.Name);
        writer.Write('(');

        List<string> parameters = [];
        foreach (var parameter in info.Parameters)
            parameters.Add($"{parameter.Mapped.Type} {parameter.Name}");

        // 所有权语义是对外可见的选择：默认接管（与无参 create 生成的 Create() 一致），
        // 只想借用原生对象的调用方传 false
        parameters.Add("bool ownsHandle = true");
        writer.Write(string.Join(", ", parameters));
        writer.WriteLine(") : base(0, ownsHandle)");
        writer.WriteLine("{");
        // 直接拿 create 返回的原始指针：不走 SafeHandle 封送，省掉一个随即被弃用的托管实例。
        // 基类构造的是无效句柄（handle 为 0），所有权语义已经按 ownsHandle 设好，
        // 因此这里必须把指针显式接管过来，否则这个实例永远不会释放原生对象
        writer.Write("    SetHandle(unsafe_");
        writer.Write(info.ImportName);
        writer.Write('(');
        writer.Write(string.Join(", ", info.Parameters.Select(parameter => parameter.Name)));
        writer.WriteLine("));");
        writer.Write("}");
        return writer.ToString();
    }

    private void EmitImport(FunctionInfo info)
    {
        // 导入方法沿用原生函数名，便于在托管封装中直接对照原生原型
        info.ImportName = EscapeIdentifier(info.NativeName);



        using var source = CreateWriter();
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

        // 会被生成为构造函数的 create 再多产出返回原始指针的版本：走 SafeHandle 封送时 marshaller
        // 会先构造一个托管句柄实例，构造函数里只是取出它的原生指针随即弃用——每构造一个对象
        // 就多一个待回收对象。同名构造函数签名撞车、这条 create 退化成静态方法时仍用上面那份，
        // 所以两个声明都留着（未使用的那个是 private，不产生运行时开销）
        if (IsConstructorBoundCreate(info))
            info.Host.Imports.Add(BuildRawPointerImport(info));
    }

    /// <summary>
    /// 该 create 函数是否会被生成为构造函数（即带参数的 create）。
    /// </summary>
    private static bool IsConstructorBoundCreate(FunctionInfo info)
        => info.IsHandleAssociate && info.IsCreateAssociate && info.Parameters.Count is not 0;

    /// <summary>
    /// 与 <see cref="EmitImport"/> 同一符号、返回原始指针（<c>nint</c>）的导入声明。
    /// </summary>
    /// <remarks>
    /// 名字加 <c>unsafe_</c> 前缀，且永远 <c>private</c>：它只给构造函数取原生指针用，
    /// 不跟随 <c>--native-method-accessibility</c>——把裸指针外露等于绕开 SafeHandle 的所有权与释放语义。
    /// 构造函数的 create 不再产出 SafeHandle 返回版本，免得那份声明变成死代码。
    /// </remarks>
    private string BuildRawPointerImport(FunctionInfo info)
    {
        using var source = CreateWriter();
        source.WriteLine("/// <summary>");
        source.Write("/// 原生声明（返回原始指针，不经过 SafeHandle 封送）：<c>");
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
        source.Write("private static partial nint unsafe_");
        source.Write(info.ImportName);
        source.Write('(');
        source.Write(string.Join(", ", ImportParameters(info)));
        source.Write(");");
        return source.ToString();
    }
    private static string[] ImportParameters(FunctionInfo info)
    {
        List<string> parts = [];
        // 句柄的释放函数只由 ReleaseHandle 调用，那里手里只有 handle 值：
        // 形参因此按原生指针（nint）声明，避免为已置无效的句柄再做一次 SafeHandle 封送
        bool rawPointerParameters = info.IsHandleAssociate && !info.IsCreateAssociate;

        if (info.Self is { } self)
        {
            parts.Add(rawPointerParameters
                ? self.Comment + "nint " + self.Name
                : FormatParameter(self));
        }

        foreach (var parameter in info.Parameters)
        {
            parts.Add(rawPointerParameters && parameter.NativeType.CanonicalType.kind is CXTypeKind.CXType_Pointer
                ? parameter.Comment + "nint " + parameter.Name
                : FormatParameter(parameter));
        }

        return [.. parts];
    }

    private static string FormatParameter(ParameterInfo parameter)
        => FormatParameter(parameter, includeAttributes: true, includeNativeComment: true);

    /// <summary>
    /// 生成参数文本；封送特性只属于阶段 2 的原生签名，托管封装签名不再重复携带。
    /// </summary>
    private static string FormatParameter(ParameterInfo parameter, bool includeAttributes, bool includeNativeComment)
    {
        using var writer = CreateWriter();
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

    // ---- 输出 ----

    private void WriteOutputs(int functionCount)
    {
        CleanOutputDirectory(options.TypeDefinitionOutput);
        CleanOutputDirectory(options.NativeMethodOutput);
        CleanOutputDirectory(options.ConstantOutput);
        _wrap!.CleanOutput();

        // 阶段 1：类型定义
        foreach ((string name, string source) in _typeSources.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            using var file = CreateFileWriter(options.TypeDefinitionOutput, name + ".g.d.cs");
            WriteHeader(file);
            WriteNormalizedLines(file, source.AsSpan());
            file.WriteLine();
        }

        // 阶段 2 写导入，阶段 3 交由 CSharpWrapGenerator 写托管封装，常量另起文件
        foreach (var host in EnumerateHosts())
        {
            WriteParts(options.NativeMethodOutput, host, ".g.n.", host.Imports);
            WriteConstantParts(host);

            if (host.Members.Count is 0)
                continue;

            // 文件级辅助声明仅写进宿主的首个文件（CS9054）
            List<string> appendages = [.. host.FileScopedDeclarations
                .Where(declaration => declaration.Value.Length is not 0)
                .OrderBy(declaration => declaration.Key, StringComparer.Ordinal)
                .Select(declaration => declaration.Value)];

            _wrap.WriteHostFiles(host.Name, WrapKindOf(host), host.Members, appendages);
        }

        WriteExtensionImports();

        if (options.Quiet)
            return;

        Console.WriteLine($"生成了 {_functions.Count} 个函数、{_typeSources.Count} 个类型的 C# 绑定。");
        int unmappable = functionCount - _excludedFunctionCount - _functions.Count;
        if (unmappable > 0)
            Console.Error.WriteLine($"跳过了 {unmappable} 个无法映射的函数。");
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
    private void WriteConstantParts(HostInfo host)
    {
        if (host.Constants.Count is 0)
            return;

        WriteParts(options.ConstantOutput, host, ".g.c.", host.Constants);
    }

    private IEnumerable<HostInfo> EnumerateHosts()
    {
        foreach (var host in _hosts.OrderBy(host => host.Name, StringComparer.Ordinal))
            yield return host;

        if (_nativeMethodsHost is not null)
            yield return _nativeMethodsHost;
    }

    private void WriteParts(
        DirectoryInfo directory,
        HostInfo host,
        string suffix,
        List<string> members)
    {
        if (members.Count is 0)
            return;

        int part = 0;
        for (int offset = 0; offset < members.Count; offset += options.MethodsPerFile)
        {
            part++;
            using var file = CreateFileWriter(directory, $"{host.Name}{suffix}{part}.cs");
            WriteHeader(file);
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
        }
    }

    private static void WriteIndented(TextWriter writer, ReadOnlySpan<char> source, int spaces)
    {
        string padding = new(' ', spaces);
        foreach (var line in source.EnumerateLines())
        {
            if (line.Length is not 0)
                writer.Write(padding);

            writer.WriteLine(line);
        }
    }

    private static void WriteNormalizedLines(TextWriter writer, ReadOnlySpan<char> source)
    {
        bool first = true;
        foreach (var line in source.EnumerateLines())
        {
            if (!first)
                writer.WriteLine();

            writer.Write(line);
            first = false;
        }
    }

    private static string PartialDeclaration(HostInfo host)
        => host.Kind switch
        {
            HostKind.Struct => $"public unsafe partial struct {host.Name}",
            HostKind.NativeMethods => $"public static unsafe partial class {host.Name}",
            _ => $"public unsafe partial class {host.Name}",
        };

    private void WriteHeader(TextWriter writer)
    {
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
    }

    private static void CleanOutputDirectory(DirectoryInfo directory)
    {
        Directory.CreateDirectory(directory.FullName);
        foreach (var file in directory.EnumerateFiles("*.cs", SearchOption.TopDirectoryOnly))
        {
            if (file.Name.Contains(".g.", StringComparison.Ordinal))
                file.Delete();
        }
    }

    /// <summary>
    /// 创建 UTF-8 无 BOM、换行固定为 CRLF 的文件写入器。
    /// </summary>
    private static StreamWriter CreateFileWriter(DirectoryInfo directory, string fileName)
    {
        FileStream stream = new(
            Path.Combine(directory.FullName, fileName),
            FileMode.Create,
            FileAccess.Write,
            FileShare.Read);

        return new(stream, Utf8NoBom) { NewLine = "\r\n" };
    }

    private protected static StringWriter CreateWriter() => new() { NewLine = "\r\n" };

    private static string Escape(string value)
        => value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal);

    private protected static string XmlEscape(string value)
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
    internal readonly record struct MappedType(string Type, string[] Attributes, string NativeSpelling, string? ImportType = null);

    /// <summary>
    /// 导入方法参数：托管名、映射结果、原生类型标注与原生类型本身。
    /// </summary>
    internal sealed record ParameterInfo(string Name, MappedType Mapped, string Comment, string[] Attributes, CXType NativeType);

    /// <summary>
    /// 宿主类型形态，决定阶段 1 与阶段 3 使用的声明关键字。
    /// </summary>
    internal enum HostKind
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
    internal sealed class HostInfo(string name, uint key, HostKind kind, string nativeSpelling)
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
    internal sealed record ConstantInfo(HostInfo Host, string NativeName, string MemberName, string ManagedType, string Literal);

    /// <summary>
    /// 生成成员的角色：属性访问器或普通方法。
    /// </summary>
    internal enum FunctionRole
    {
        Method,
        Getter,
        Setter,
    }

    /// <summary>
    /// 一个已分析的导出函数；阶段 2 与阶段 3 复用同一份映射结果，避免两次映射不一致。
    /// </summary>
    internal sealed class FunctionInfo(
        CXCursor cursor,
        string nativeName,
        string trimmedName,
        HostInfo host,
        string remainder,
        bool isHandleAssociate)
    {
        public CXCursor Cursor { get; } = cursor;

        /// <summary>
        /// 原生符号名：<c>EntryPoint</c>、库名与注释都按它写，永远不受前缀剥离影响。
        /// </summary>
        public string NativeName { get; } = nativeName;

        /// <remarks>
        /// 剥掉 <see cref="ICBindingGeneratorOptions.TrimPrefixes"/> 后的名字，只用于派生托管成员名。
        /// </remarks>
        public string TrimmedName { get; } = trimmedName;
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
    internal sealed class PropertyDraft(HostInfo host, string name, bool isInstance)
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
    internal sealed class TypeState(string name)
    {
        public string Name { get; } = name;

        public string? Error { get; set; }
    }

    /// <summary>
    /// 由函数签名引入的不透明记录（包装类型）与其托管句柄类型的对应关系。
    /// </summary>
    internal sealed record WrapperType(string NativeName, string HandleName);

    /// <summary>
    /// 类型出现的位置，决定字符串、句柄等类型能否使用托管封送。
    /// </summary>
    internal enum TypeUsage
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