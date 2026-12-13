using System.Runtime.InteropServices;
using System.Text;

using ClangSharp.Interop;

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
public partial class CBindingGenerator(ICBindingGeneratorOptions options) : ClangCollector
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
}
