using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

using ClangSharp.Interop;

namespace OBSharp.Interop.NativeBindGenerator.Cpp;

/// <summary>
/// 把 C++ 类型转成 extern "C" 导出层，使 <see cref="C.CBindingGenerator"/> 能按纯 C 声明生成绑定。
/// </summary>
/// <remarks>
/// 完整流程为 ClangCollector → 本生成器 → ClangCollector（重新解析 shim 头文件）
/// → <see cref="C.CBindingGenerator"/> → <see cref="Wrap.CSharpWrapGenerator"/>。
/// C++ 类和结构体在 C# 侧一律以 <c>struct</c> 呈现：构造映射为 <c>type_new</c>，
/// 析构映射为 <c>type_finalize</c>，成员函数映射为 <c>type_method</c>；带参数的成员在逻辑名后接 <c>__overload__</c>
/// 再拼参数类型后缀，C# 侧据此截出逻辑名并生成真正的重载。
/// 派生类（如 <c>QTShimGenerator</c>）通过覆盖 <see cref="SkipMember"/>、<see cref="ScalarCType"/>、
/// <see cref="BuildToCppExpression"/> 等钩子实现框架特化，而不必复制整套发现与输出逻辑。
/// </remarks>
public partial class CppShimGenerator(ICppShimGeneratorOptions options) : ClangCollector
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    protected ICppShimGeneratorOptions ShimOptions { get; } = options;

    protected List<ShimTypeInfo> Types { get; } = [];
    protected List<ShimFunctionInfo> Functions { get; } = [];
    protected Dictionary<uint, ShimTypeInfo> TypeByKey { get; } = [];
    protected HashSet<string> UsedSymbols { get; } = [with(StringComparer.Ordinal)];

    /// <summary>
    /// 源码文件行缓存：libclang 不暴露内联标志等语法信息，需要回读声明所在源码行判断。
    /// </summary>
    private readonly Dictionary<string, string[]> _sourceLines = [];

    /// <summary>
    /// 头文件里实际引用到的全部句柄类型名：已登记类型与临时换算类型都在此登记，按名字去重。
    /// </summary>
    protected HashSet<string> HandleDeclarations { get; } = [with(StringComparer.Ordinal)];
    protected List<string> WrittenFiles { get; } = [];

    /// <summary>
    /// 收集顶层声明；<c>extern "C"</c> 块内的声明按层级展开，与普通顶层声明同等看待。
    /// </summary>
    /// <remarks>
    /// 通过 <c>VisitChildren</c> 遍历：<see cref="CXCursor.NumChildren"/> 在跳过函数体解析的翻译单元里返回 -1，
    /// 不能用下标访问子节点。
    /// </remarks>
    public static List<CXCursor> CollectTopLevel(CXTranslationUnit unit)
    {
        DeclarationCollector collector = new();
        var handle = GCHandle.Alloc(collector);
        try
        {
            unsafe
            {
                unit.Cursor.VisitChildren(&TopLevelVisitor, new CXClientData((nint)handle));
            }
        }
        finally
        {
            handle.Free();
        }

        return collector.Results;
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static unsafe CXChildVisitResult TopLevelVisitor(CXCursor cursor, CXCursor parent, void* clientData)
    {
        if (GCHandle.FromIntPtr((nint)clientData).Target is not DeclarationCollector collector)
            return CXChildVisitResult.CXChildVisit_Break;

        // namespace 与 extern "C" 块都要下钻：真正的类型声明通常在命名空间里
        if (cursor.kind is CXCursorKind.CXCursor_LinkageSpec
            or CXCursorKind.CXCursor_Namespace
            or CXCursorKind.CXCursor_NamespaceAlias)
        {
            if (collector.Depth >= 8)
                return CXChildVisitResult.CXChildVisit_Continue;

            collector.Depth++;
            return CXChildVisitResult.CXChildVisit_Recurse;
        }

        collector.Results.Add(cursor);
        return CXChildVisitResult.CXChildVisit_Continue;
    }


    // ---- 类型发现 ----

    /// <summary>
    /// 收集可导出的记录类型：具名、完整定义、且不处于 private/protected 区。
    /// </summary>
    public virtual void DiscoverTypes(IEnumerable<CXCursor> declarations)
    {
        foreach (var declaration in declarations)
        {
            if (!IsRecordDeclaration(declaration))
                continue;

            AddType(declaration);
        }

        // 字段中出现的类型可能没有出现在顶层声明里（例如内联定义的嵌套结构）
        List<ShimTypeInfo> pending = [.. Types];
        foreach (var type in pending)
            EnsureFieldDependencies(type);

        Types.Sort((left, right) => string.CompareOrdinal(left.CppName, right.CppName));
    }

    private void AddType(CXCursor declaration)
    {
        if (declaration.IsAnonymous || declaration.Spelling.ToString().Length is 0)
            return;

        // 系统头/编译器内建头里的类型不是框架接口：把 `union wait`（sys/wait.h）、
        // `__tile1024i_str`（clang 内建头）当成可构造句柄会生成编译不过的 new/delete
        if (IsSystemHeaderType(declaration) || IsReservedTypeName(declaration))
            return;

        if (!IsAccessible(declaration))
            return;

        // 未实例化的类模板本身不是类型：既不能 `new`，也不能在 C++ 侧以裸名出现（C2955）。
        // 在登记阶段就剔除，避免它的 _new/_finalize/成员导出进入产物
        if (IsUninstantiatedTemplate(declaration))
            return;

        // 类型对调用方不可见时（private/protected 嵌套 struct/enum，或其模板实参不可见）不登记：
        // 否则会生成 `new QList<QInputMethodQueryEvent::QueryPair>(size)` 这类在 C++ 侧无法访问的名字
        if (!IsTypeVisible(declaration.Type))
            return;

        // 模板实例的实参必须能给出完整定义：只声明不定义的 *Private 类型作实参时，
        // 该实例的构造函数（`d->ref.ref()`）与析构（`delete d`）都会报「使用了未定义类型」
        // （C2027/C2338，QSharedDataPointer<QUrlQueryPrivate> 实测）。
        // 这类实例只是内部实现细节，任何按值/按指针使用它的成员都要求实参完整，不能作为可构造句柄导出
        if (HasIncompleteTemplateArgument(declaration.Type))
            return;

        uint key = KeyOf(declaration);
        if (TypeByKey.TryGetValue(key, out var existing))
        {
            if (existing.BaseHandleName is null && declaration.IsDefinition)
                existing.BaseHandleName = TryResolveBaseHandleName(declaration);

            return;
        }

        ShimTypeInfo type = new(
            key,
            declaration,
            RecordCppName(declaration.Type),
            ShimOptions.ExportPrefix + "_" + ToIdentifier(QualifiedName(declaration).Replace("::", "_", StringComparison.Ordinal)),
            CandidateHandleName(declaration),
            RecordKeyword(declaration.kind))
        {
            // 翻译单元存活期间判定并缓存，供输出阶段的自检使用
            IsUninstantiatedTemplate = IsUninstantiatedTemplate(declaration),
            // 类声明链上没有 Qt 导出宏的类型，成员只有声明没有定义时不能导出（链接必然失败）。
            // 先看到前置声明、后看到定义的顺序很常见，两处都要看
            IsExported = HasExportMacro(declaration) || IsDefinitionExported(declaration),
            BaseHandleName = TryResolveBaseHandleName(declaration),
        };

        TypeByKey.Add(key, type);
        Types.Add(type);
        HandleDeclarations.Add(type.HandleName);
    }

    private string? TryResolveBaseHandleName(CXCursor declaration)
    {
        var definition = declaration.Definition;
        if (definition.IsNull)
            definition = declaration;

        CXCursor baseDecl = default;
        VisitChildren(definition, cursor =>
        {
            if (cursor.kind is not CXCursorKind.CXCursor_CXXBaseSpecifier)
                return CXChildVisitResult.CXChildVisit_Continue;

            if (cursor.CXXAccessSpecifier is CX_CXXAccessSpecifier.CX_CXXPublic
                or CX_CXXAccessSpecifier.CX_CXXInvalidAccessSpecifier)
            {
                var baseType = Canonical(cursor.Type);
                if (baseType.kind is CXTypeKind.CXType_Record)
                    baseDecl = baseType.Declaration;
            }

            return CXChildVisitResult.CXChildVisit_Break;
        });

        if (baseDecl.IsNull || KeyOf(baseDecl) == KeyOf(declaration))
            return null;

        string? baseHandle = ResolveHandleName(baseDecl);
        if (baseHandle is not null)
            HandleDeclarations.Add(baseHandle);

        return baseHandle;
    }

    /// <summary>
    /// 类型（或它的模板实参）里是否含「只有前置声明」的记录类型。
    /// </summary>
    /// <remarks>
    /// 无完整定义的记录类型可以单独作为不透明句柄使用，但作为**模板实参**时，模板一旦实例化就
    /// 必然要求它完整（<c>QSharedDataPointer&lt;QUrlQueryPrivate&gt;</c> 的构造函数访问成员即 C2027）。
    /// 只检查模板实参、不检查类型本身：类型本身没有定义是合法的不透明句柄（OBS 的绑定就依赖这种形态）。
    /// </remarks>
    private static bool HasIncompleteTemplateArgument(CXType type)
    {
        var canonical = Canonical(type);
        int count = canonical.NumTemplateArguments;
        for (int i = 0; i < count; i++)
        {
            var argument = Canonical(canonical.GetTemplateArgument((uint)i).AsType);

            if (argument.kind is CXTypeKind.CXType_Record
                && argument.Declaration.Definition.IsNull)
            {
                return true;
            }

            if (HasIncompleteTemplateArgument(argument))
                return true;
        }

        return false;
    }

    /// <summary>
    /// 函数是否按值使用了**只有前置声明**的记录类型。
    /// </summary>
    /// <remarks>
    /// 不完整的记录类型可以合法地作为不透明句柄（指针）出现，但按值传参或返回都要复制对象，
    /// 此时只能报「无法从 X 转换为 X」（qnetworkinterface.h 只前置声明了 QDeadlineTimer，
    /// <c>QNetworkAddressEntry::setAddressLifetime</c> 实测 C2664）。
    /// 完整性取决于本 TU 包含了哪些头文件，因此只能在发现阶段按当前 TU 判定：
    /// 单模块生成的 TU 里缺定义就跳过，全模块生成时类型完整、导出照旧。
    /// </remarks>
    private static bool UsesIncompleteValueRecord(CXCursor declaration, ShimRole role)
    {
        if (role is not (ShimRole.New or ShimRole.Finalize)
            && IsIncompleteValueRecord(declaration.ResultType))
        {
            return true;
        }

        int count = declaration.NumArguments;
        for (int i = 0; i < count; i++)
        {
            if (IsIncompleteValueRecord(declaration.GetArgument((uint)i).Type))
                return true;
        }

        return false;
    }

    /// <summary>
    /// 类型是否就是「没有完整定义的记录类型」本身（指针/引用不算，它们只需要不透明句柄）。
    /// </summary>
    /// <remarks>
    /// 只靠 <c>Declaration.Definition.IsNull</c> 会误伤模板实例及其内嵌类型：
    /// libclang 对 <c>QHash&lt;QString, QVariant&gt;</c>、<c>QList&lt;QObject *&gt;::const_iterator</c>
    /// 既不给出定义也不给出大小（<c>clang_Type_getSizeOf</c> 返回 -2），而它们在 C++ 侧由
    /// 实例化产出、完整可用。因此先排除「自身带模板实参」与「模板实例的内嵌类型」，
    /// 剩下的 null 定义才是真正的前置声明（如 <c>qnetworkinterface.h</c> 里的 <c>QDeadlineTimer</c>）。
    /// </remarks>
    private static bool IsIncompleteValueRecord(CXType type)
    {
        var shape = Canonical(type);
        if (shape.kind is not CXTypeKind.CXType_Record)
            return false;

        if (shape.NumTemplateArguments > 0)
            return false;

        var declaration = shape.Declaration;
        if (!declaration.Definition.IsNull)
            return false;

        return !IsNestedInTemplateInstance(declaration);
    }

    /// <summary>
    /// 声明是否嵌在类模板实例里（沿语义父级上溯，遇到命名空间/翻译单元即结束）。
    /// </summary>
    private static bool IsNestedInTemplateInstance(CXCursor declaration)
    {
        for (var parent = declaration.SemanticParent; !parent.IsNull; parent = parent.SemanticParent)
        {
            if (parent.Type.NumTemplateArguments > 0)
                return true;

            if (parent.kind is CXCursorKind.CXCursor_Namespace
                or CXCursorKind.CXCursor_TranslationUnit
                or CXCursorKind.CXCursor_LinkageSpec)
            {
                return false;
            }
        }

        return false;
    }

    protected static string RecordKeyword(CXCursorKind kind)
        => kind switch
        {
            CXCursorKind.CXCursor_ClassDecl => "class",
            CXCursorKind.CXCursor_UnionDecl => "union",
            _ => "struct",
        };

    /// <summary>
    /// 句柄类型名在发现阶段就确定，保证同一类型在头文件与实现中一致。
    /// </summary>
    private string CandidateHandleName(CXCursor declaration)
        => ShimOptions.ExportPrefix + "_" + ToIdentifier(QualifiedName(declaration).Replace("::", "_", StringComparison.Ordinal));

    /// <summary>
    /// 声明是否为「未实例化的类模板」：这种声明不是类型，既不能 <c>new</c>，也不能以裸名出现在 C++ 侧。
    /// </summary>
    /// <remarks>
    /// 不能只靠 cursor kind：模板经常经 typedef/别名（如 <c>typedef QBasicAtomicInteger&lt;int&gt; QBasicAtomicInt;</c>）
    /// 或作为参数/字段类型被间接引用，到达这里的 kind 可能是 <c>StructDecl</c>。
    /// 因此组合多个判据，**任一命中即视为未实例化模板**；所有判据都不命中时也按模板处理
    /// （宁可少导出，也不要产出编译不过的 C++ 代码）。
    /// </remarks>
    private static bool IsUninstantiatedTemplate(CXCursor declaration)
    {
        if (declaration.kind is CXCursorKind.CXCursor_ClassTemplate
            or CXCursorKind.CXCursor_ClassTemplatePartialSpecialization
            or CXCursorKind.CXCursor_TypeAliasTemplateDecl)
        {
            return true;
        }

        // 最直接的 AST 证据：模板声明会带 TemplateTypeParameter 子声明。
        // 这比 kind 与拼写都可靠——Qt 的主模板在部分平移单元里会以 StructDecl 到达、拼写也无 `<`
        if (HasTemplateTypeParameter(declaration))
            return true;

        // 模板实例必须能给出带参数列表的拼写；只有裸模板名说明没有实例化信息
        var type = declaration.Type;
        string spelling = type.Spelling.ToString();
        if (spelling.Contains('<', StringComparison.Ordinal))
            return false;

        // libclang 只有在真正实例化后才报告模板参数个数
        if (type.NumTemplateArguments > 0)
            return false;

        // 语义父级是模板声明，说明它是模板里的嵌套声明
        var parent = declaration.SemanticParent;
        while (!parent.IsNull && parent.kind is not CXCursorKind.CXCursor_TranslationUnit)
        {
            if (parent.kind is CXCursorKind.CXCursor_ClassTemplate
                or CXCursorKind.CXCursor_ClassTemplatePartialSpecialization)
            {
                return true;
            }

            parent = parent.SemanticParent;
        }

        // 到这里仍无法证明它是模板：普通类型（非模板、非实例化）必须放行，
        // 否则会把所有正常类都判成模板、导致导出全灭。只有能确认「与模板关联且无参数列表」时才拒绝
        var specialized = declaration.SpecializedCursorTemplate;
        if (specialized.IsNull)
            return false;

        // SpecializedCursorTemplate 非空 = 与某个模板有关联（要么是模板本身，要么是特化/实例化）
        return specialized.kind is CXCursorKind.CXCursor_ClassTemplate
            or CXCursorKind.CXCursor_ClassTemplatePartialSpecialization;
    }

    /// <summary>
    /// 声明第一层子节点里是否存在模板类型参数（<c>template &lt;typename T&gt;</c> 的标志）。
    /// </summary>
    private static bool HasTemplateTypeParameter(CXCursor declaration)
    {
        int count = declaration.NumChildren;
        for (int i = 0; i < count; i++)
        {
            var child = declaration.GetChild((uint)i);
            if (child.kind is CXCursorKind.CXCursor_TemplateTypeParameter
                or CXCursorKind.CXCursor_TemplateTemplateParameter
                or CXCursorKind.CXCursor_NonTypeTemplateParameter)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 已登记类型的句柄名；未登记时退化为按限定名即时换算（用于参数/返回值里的临时类型，例如
    /// Qt 私有嵌套类型与模板实例）。这种类型没有自己的成员导出，但同样要在头文件里补前置声明，
    /// 否则在 <c>extern "C"</c> 下会被编译器当成未知类型（MSVC 按 int 处理，Qt Core 产物因此编译失败）。
    /// </summary>
    /// <remarks>
    /// 未实例化的类模板（如 <c>QBasicAtomicInteger</c>、<c>QAtomicOpsSupport</c>）没有合法 C 侧类型名，
    /// 返回 <c>null</c> 让调用方降级为 <c>void*</c>，绝不产出裸模板名。
    /// </remarks>
    private string? ResolveHandleName(CXCursor declaration)
    {
        var known = TypeByKey.GetValueOrDefault(KeyOf(declaration));
        if (known is not null)
            return known.HandleName;

        // 系统 SDK 里的记录属于平台 ABI，不是本库的接口：句柄位一律降级为 void*，
        // 托管侧因此落到 nint。用 Qt 自己前置声明的名字（cpp_shim_HBITMAP__ 等）
        // 只会生成一个「可 new」的伪句柄，而 new 出来的对象没有任何原生语义
        if (IsSystemHeaderType(declaration))
            return null;

        // 对调用方不可见的类型（private/protected 的嵌套类、enum、辅助声明）不能出现在 C 侧：
        // 即使只是拿它的指针，C 端也会因为命名空间可见性报 C2248（QLibrary::LoadStatusTag 就是这样）
        if (!IsVisibleToCaller(declaration))
            return null;

        if (IsUninstantiatedTemplate(declaration))
            return null;

        string name = CandidateHandleName(declaration);
        HandleDeclarations.Add(name);
        return name;
    }

    /// <summary>
    /// 声明对调用方是否可见：命名空间作用域或 <c>public</c> 区。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="IsAccessible"/> 语义一致，但额外用于「未登记类型」的即时换算路径；
    /// <c>private</c>/<c>protected</c> 的嵌套声明即便只是取地址也会触发 C2248。
    /// </remarks>
    protected virtual bool IsVisibleToCaller(CXCursor declaration)
        => declaration.CXXAccessSpecifier is CX_CXXAccessSpecifier.CX_CXXInvalidAccessSpecifier
            or CX_CXXAccessSpecifier.CX_CXXPublic;

    private void EnsureFieldDependencies(ShimTypeInfo type)
    {
        var definition = type.Declaration.Definition;
        if (definition.IsNull)
            return;

        int fieldCount = definition.NumFields;
        for (int i = 0; i < fieldCount; i++)
            EnsureDependency(definition.GetField((uint)i).Type, depth: 0);
    }

    private void EnsureDependency(CXType type, int depth)
    {
        if (depth > 4)
            return;

        var canonical = Canonical(type);
        switch (canonical.kind)
        {
            case CXTypeKind.CXType_Record:
                AddType(canonical.Declaration);
                return;

            case CXTypeKind.CXType_ConstantArray:
            case CXTypeKind.CXType_IncompleteArray:
                EnsureDependency(canonical.ArrayElementType, depth + 1);
                return;

            case CXTypeKind.CXType_Pointer:
            case CXTypeKind.CXType_LValueReference:
            case CXTypeKind.CXType_RValueReference:
                EnsureDependency(canonical.PointeeType, depth + 1);
                return;
        }
    }

    protected virtual bool IsRecordDeclaration(CXCursor cursor)
        => cursor.kind is CXCursorKind.CXCursor_ClassDecl
            or CXCursorKind.CXCursor_StructDecl
            or CXCursorKind.CXCursor_UnionDecl;

    /// <summary>
    /// 是否在可访问区：命名空间作用域（无访问修饰符）或 public 区。
    /// </summary>
    protected virtual bool IsAccessible(CXCursor cursor)
        => cursor.CXXAccessSpecifier is CX_CXXAccessSpecifier.CX_CXXInvalidAccessSpecifier
            or CX_CXXAccessSpecifier.CX_CXXPublic;

    protected static uint KeyOf(CXCursor cursor) => cursor.CanonicalCursor.Hash;

    /// <summary>
    /// 剥去 typedef、elaborated 等语法糖，得到用于判定的规范类型。
    /// </summary>
    protected static CXType Canonical(CXType type)
    {
        var current = type;
        for (int guard = 0; guard < 64; guard++)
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
                            return current.CanonicalType;

                        current = declaration.TypedefDeclUnderlyingType;
                        break;
                    }
                case CXTypeKind.CXType_Unexposed:
                case (CXTypeKind)177: // CXType_Paren
                    {
                        var inner = current.CanonicalType;
                        if (inner == current)
                            return current;

                        current = inner;
                        break;
                    }
                default:
                    return current;
            }
        }

        return current;
    }

    // ---- 成员发现 ----

}
