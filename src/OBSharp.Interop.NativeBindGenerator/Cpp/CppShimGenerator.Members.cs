using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

using ClangSharp.Interop;

namespace OBSharp.Interop.NativeBindGenerator.Cpp;

public partial class CppShimGenerator
{
    public virtual void DiscoverMembers(IEnumerable<CXCursor> declarations)
    {
        foreach (var type in Types)
        {
            // 构造函数 -> type_new，析构函数 -> type_finalize，其余成员函数 -> type_method
            AppendConstructors(type);
            AppendMethods(type);
            AppendFinalizer(type);
        }

        foreach (var declaration in declarations)
        {
            if (declaration.kind is not CXCursorKind.CXCursor_FunctionDecl)
                continue;

            if (!IsAccessible(declaration))
                continue;

            AppendFreeFunction(declaration);
        }
    }

    protected virtual void AppendConstructors(ShimTypeInfo type)
    {
        var definition = type.Declaration.Definition;
        if (definition.IsNull)
            return;

        // 类模板本身不是类型，`new QTypeInfo()` 这种写法无法编译（C2955/C2641）；
        // 它的实例化由参数/返回值位置按需以降级类型出现，不需要构造导出
        if (definition.kind is CXCursorKind.CXCursor_ClassTemplate
            or CXCursorKind.CXCursor_ClassTemplatePartialSpecialization)
        {
            return;
        }

        // 迭代器/哨兵等依附型类型没有独立的构造语义，其生命周期由所属容器掌握（C2512/C2514 残余来源）
        if (IsIteratorLikeType(definition))
            return;

        // 引用/代理类型（QBitRef、QArrayDataPointerRef 等）只是容器提供的临时视图，
        // 没有可用的默认构造，也不能由调用方 `new` 出来
        if (IsProxyType(definition))
            return;

        // 抽象类无法实例化（C2259），不能为它生成 new 导出
        if (definition.CXXRecord_IsAbstract)
            return;

        int count = definition.NumCtors;
        bool hasExplicit = false;
        for (int i = 0; i < count; i++)
        {
            var ctor = definition.GetCtor((uint)i);
            if (SkipMember(ctor))
                continue;

            if (!IsSupportedReturn(ctor.ResultType) && ctor.ResultType.kind is not CXTypeKind.CXType_Void)
                continue;

            if (RequiresDefaultConstructibleElement(type, ctor))
                continue;

            AddFunction(type, ctor, ShimRole.New, type.SymbolPrefix + "_new");
            hasExplicit = true;
        }

        if (hasExplicit)
            return;

        // 没有用户声明的构造函数时才补无参 new，但要求类型确实可默认构造：
        // 例如聚合类型里有成员不可默认构造、或默认构造被隐式删除时，`new X()` 会报 C2512/C2514
        if (!CanConstructDefault(definition))
            return;

        // 非导出类型里，报告出来的构造函数必须要么在本翻译单元内有定义、要么自带导出宏、
        // 要么所属类本身就是按成员导出的（宏生成的成员看不到宏体里的导出宏）：
        // 否则补出来的 `new X()` 无法链接（QOpenGLVersionFunctionsStorage 的 ctor 只有声明，
        // 且被 libclang 报成 implicit，SkipMember 拦不住）；
        // 没有报告构造函数时才是编译器生成的隐式默认构造。模板实例按需实例化，不适用该判据
        if (!type.IsExported && type.Declaration.SpecializedCursorTemplate.IsNull
            && !IsNestedInTemplateInstance(type.Declaration) && !HasConstructibleCtor(definition, count))
        {
            return;
        }

        AddSynthetic(type, ShimRole.New, type.SymbolPrefix + "_new");
    }

    /// <summary>
    /// 类型的构造是否可安全地合成：每个报告的构造函数要么在本翻译单元内有定义，
    /// 要么带导出宏，要么所属类本身按成员导出。
    /// </summary>
    /// <remarks>
    /// <c>QT_PERMISSION</c> 这类宏生成的构造函数，名字的拼写位置落在宏**调用**处，
    /// 看不到宏体里的 <c>Q_CORE_EXPORT</c>；但同类里其他成员（<c>setAccessMode</c>）
    /// 直接带导出宏，足以证明该类的接口是按成员导出的。
    /// </remarks>
    private static bool HasConstructibleCtor(CXCursor definition, int count)
    {
        bool blocked = false;
        for (int i = 0; i < count; i++)
        {
            var ctor = definition.GetCtor((uint)i);
            if (ctor.Definition.IsNull && !HasExportMacro(ctor))
                blocked = true;
        }

        // 有构造函数看不到定义也没有自己的导出宏时，只有「类按成员导出」才能保证链接得到
        return !blocked || HasExportedMemberType(definition);
    }

    /// <summary>
    /// 类型定义里是否有直接带导出宏的成员（含构造函数与析构函数）。
    /// </summary>
    private static bool HasExportedMemberType(CXCursor definition)
        => !definition.IsNull && HasExportedMember(definition);

    /// <summary>
    /// 类型定义里是否有直接带导出宏的成员。
    /// </summary>
    private static bool HasExportedMember(CXCursor definition)
    {
        DeclarationCollector collector = new();
        var handle = GCHandle.Alloc(collector);
        try
        {
            unsafe
            {
                definition.VisitChildren(&MemberVisitor, new CXClientData((nint)handle));
            }
        }
        finally
        {
            handle.Free();
        }

        return collector.Results.Any(HasExportMacro);
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static unsafe CXChildVisitResult MemberVisitor(CXCursor cursor, CXCursor parent, void* clientData)
    {
        if (GCHandle.FromIntPtr((nint)clientData).Target is not DeclarationCollector collector)
            return CXChildVisitResult.CXChildVisit_Break;

        collector.Results.Add(cursor);
        return CXChildVisitResult.CXChildVisit_Continue;
    }

    /// <summary>
    /// 类型能否用 <c>new X()</c> 构造出实例。
    /// </summary>
    /// <remarks>
    /// 比 <see cref="HasUsableDefaultConstructor"/> 更严格：除了字段可默认构造，
    /// 还要求存在可调用的默认构造。<c>QAdoptSharedDataTag</c> 只声明了带参构造、
    /// <c>QAbstractConcatenable</c> 只有删除的拷贝构造，二者都不能 <c>new X()</c>（C2514/C2641）。
    /// </remarks>
    /// <remarks>
    /// 除自身可默认构造外，还必须保证**基类链上每一层的默认构造都可达**：
    /// <c>QOperatingSystemVersionUnexported</c> 自己没声明构造，但其隐式默认构造会调用
    /// <c>QOperatingSystemVersionBase</c> 的 protected 默认构造，从外部 <c>new</c> 一样报 C2248。
    /// </remarks>
    private static bool CanConstructDefault(CXCursor definition, int depth = 0)
    {
        if (depth > 8)
            return false;

        // libclang 对「声明了任何构造函数」的类型不一定给出 NumCtors>0（模板里/被删除的情况尤其如此），
        // 因此统一按「有可调用的无参构造 + 字段可默认构造」判定；
        // 完全没有任何构造的类型由 HasDefaultConstructorOverload 的 count==0 分支放行（隐式默认构造）
        if (!HasDefaultConstructorOverload(definition) || !HasUsableDefaultConstructor(definition))
        {
            return false;
        }

        // 基类的默认构造必须同样可达，否则派生类的隐式默认构造会在内部调用不可访问的基类构造
        int baseCount = definition.NumBases;
        for (int i = 0; i < baseCount; i++)
        {
            var baseType = Canonical(definition.GetBase((uint)i).Type);
            if (baseType.kind is not CXTypeKind.CXType_Record)
                continue;

            var baseDeclaration = baseType.Declaration;
            var baseDefinition = baseDeclaration.IsNull ? default : baseDeclaration.Definition;
            if (baseDefinition.IsNull)
                return false;

            if (!CanConstructDefault(baseDefinition, depth + 1))
                return false;
        }

        return true;
    }

    /// <summary>
    /// 类型能否用 <c>new X()</c> 默认构造。
    /// </summary>
    /// <remarks>
    /// 只看“没有用户声明的构造函数”还不够：统一初始化语法、引用成员、常量成员等情况会让
    /// 隐式默认构造函数被删除。逐个字段检查可默认构造性，任一字段不满足即视为不可默认构造，
    /// 宁可少一个构造导出，也不要生成编译不过的 shim。
    /// </remarks>
    private static bool HasUsableDefaultConstructor(CXCursor definition)
    {
        int fieldCount = definition.NumFields;
        for (int i = 0; i < fieldCount; i++)
        {
            var field = definition.GetField((uint)i);
            if (!IsDefaultConstructible(field.Type))
                return false;
        }

        return true;
    }

    /// <summary>
    /// 字段类型是否可默认构造：标量/枚举/指针天然可以，记录类型递归判断，数组按元素判断。
    /// </summary>
    private static bool IsDefaultConstructible(CXType type, int depth = 0)
    {
        if (depth > 4)
            return false;

        var canonical = Canonical(type);
        switch (canonical.kind)
        {
            case CXTypeKind.CXType_Record:
                {
                    var declaration = canonical.Declaration;
                    var definition = declaration.Definition;
                    if (definition.IsNull)
                        return false;

                    if (definition.kind is CXCursorKind.CXCursor_ClassTemplate
                        or CXCursorKind.CXCursor_ClassTemplatePartialSpecialization)
                    {
                        return false;
                    }

                    if (definition.CXXRecord_IsAbstract)
                        return false;

                    // 有用户声明的构造函数时，只有存在无参重载才算可默认构造
                    return HasDefaultConstructorOverload(definition)
                        && HasUsableDefaultConstructor(definition);
                }

            case CXTypeKind.CXType_ConstantArray:
                return IsDefaultConstructible(canonical.ArrayElementType, depth + 1);

            case CXTypeKind.CXType_Void:
                return false;

            default:
                return true;
        }
    }

    /// <summary>
    /// 记录类型是否有可调用的无参构造函数；无用户声明构造函数时视为有隐式默认构造。
    /// </summary>
    /// <remarks>
    /// 只有「被删除的构造」或「全带参构造」时返回 false —— 这两种类型都无法 <c>new X()</c>。
    /// </remarks>
    /// <remarks>
    /// 必须同时要求构造函数的访问权限是 <c>public</c>：Qt 里 <c>QCborValueRef</c>（private）、
    /// <c>QFileDevice</c>（protected）、<c>QStringConverterBase</c>（protected）都有无参构造，
    /// 但从外部 <c>new</c> 会直接报 C2248。
    /// </remarks>
    private static bool HasDefaultConstructorOverload(CXCursor definition)
    {
        int count = definition.NumCtors;
        if (count is 0)
            return true;

        // 没有任何可用的无参构造就算不可默认构造；带参构造同理
        for (int i = 0; i < count; i++)
        {
            var ctor = definition.GetCtor((uint)i);
            if (ctor.IsDeleted)
                continue;

            if (ctor.NumArguments is not 0)
                continue;

            // 只有 public 的无参构造函数才能从 shim 里 `new` 出来
            if (ctor.CXXAccessSpecifier is CX_CXXAccessSpecifier.CX_CXXPublic)
                return true;
        }

        return false;
    }

    protected virtual void AppendFinalizer(ShimTypeInfo type)
    {
        var definition = type.Declaration.Definition;
        if (definition.IsNull)
            return;

        // 不可构造的类型根本无法从 C 侧得到实例，析构导出只会是死代码（且容易随模板名一起编译失败）
        if (IsUninstantiatedTemplate(definition) || !CanConstructDefault(definition))
            return;

        var destructor = definition.Destructor;
        if (destructor.IsNull)
        {
            AddSynthetic(type, ShimRole.Finalize, type.SymbolPrefix + "_finalize");
            return;
        }

        // 析构函数不可访问时不能生成 `delete`：QSessionManager 的析构是 private，
        // SkipMember 对「非函数类成员」的可见性判定不一定覆盖到它，这里显式再判一次
        if (destructor.IsDeleted
            || (destructor.CXXAccessSpecifier is not (CX_CXXAccessSpecifier.CX_CXXInvalidAccessSpecifier
                or CX_CXXAccessSpecifier.CX_CXXPublic)))
        {
            return;
        }

        if (!SkipMember(destructor))
            AddFunction(type, destructor, ShimRole.Finalize, type.SymbolPrefix + "_finalize");
    }

    /// <summary>
    /// 为没有对应原生声明的能力补充导出：默认构造与默认析构。
    /// </summary>
    protected virtual void AddSynthetic(ShimTypeInfo type, ShimRole role, string baseName)
    {
        string returnCType = role is ShimRole.New ? type.HandleName + "*" : "void";
        ShimFunctionInfo function = new(type, role, [], UniqueSymbol(baseName), returnCType, null, role is ShimRole.Finalize, null);
        Functions.Add(function);
        type.Functions.Add(function);
    }

    /// <summary>
    /// 登记一个派生类自定义的导出：参数表、声明与实现体都由调用方给出完整文本。
    /// </summary>
    /// <remarks>
    /// 供框架特化（如 Qt 信号连接）使用：基类只负责按导出上限分配到库与源文件，
    /// 以及写出导出宏、调用约定等统一形态。
    /// </remarks>
    /// <param name="owner">所属类型；为空表示全局函数。</param>
    /// <param name="baseName">符号基名，重名时自动追加序号。</param>
    /// <param name="returnCType">C 侧返回类型文本。</param>
    /// <param name="declarationParameters">形参表中每个形参的「类型 名字」文本，可为空表示 void。</param>
    /// <param name="body">函数体语句块原文。</param>
    protected ShimFunctionInfo AddCustomExport(
        ShimTypeInfo? owner,
        string baseName,
        string returnCType,
        IReadOnlyList<string> declarationParameters,
        string body)
    {
        ShimFunctionInfo function = new(
            owner,
            ShimRole.Extra,
            [],
            UniqueSymbol(baseName),
            returnCType,
            null,
            returnCType is "void",
            null)
        {
            ExtraDeclaration = string.Join(", ", declarationParameters),
            ExtraBody = body,
        };

        Functions.Add(function);
        owner?.Functions.Add(function);
        return function;
    }

    protected virtual void AppendMethods(ShimTypeInfo type)
    {
        var definition = type.Declaration.Definition;
        if (definition.IsNull)
            return;

        int count = definition.NumMethods;
        for (int i = 0; i < count; i++)
        {
            var method = definition.GetMethod((uint)i);

            // 构造/析构/转换函数由各自的角色分支处理，不能作为普通方法重复导出
            if (method.kind is CXCursorKind.CXCursor_Constructor
                or CXCursorKind.CXCursor_Destructor
                or CXCursorKind.CXCursor_ConversionFunction)
            {
                continue;
            }

            if (SkipMember(method))
                continue;

            if (method.CXXMethod_IsStatic)
                continue;

            if (method.CXXMethod_IsVirtual)
                continue;

            if (RequiresDefaultConstructibleElement(type, method))
                continue;

            if (!IsSupportedReturn(method.ResultType))
                continue;

            AddFunction(type, method, ShimRole.Method, type.SymbolPrefix + "_" + ToIdentifier(method.Spelling.ToString()));
        }
    }

    /// <summary>
    /// 模板实例的这个成员/构造是否属于「只给数量、不给初值」的操作——要求元素类型可默认构造。
    /// </summary>
    /// <remarks>
    /// Qt 容器在扩容路径上按值构造元素：<c>QList&lt;T&gt;::reserve</c> 走
    /// <c>DataPointer(newSize)</c>，<c>resize(n)</c> 走 <c>appendInitialize</c>，
    /// <c>resizeForOverwrite(n)</c> 走 <c>appendUninitialized</c>，<c>QList&lt;T&gt;(n)</c>
    /// 同样会 <c>appendInitialize</c>，最终都落到 <c>std::uninitialized_default_construct</c>，
    /// 元素没有默认构造时报 C2512/C2672（xutility）。
    /// 这类成员与该不该导出无关——**调用即实例化**，元素类型不可默认构造时只能不生成。
    /// 判定依据是「会按值铺开 n 个空槽」这一操作语义，加上实参类型的默认构造能力，
    /// 不按宿主类型名判断；带初值的 <c>resize(n, value)</c> 逐元素拷贝，不受影响。
    /// </remarks>
    private static bool RequiresDefaultConstructibleElement(ShimTypeInfo type, CXCursor member)
    {
        // 「数量型」签名本身不足以定位：`removeAt(n)` / `remove(n)` / `clear()` 同样只接数量，
        // 但它们只会搬移或析构既有元素，不构造新元素。真正铺开空槽的只有构造与这三个扩容入口，
        // 其余数量型操作一律放过，避免误删可编译的导出（QList::removeAt 实测）。
        if (member.kind is not CXCursorKind.CXCursor_Constructor
            && member.Spelling.ToString() is not ("reserve" or "resize" or "resizeForOverwrite"))
        {
            return false;
        }

        // 只给数量、不给初值：恰好一个参数，且是整型（qsizetype 剥壳后是整数类型）
        if (member.NumArguments is not 1)
            return false;

        var countType = Canonical(member.GetArgument(0).Type);
        switch (countType.kind)
        {
            case CXTypeKind.CXType_Short
                or CXTypeKind.CXType_UShort
                or CXTypeKind.CXType_Int
                or CXTypeKind.CXType_UInt
                or CXTypeKind.CXType_Long
                or CXTypeKind.CXType_ULong
                or CXTypeKind.CXType_LongLong
                or CXTypeKind.CXType_ULongLong:
                break;
            default:
                return false;
        }

        // 必须返回 void（或 QList::value）：带返回值的数量型查询（at/indexOf 等）不构造元素
        if (Canonical(member.ResultType).kind is not CXTypeKind.CXType_Void
            && member.Spelling.ToString() is not "value")
        {
            return false;
        }

        var instance = type.Declaration.Type;
        int count = instance.NumTemplateArguments;
        for (int i = 0; i < count; i++)
        {
            var argument = Canonical(instance.GetTemplateArgument((uint)i).AsType);
            if (argument.kind is CXTypeKind.CXType_Record
                && !IsDefaultConstructible(argument))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 跳过无法正确桥接的成员：隐式、已删除、非 public。
    /// </summary>
    protected virtual bool SkipMember(CXCursor member)
        => member.IsImplicit || member.IsDeleted || !IsAccessible(member);

    private void AppendFreeFunction(CXCursor declaration)
    {
        string name = declaration.Spelling.ToString();
        if (name.Length is 0)
            return;

        // 头文件里还混着 Qt 的宏/内联工具函数与 CRT 的静态链接函数（qt_noop、qBadAlloc、
        // qYieldCpu、qSNaN、qQNaN、__security_init_cookie、_invalid_parameter_noinfo 等）。
        // 它们不是库的公开导出，生成 C 导出会与头顶已声明的同名实体冲突（C2375/C2732/C2475），
        // 且包装体调用同名函数会自我递归。
        if (IsNonBindableFreeFunction(declaration, name))
            return;

        // C++ 运算符作为自由函数同样无法在 C 侧表达（Qt 的 QArrayData 命名空间下有大量 operator+/-），
        // 且部分重载已被删除（C2280）
        if (name.StartsWith("operator", StringComparison.Ordinal))
            return;

        if (!IsSupportedReturn(declaration.ResultType))
            return;

        AddFunction(null, declaration, ShimRole.Free, ToIdentifier(name));
    }

    /// <summary>
    /// 无宿主前缀的自由函数是否不应成为 C 导出：内联函数、系统/编译器头里的声明、
    /// Qt 的 <c>q</c>/<c>qt_</c> 工具函数、CRT 保留名。
    /// </summary>
    /// <remarks>
    /// 只针对**没有** <c>--export-prefix</c> 前缀的名字：带前缀的自由函数是调用方用该前缀
    /// 明确约定引入的导出，即使名字看起来像 Qt 工具函数也照常生成。
    /// 判定按前缀族而不是逐个枚举名字：Qt 的 <c>q</c>/<c>qt_</c> 工具函数与 CRT 的 <c>__</c> 静态函数
    /// 会随版本不断新增，逐个列举必然漏网（alpha.9 就以 qErrnoWarning、qSNaN、qYieldCpu 等漏出 24 条错误）。
    /// </remarks>
    private bool IsNonBindableFreeFunction(CXCursor declaration, string name)
    {
        // 内联函数没有稳定的导出地址，链接器不会为它产生符号
        if (IsInlineFunction(declaration))
            return true;

        if (name.StartsWith(ShimOptions.ExportPrefix, StringComparison.Ordinal))
            return false;

        // Qt 工具函数族：即使被编译成非内联的库导出，也不是面向 C 的公开接口
        if (IsQtUtilityName(name))
            return true;

        // CRT / 编译器运行时：__ 开头的所有保留名（例如 __report_gsfailure、__security_*、__CxxThrowException）
        if (name.StartsWith("__", StringComparison.Ordinal))
            return true;

        // 声明来自编译器/SDK 系统头的自由函数一律不导出：它们没有面向调用方的稳定 ABI，
        // 名字也不一定带保留前缀。aarch64 Linux 的 arm_neon.h 就漏出过 vsha1h_u32：
        // 它是 always_inline 的 intrinsic，`__inline` 写在名字上方一行，按源码行判内联判不出来，
        // 生成包装后 GCC 直接报「target specific option mismatch」（该 intrinsic 需要 +sha2）。
        // 判据只看声明所在文件，不按名字枚举；框架头优先，Qt 自己的头文件不受影响
        return IsSystemHeaderDeclaration(declaration);
    }

    /// <summary>
    /// 声明是否位于编译器/系统 SDK 的头文件（非用户/框架头）。
    /// </summary>
    /// <remarks>
    /// 首选 libclang 的系统头标记（<see cref="CXCursor"/>.<c>Location.IsInSystemHeader</c>），
    /// 它直接对应 <c>-isystem</c>；路径特征只作兜底，覆盖 <c>VC\Tools\MSVC\...\include</c>、
    /// <c>include/msvc</c>、<c>/usr/include</c>、<c>/usr/lib/&lt;triple&gt;/include</c>、<c>Windows Kits</c> 等。
    /// 只要声明来自这些根，就不把它的自由函数当作可绑定接口。
    /// 框架头优先：Linux 发行版的 Qt 装在 <c>/usr/include/&lt;triple&gt;/qt6</c>，
    /// 会被路径特征误判成系统头，必须先用框架头公共根排除。
    /// </remarks>
    private bool IsSystemHeaderDeclaration(CXCursor declaration)
    {
        // libclang 记录的是「声明进入翻译单元时是否被标为系统头」，也就是 -isystem 的语义，
        // 与下面的路径特征互为兜底：SDK 可以装在任意目录，语义不会随安装位置变化
        if (declaration.Location.IsInSystemHeader)
            return true;

        declaration.Location.GetExpansionLocation(out var file, out _, out _, out _);
        string path = file.Name.ToString().Replace('\\', '/');
        if (path.Length is 0)
            return false;

        if (FrameworkRoot is { Length: not 0 } root
            && path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        foreach (string marker in SystemHeaderMarkers)
        {
            if (path.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    /// <summary>
    /// 类型是否属于编译器/系统 SDK（即以 <c>-isystem</c> 传入的头文件）。
    /// </summary>
    /// <remarks>
    /// 只判声明本身不够：Qt 会在自己的公共头里**前置声明**平台类型，真正的定义在系统 SDK 里。
    /// <c>qwindowdefs_win.h</c> 的 <c>struct HBITMAP__</c> / <c>struct HWND__</c>、
    /// <c>qprocess.h</c> 的 <c>struct _PROCESS_INFORMATION</c> 都是这种形态，外加 <c>Q_DECLARE_HANDLE</c>
    /// 展开后位置落在框架头，声明级判据会把它们误当成框架类型。
    /// 于是生成器为它们产出 `_new`/`_finalize`：<c>new HBITMAP__()</c> 分配的只是 SDK 里那个
    /// <c>int unused</c> 的空壳，托管侧却得到一个可 <c>Create()</c> 的句柄类——该类型根本不是
    /// 可持有的原生对象。因此有定义时以定义所在文件为准，没有定义（真正的不透明句柄）才看声明。
    /// </remarks>
    private bool IsSystemHeaderType(CXCursor declaration)
    {
        if (IsSystemHeaderDeclaration(declaration))
            return true;

        var definition = declaration.Definition;
        if (definition.IsNull)
            return false;

        // 没有定义时 libclang 把声明自身返回，两次判定落到同一文件，结果与上面一致；
        // 只有前置声明的类型是合法的不透明句柄（OBS 的绑定依赖这一形态），不能一概拒绝
        return IsSystemHeaderDeclaration(definition);
    }

    /// <summary>
    /// 被绑定头文件目录树的公共根，形如 <c>E:/.../include/</c>。
    /// </summary>
    private string? FrameworkRoot => field ??= ComputeFrameworkRoot();

    private string? ComputeFrameworkRoot()
    {
        List<string[]> segments = [];
        foreach (var header in ShimOptions.Headers)
        {
            string? directory = Path.GetDirectoryName(Path.GetFullPath(header.FullName));
            if (directory is null)
                continue;

            segments.Add(directory.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries));
        }

        if (segments.Count is 0)
            return null;

        // Windows 路径比较不区分大小写，其余平台按字节比较
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        int shortest = segments.Min(segment => segment.Length);
        List<string> common = [];
        for (int i = 0; i < shortest; i++)
        {
            string current = segments[0][i];
            if (segments.Any(segment => !segment[i].Equals(current, comparison)))
                break;

            common.Add(current);
        }

        if (common.Count is 0)
            return null;

        // 路径太浅（盘符根、/usr、/home 之类）说明头文件不在同一棵框架树里，
        // 用它排除系统头会把真正的系统头一起放过，宁可不排除
        if (common.Count is < 2)
            return null;

        // Windows 的盘符（E:）是路径首段，拼接时不能再加前导斜杠
        string joined = string.Join('/', common);
        return common[0].EndsWith(':') ? joined + "/" : "/" + joined + "/";
    }

    /// <summary>
    /// 系统/编译器头文件的路径特征。
    /// </summary>
    private static readonly string[] SystemHeaderMarkers =
    [
        "/VC/Tools/MSVC/",
        "/Windows Kits/",
        "/include/msvc/",
        "/usr/include/",
        "/usr/lib/",
        "/Library/Developer/",
        "/opt/homebrew/",
        // clang 自带内建头（__clang_cuda_*、__clang_hip_* 等）与 C++ 标准库头
        "/lib/clang/",
        "/include/c++/",
        "/c++/v1/",
        "/usr/local/include/",
    ];

    /// <summary>
    /// 类型名是否含编译器/标准库保留标识符（任一段以双下划线开头）。
    /// </summary>
    private static bool IsReservedTypeName(CXCursor declaration)
        => HasReservedSegment(QualifiedName(declaration).AsSpan());

    /// <summary>
    /// 按值或按引用使用的记录是否以保留标识符命名（指针作为不透明句柄放行）。
    /// </summary>
    private static bool IsReservedIdentifierRecord(CXType type)
    {
        var shape = PeelReference(Canonical(type));
        return shape.kind is CXTypeKind.CXType_Record
            && HasReservedSegment(QualifiedName(shape.Declaration).AsSpan());
    }

    private static bool HasReservedSegment(ReadOnlySpan<char> qualifiedName)
    {
        foreach (var range in qualifiedName.Split("::"))
        {
            var segment = qualifiedName[range];
            if (segment.Length is not 0 && segment.StartsWith("__", StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    /// <summary>
    /// 声明前缀（从名字所在行的行首到名字）里是否出现导出宏。
    /// </summary>
    /// <remarks>
    /// 用 token 而非源码文本：宏在源码里就是普通标识符，token 化能同时覆盖
    /// <c>Q_CORE_EXPORT</c>、<c>QDESIGNER_SDK_EXPORT</c>、<c>Q_UITOOLS_EXPORT</c> 等全部形式，
    /// 也不必按名字枚举受导出控制的具体类。
    /// 起点取「名字拼写位置所在行的行首」而不是声明起点：<c>Q_GUI_EXPORT</c> 会展开成
    /// <c>__declspec</c>，以宏展开位置为起点 token 化会得到空结果（QPolygon::translate 实测）；
    /// 由宏生成的成员（<c>QT_PERMISSION</c> 里的析构）名字则写在宏定义里，只有按拼写位置回读才看得到宏。
    /// </remarks>
    private static bool HasExportMacro(CXCursor declaration)
    {
        var unit = declaration.TranslationUnit;
        // 翻译单元已释放（或未经发现阶段）时无法判定，按「有导出宏」处理，避免误删导出
        if (unit.Handle == IntPtr.Zero)
            return true;

        var nameRange = clang.Cursor_getSpellingNameRange(declaration, 0, 0);
        if (nameRange.IsNull)
            return false;

        nameRange.Start.GetFileLocation(out var file, out uint line, out _, out _);
        if (line is 0)
            return false;

        var scan = clang.getRange(unit.GetLocation(file, line, 1), nameRange.Start);
        if (scan.IsNull)
            return false;

        var tokens = unit.Tokenize(scan);
        try
        {
            foreach (var token in tokens)
            {
                using var spelling = token.GetSpelling(unit);
                if (ExportMacroRegex().IsMatch(spelling.CString))
                    return true;
            }
        }
        finally
        {
            unit.DisposeTokens(tokens);
        }

        return false;
    }

    /// <summary>
    /// 类型定义的声明前缀里是否出现导出宏；没有独立定义时返回 <c>false</c>。
    /// </summary>
    private static bool IsDefinitionExported(CXCursor declaration)
    {
        var definition = declaration.Definition;
        return !definition.IsNull && !definition.Equals(declaration) && HasExportMacro(definition);
    }

    [GeneratedRegex(@"^[A-Z][A-Z0-9_]*_(EXPORT|IMPORT)$", RegexOptions.CultureInvariant)]
    private static partial Regex ExportMacroRegex();

    /// <summary>
    /// Qt 工具函数名：<c>q</c> 前缀的宏/内联函数族与 <c>qt_</c> 内部命名空间族。
    /// </summary>
    /// <remarks>
    /// <c>q</c> 族按「首字符 <c>q</c>、第二字符是大写字母」判定（<c>qBadAlloc</c>、<c>qSNaN</c>、<c>qInf</c>、<c>qIsInf</c>、<c>qYieldCpu</c>），
    /// 这样不会误伤 <c>query</c>、<c>quit</c>、<c>qt_noop</c> 之外的普通业务函数名。
    /// </remarks>
    private static bool IsQtUtilityName(string name)
        => name.StartsWith("qt_", StringComparison.Ordinal)
            || (name.Length >= 2 && name[0] is 'q' && char.IsUpper(name[1]));

    /// <summary>
    /// 声明是否为内联函数。
    /// </summary>
    /// <remarks>
    /// libclang 不直接暴露该标志，按声明所在源码行的关键字判断；
    /// 同时覆盖 MSVC 的 <c>__inline</c> / <c>__forceinline</c> 与 GNU 的 <c>inline</c>。
    /// </remarks>
    private bool IsInlineFunction(CXCursor declaration)
    {
        declaration.Location.GetExpansionLocation(out var file, out uint line, out _, out _);
        string path = file.Name.ToString();
        if (path.Length is 0 || line is 0)
            return false;

        if (!_sourceLines.TryGetValue(path, out string[]? lines))
        {
            if (!File.Exists(path))
                return false;

            lines = File.ReadAllLines(path);
            _sourceLines[path] = lines;
        }

        int offset = (int)line - 1;
        if (offset >= lines.Length)
            return false;

        // 声明可能跨行书写，把该行与下一行拼起来看关键字
        string text = offset + 1 < lines.Length ? lines[offset] + " " + lines[offset + 1] : lines[offset];
        return InlineKeywordRegex.IsMatch(text);
    }

    /// <summary>
    /// 源码行里出现 <c>inline</c> / <c>__inline</c> / <c>__forceinline</c> 关键字（按标识符边界匹配，避免误伤子串）。
    /// </summary>
    [GeneratedRegex(@"(?<![A-Za-z0-9_])(inline|__inline|__forceinline|__inline__)(?![A-Za-z0-9_])", RegexOptions.Compiled | RegexOptions.CultureInvariant)]
    private static partial Regex InlineKeywordRegex { get; }

    /// <summary>
    /// 自由函数是函数模板的显式特化时，拼出调用处必须写出的模板实参。
    /// </summary>
    /// <remarks>
    /// <c>template &lt;int Size&gt; void *qbswap(const void *, qsizetype, void *)</c> 的 <c>Size</c>
    /// 只出现在模板实参表里，无法从形参推导：写成 <c>qbswap(a, b, c)</c> 会报
    /// 「没有重载函数接受 3 个参数」（C2661）。libclang 在特化游标上直接给出模板实参，
    /// 按 <c>&lt;实参&gt;</c> 拼回调用即可。
    /// 实参无法表达（依赖表达式、包展开、模板模板参数等）时返回 <c>false</c>：
    /// 调用方必须放弃该导出，否则必然产出编译不过的代码。
    /// </remarks>
    private static bool TryBuildTemplateArgumentSuffix(CXCursor declaration, out string? suffix)
    {
        suffix = null;

        var specialized = declaration.SpecializedCursorTemplate;
        if (specialized.IsNull || specialized.kind is not CXCursorKind.CXCursor_FunctionTemplate)
            return true;

        int count = declaration.NumTemplateArguments;
        if (count <= 0)
            return false;

        List<string> arguments = [];
        for (int i = 0; i < count; i++)
        {
            var argument = declaration.GetTemplateArgument((uint)i);
            switch (argument.kind)
            {
                case CXTemplateArgumentKind.CXTemplateArgumentKind_Integral:
                case CXTemplateArgumentKind.CXTemplateArgumentKind_Expression:
                    arguments.Add(argument.AsIntegral.ToString(CultureInfo.InvariantCulture));
                    break;

                case CXTemplateArgumentKind.CXTemplateArgumentKind_Type:
                    {
                        string spelling = argument.AsType.Spelling.ToString();
                        if (spelling.Length is 0)
                            return false;

                        arguments.Add(spelling);
                        break;
                    }

                default:
                    return false;
            }
        }

        suffix = "<" + string.Join(", ", arguments) + ">";
        return true;
    }

    /// <summary>
    /// 记录一个导出项，并按参数类型生成唯一符号名。
    /// </summary>
    /// <remarks>
    /// 重载后缀规则：参数个数与参数类别组合，例如
    /// <c>foo</c>（无参）、<c>foo_i</c>（一个 int）、<c>foo_i_d</c>（int 与 double）。
    /// 类别字母：<c>p</c> 指针、<c>r</c> 引用、<c>b</c> bool、<c>c</c> 字符、<c>h</c> 短整型、
    /// <c>i</c> 整型、<c>l</c> 长整型、<c>ll</c> 64 位整型、<c>f</c> float、<c>d</c> double、<c>o</c> 记录、<c>e</c> 枚举。
    /// </remarks>
    protected virtual void AddFunction(ShimTypeInfo? owner, CXCursor declaration, ShimRole role, string baseName)
    {
        // 类上没有导出宏、成员又只有声明没有定义时，符号虽然存在于库里但没有导出：
        // 生成出来必然 unresolved external（QRangeModelImplBase、QPropertyBindingPrivatePtr、
        // QOpenGLVersionFunctionsStorage 实测 18 条 LNK2019）。模板实例的定义按需在头文件里
        // 实例化，不适用该判据。
        // 这里必须看「本翻译单元内是否存在定义」而不是当前 cursor 是不是定义：
        // Qt 常把成员声明在类里、inline 定义在另一个头文件里（QStringView::compare 在 qstring.h）
        if (owner is { IsExported: false }
            && declaration.Definition.IsNull
            && !HasExportMacro(declaration)
            // 宏生成的构造/析构（QT_PERMISSION 等）看不到宏体里的导出宏；
            // 同类若有直接带导出宏的成员，说明该类的接口是按成员导出的
            && (role is not (ShimRole.New or ShimRole.Finalize)
                || !HasExportedMemberType(owner.Declaration.Definition))
            && owner.Declaration.SpecializedCursorTemplate.IsNull
            && !IsNestedInTemplateInstance(owner.Declaration))
        {
            return;
        }

        List<ShimParameterInfo> parameters = [];
        int argumentCount = declaration.NumArguments;
        for (int i = 0; i < argumentCount; i++)
            parameters.Add(BuildParameter(declaration.GetArgument((uint)i), i));

        if (parameters.Any(parameter => parameter.CType is null))
            return;

        // 按值使用的保留名记录不能跨 FFI：aarch64 Linux 上 `va_list` 规范化为 `std::__va_list`，
        // 它只是内建可变参数列表的实现细节，shim 里写出这个名字根本不存在可见类型
        // （"`__va_list` in namespace `std` does not name a type"）。判据按名字形态，
        // 不逐个枚举具体类型：新出现的同类内建记录同样会被拦下
        if (IsReservedIdentifierRecord(declaration.ResultType)
            || parameters.Any(parameter => IsReservedIdentifierRecord(parameter.Canonical)))
        {
            return;
        }

        // 按值使用的记录类型必须在**本翻译单元内**有完整定义：只前置声明的类型可以合法地作为
        // 不透明句柄（指针）出现，但按值传参/返回都要复制对象，C++ 侧只能报「无法从 X 转换为 X」
        // （qnetworkinterface.h 只前置声明了 QDeadlineTimer，QNetworkAddressEntry::setAddressLifetime
        // 实测 C2664）。完整性取决于本 TU 包含了哪些头文件，因此只能在发现阶段按当前 TU 判定。
        if (UsesIncompleteValueRecord(declaration, role))
            return;

        string symbol = UniqueSymbol(BuildSymbol(baseName, parameters));

        // 按值返回的不可绑定记录类型不能映射成 cpp_shim_X*：C++ 侧 return 的是值本身，
        // 塞进指针返回位会报 C2440（Qt Core 实测 100 条，例如 QPropertyBindingError、QBindable<...>）
        if (role is not (ShimRole.New or ShimRole.Finalize) && IsUnbindableValueReturn(declaration.ResultType))
            return;

        // 构造函数对外始终返回句柄指针；析构返回 void；其余按原生返回值映射
        string returnCType = role switch
        {
            ShimRole.New => owner!.HandleName + "*",
            ShimRole.Finalize => "void",
            _ => ReturnCType(declaration.ResultType, handleFallback: null) ?? "void",
        };
        // 是否为空返回必须以**最终 C 侧返回类型**为准，不能另看原生类型：
        // 两者不同源时函数体会走 `return <expr>;`，而 C 侧声明是 void（C2562，QMap::firstKey 实测）
        bool returnsVoid = returnCType is "void";
        bool returnsEnum = role is not (ShimRole.New or ShimRole.Finalize)
            && Canonical(declaration.ResultType).kind is CXTypeKind.CXType_Enum;

        // char16_t*/char32_t* 在 C 侧是 uint16_t*/uint32_t*：目标类型不同的两个指针互不兼容，
        // 返回时必须显式转换（QStringDecoder::appendToBuffer 实测 C2440）
        bool returnsWideCharPointer = role is not (ShimRole.New or ShimRole.Finalize)
            && Canonical(declaration.ResultType) is { kind: CXTypeKind.CXType_Pointer } resultPointer
            && Canonical(resultPointer.PointeeType).kind
                is CXTypeKind.CXType_Char16 or CXTypeKind.CXType_Char32;

        // 返回位一致性校验：C 侧返回类型必须能承接 C++ 的实际返回值。
        // 不满足就不生成该导出——宁可少一个绑定，也不要产出编译不过的产物（C2440）
        if (role is not (ShimRole.New or ShimRole.Finalize)
            && IsInconsistentReturn(declaration.ResultType, returnCType))
        {
            return;
        }

        // 自由函数若是函数模板的显式特化，调用处必须显式写出模板实参
        string? templateSuffix = null;
        if (role is ShimRole.Free
            && !TryBuildTemplateArgumentSuffix(declaration, out templateSuffix))
        {
            return;
        }

        // 原生返回非 void、C 侧却映射不出返回类型（退化成 void）时整条不生成：
        // 这种导出既拿不到返回值，又会让函数体写成「void 函数却 return 了值」
        if (returnsVoid
            && role is not (ShimRole.New or ShimRole.Finalize)
            && Canonical(declaration.ResultType).kind is not CXTypeKind.CXType_Void)
        {
            return;
        }

        ShimFunctionInfo function = role switch
        {
            ShimRole.Method => new(
                owner,
                role,
                parameters,
                symbol,
                returnCType,
                declaration.Spelling.ToString(),
                returnsVoid,
                null)
            {
                ReturnsEnum = returnsEnum,
                ReturnsWideCharPointer = returnsWideCharPointer,
                ValueReturnCppType = TryGetValueReturnCppType(declaration.ResultType),
            },
            ShimRole.Free => new(
                owner,
                role,
                parameters,
                symbol,
                returnCType,
                null,
                returnsVoid,
                QualifiedName(declaration))
            {
                ReturnsEnum = returnsEnum,
                ReturnsWideCharPointer = returnsWideCharPointer,
                TemplateArgumentSuffix = templateSuffix,
                ValueReturnCppType = TryGetValueReturnCppType(declaration.ResultType),
            },
            _ => new(owner, role, parameters, symbol, returnCType, null, returnsVoid, null),
        };

        Functions.Add(function);
        owner?.Functions.Add(function);
    }

    protected virtual ShimParameterInfo BuildParameter(CXCursor argument, int index)
    {
        var canonical = Canonical(argument.Type);
        string name = argument.Spelling.ToString() is { Length: > 0 } spelling
            ? ToIdentifier(spelling)
            : "arg" + index.ToString(CultureInfo.InvariantCulture);

        string? cType = ParameterCType(canonical, indirect: false);
        string cppType = CppTypeOf(canonical);

        // 不可见/不可绑定的值位或引用位形参无法安全降级，以 null 表示「这条导出不能生成」
        if (cType is null)
            return new(name, canonical, ParameterSuffix(canonical), null, cppType, name);

        return new(name, canonical, ParameterSuffix(canonical), cType, cppType, BuildToCppExpression(name, canonical, cType, cppType));
    }

    /// <summary>
    /// 记录类型能否被拷贝构造：显式删除或不可访问的拷贝构造都算不可拷贝。
    /// </summary>
    /// <remarks>
    /// 只移类型（<c>std::unique_ptr&lt;QAbstractVideoBuffer&gt;</c>）按值传参时，解引用得到的是左值，
    /// C++ 会去调**已删除**的拷贝构造（C2280），必须由调用方显式转成右值来触发移动。
    /// 没有完整定义的记录不做判断：完整性由 <see cref="IsIncompleteValueRecord"/> 在别处拦截。
    /// </remarks>
    private static bool IsCopyConstructible(CXType type)
    {
        var shape = Canonical(type);
        if (shape.kind is not CXTypeKind.CXType_Record)
            return true;

        var definition = shape.Declaration.Definition;
        if (definition.IsNull)
            return true;

        int count = definition.NumCtors;
        for (int i = 0; i < count; i++)
        {
            var ctor = definition.GetCtor((uint)i);
            if (!ctor.CXXConstructor_IsCopyConstructor)
                continue;

            if (ctor.IsDeleted)
                return false;

            return ctor.CXXAccessSpecifier is CX_CXXAccessSpecifier.CX_CXXPublic
                or CX_CXXAccessSpecifier.CX_CXXInvalidAccessSpecifier;
        }

        // 没有声明拷贝构造时编译器会生成隐式版本
        return true;
    }

    /// <summary>
    /// 把 C 形参还原成 C++ 调用实参的默认表达式；派生类可覆盖以插入框架特有的转换。
    /// </summary>
    protected virtual string BuildToCppExpression(string name, CXType canonical, string cType, string cppType)
        => canonical.kind switch
        {
            CXTypeKind.CXType_LValueReference
                => "*reinterpret_cast<" + cppType + "*>(" + name + ")",
            // 右值引用形参不能由左值实参绑定（explicit QString(DataPointer&&) 实测 C2665）：
            // 解引用得到左值，必须显式转回右值引用
            CXTypeKind.CXType_RValueReference
                => "static_cast<" + cppType + "&&>(*reinterpret_cast<" + cppType + "*>(" + name + "))",
            CXTypeKind.CXType_Record
                => IsCopyConstructible(canonical)
                    ? "*reinterpret_cast<" + cppType + "*>(" + name + ")"
                    // 不可拷贝的记录（std::unique_ptr 等只移类型）按值传参时必须显式转成右值，
                    // 否则解引用得到左值，C++ 去调**已删除**的拷贝构造（QVideoFrame 实测 C2280）
                    : "static_cast<" + cppType + "&&>(*reinterpret_cast<" + cppType + "*>(" + name + "))",
            CXTypeKind.CXType_Enum
                => "static_cast<" + cppType + ">(" + name + ")",
            // 指针形参的 cppType 已包含完整指针层级，这里原样强转，不能再补 *
            CXTypeKind.CXType_Pointer when cType is "void*"
                => "static_cast<" + cppType + ">(" + name + ")",
            CXTypeKind.CXType_Pointer
                => "reinterpret_cast<" + cppType + ">(" + name + ")",
            // 标量形参一律按声明类型显式转换：C 侧用定宽类型（int64_t/uint64_t），
            // 在 LP64 上与 Qt 的 qlonglong/quint64 不是同一类型，直接传左值会让
            // 重载集合整体变成 ambiguous（QRandomGenerator::bounded 实测）
            CXTypeKind.CXType_Bool
                or CXTypeKind.CXType_Char_S
                or CXTypeKind.CXType_Char_U
                or CXTypeKind.CXType_Char16
                or CXTypeKind.CXType_Char32
                or CXTypeKind.CXType_SChar
                or CXTypeKind.CXType_UChar
                or CXTypeKind.CXType_Short
                or CXTypeKind.CXType_UShort
                or CXTypeKind.CXType_Int
                or CXTypeKind.CXType_UInt
                or CXTypeKind.CXType_Long
                or CXTypeKind.CXType_ULong
                or CXTypeKind.CXType_LongLong
                or CXTypeKind.CXType_ULongLong
                or CXTypeKind.CXType_Float
                or CXTypeKind.CXType_Double
                => "static_cast<" + cppType + ">(" + name + ")",
            _ => name,
        };

    /// <summary>
    /// C++ 侧的类型文本，用于在 shim 实现里把 C 值强转回真实类型。
    /// </summary>
    /// <remarks>
    /// 指针会保留目标类型的 <c>const</c> 与 <c>volatile</c> 限定，
    /// 否则还原出来的指针无法传给只接受只读指针的 C++ 成员函数。
    /// </remarks>
    protected virtual string CppTypeOf(CXType canonical)
        => canonical.kind switch
        {
            CXTypeKind.CXType_Bool => "bool",
            // C 侧 char 映射为 char，C++ 还原时同样用 char，避免与只接受 char* 的接口不兼容
            CXTypeKind.CXType_Char_S or CXTypeKind.CXType_Char_U => "char",
            // char16_t/char32_t 是定宽字符类型，C 侧映射成 uint16_t/uint32_t；
            // 这里缺映射会让还原表达式退化成 int*（QStringDecoder::appendToBuffer 实测 C2665）
            CXTypeKind.CXType_Char16 => "char16_t",
            CXTypeKind.CXType_Char32 => "char32_t",
            CXTypeKind.CXType_SChar => "signed char",
            CXTypeKind.CXType_UChar => "unsigned char",
            CXTypeKind.CXType_Short => "short",
            CXTypeKind.CXType_UShort => "unsigned short",
            CXTypeKind.CXType_Int => "int",
            CXTypeKind.CXType_UInt => "unsigned int",
            CXTypeKind.CXType_Long => "long",
            CXTypeKind.CXType_ULong => "unsigned long",
            CXTypeKind.CXType_LongLong => "long long",
            CXTypeKind.CXType_ULongLong => "unsigned long long",
            CXTypeKind.CXType_Float => "float",
            CXTypeKind.CXType_Double => "double",
            CXTypeKind.CXType_Record => RecordCppName(canonical),
            CXTypeKind.CXType_Enum => QualifiedName(canonical.Declaration),
            CXTypeKind.CXType_Pointer => CppPointeeOf(canonical) + "*",
            CXTypeKind.CXType_LValueReference or CXTypeKind.CXType_RValueReference
                => CppPointeeOf(canonical),
            _ => "int",
        };

    /// <summary>
    /// 指针或引用的目标类型文本。
    /// </summary>
    protected virtual string CppPointeeOf(CXType canonical)
    {
        var pointee = Canonical(canonical.PointeeType);
        string qualifier = QualifierPrefix(pointee);
        if (pointee.kind is CXTypeKind.CXType_Void)
            return qualifier + "void";

        if (pointee.kind is CXTypeKind.CXType_Record)
            return qualifier + RecordCppName(pointee);

        if (pointee.kind is CXTypeKind.CXType_Enum)
            return qualifier + QualifiedName(pointee.Declaration);

        return qualifier + CppTypeOf(pointee);
    }

    /// <summary>
    /// 记录类型的 C++ 完整拼写：模板实例必须带参数列表。
    /// </summary>
    /// <remarks>
    /// <c>QualifiedName</c> 只沿语义父级拼名字，模板实例会退化成裸模板名
    /// （<c>QFlags</c>、<c>std::chrono::duration</c>），在 C++ 侧直接报 C2955。
    /// 因此优先采用 libclang 给的完整拼写；只有在拼写缺失时才回退到限定名。
    /// **拼写里可能已经带 <c>const</c> 限定**（libclang 的 <c>Type.Spelling</c> 含限定符），
    /// 因此这里剥离掉前导 <c>const</c>/<c>volatile</c>，限定符统一由调用方
    /// （<see cref="QualifierPrefix"/>）决定，避免输出 <c>const const T</c>（duplicate 'const'）。
    /// </remarks>
    private static string RecordCppName(CXType type)
    {
        string spelling = type.Spelling.ToString();
        var declaration = type.Declaration;
        string qualifiedName = declaration.IsNull ? "" : QualifiedName(declaration);
        string strippedSpelling = StripQualifiers(spelling);
        string declarationSpelling = declaration.IsNull
            ? ""
            : StripQualifiers(declaration.Type.Spelling.ToString());

        // libclang 对嵌套记录的规范类型有时只保留短名（例如 Connection），
        // 但生成的 shim 位于全局命名空间，必须写成 QMetaObject::Connection。
        // 模板实例的完整拼写包含实参列表，不能用声明名替换（例如 QFlags<T>）。
        // 模板嵌套类型的 QualifiedName 会丢掉外层模板实参（例如
        // QList<QEventPoint>::const_iterator → QList::const_iterator），
        // 而声明类型的拼写仍保留完整限定名。
        if (declarationSpelling.Contains(">::", StringComparison.Ordinal))
            return declarationSpelling;

        if (!strippedSpelling.Contains('<', StringComparison.Ordinal) && qualifiedName.Contains("::", StringComparison.Ordinal))
        {
            return qualifiedName;
        }

        if (strippedSpelling.Length is not 0)
            return strippedSpelling;

        return qualifiedName.Length is not 0 ? qualifiedName : "void";
    }

    /// <summary>
    /// 去掉类型拼写开头的 <c>const</c> / <c>volatile</c> 限定词。
    /// </summary>
    private static string StripQualifiers(string spelling)
    {
        var current = spelling.AsSpan().TrimStart();
        bool stripped = true;
        while (stripped)
        {
            stripped = false;
            foreach (string qualifier in (string[])["const ", "volatile "])
            {
                if (!current.StartsWith(qualifier, StringComparison.Ordinal))
                    continue;

                current = current[qualifier.Length..].TrimStart();
                stripped = true;
            }
        }

        return current.Length == spelling.Length ? spelling : current.ToString();
    }

    /// <summary>
    /// 类型对调用方是否可见：沿 typedef/指针/引用剥壳，并递归检查记录声明及其模板实参。
    /// </summary>
    /// <remarks>
    /// 可见性问题会经三条**间接路径**进入产物，只查「登记的类型」远远不够：
    /// ① 模板实参含不可见类型（<c>QTaggedPointer&lt;_, QLibrary::LoadStatusTag&gt;</c>，LoadStatusTag 是 private enum）；
    /// ② 成员签名里直接出现的不可见嵌套类（<c>QList&lt;QObject*&gt;::DisableRValueRefs</c>）；
    /// ③ 上面两类经 typedef 间接引用。任一命中都应在 C++ 侧触发 C2248，因此必须在拼写入口统一拦截。
    /// </remarks>
    private static bool IsTypeVisible(CXType type, int depth = 0)
    {
        if (depth > 8)
            return false;

        var shape = Canonical(type);
        switch (shape.kind)
        {
            case CXTypeKind.CXType_Pointer:
            case CXTypeKind.CXType_LValueReference:
            case CXTypeKind.CXType_RValueReference:
            case CXTypeKind.CXType_ConstantArray:
            case CXTypeKind.CXType_IncompleteArray:
                return IsTypeVisible(shape.PointeeType, depth + 1)
                    || IsTypeVisible(shape.ArrayElementType, depth + 1);

            case CXTypeKind.CXType_Record:
                {
                    var declaration = shape.Declaration;
                    if (declaration.IsNull)
                        return true;

                    if (!IsTypeVisibleAtCursor(declaration))
                        return false;

                    // 模板实参同样可能含不可见类型（private enum 等），必须递归检查
                    int argumentCount = shape.NumTemplateArguments;
                    for (int i = 0; i < argumentCount; i++)
                    {
                        var argument = shape.GetTemplateArgument((uint)i).AsType;
                        if (argument.kind is CXTypeKind.CXType_Invalid)
                            continue;

                        if (!IsTypeVisible(argument, depth + 1))
                            return false;
                    }

                    return true;
                }

            // enum 也可以是 private/protected 的嵌套声明（QLibrary::LoadStatusTag 就是 private enum），
            // 此前只判 Record，enum 落到 default 直接放行，导致它作为模板实参时漏网
            case CXTypeKind.CXType_Enum:
                {
                    var declaration = shape.Declaration;
                    if (declaration.IsNull)
                        return true;

                    return IsTypeVisibleAtCursor(declaration);
                }

            default:
                return true;
        }
    }

    /// <summary>
    /// 声明本身对调用方是否可见（命名空间作用域或 public 区）。
    /// </summary>
    /// <remarks>
    /// <see cref="IsTypeVisible"/> 是纯静态判定，无法访问派生类的 <see cref="IsVisibleToCaller"/> 覆盖，
    /// 因此这里给出等价的基础判定；框架特化若需要更严格的规则，应同步该方法。
    /// **enum 的访问级别要沿 <c>SemanticParent</c> 查**：libclang 对 enum 声明本身常返回
    /// <c>CX_CXXInvalidAccessSpecifier</c>（QLibrary::LoadStatusTag 就是这样漏网的），
    /// 必须回到所属类里扫描兄弟声明，找到它前面最近的那个访问说明符。
    /// </remarks>
    private static bool IsTypeVisibleAtCursor(CXCursor declaration)
    {
        var own = declaration.CXXAccessSpecifier;
        if (own is not (CX_CXXAccessSpecifier.CX_CXXInvalidAccessSpecifier
            or CX_CXXAccessSpecifier.CX_CXXPublic))
        {
            return false;
        }

        if (own is CX_CXXAccessSpecifier.CX_CXXPublic)
            return true;

        // 声明自身没带访问说明符：若它是嵌套声明，回到父级扫描访问段
        return IsNestedInPublicSection(declaration);
    }

    /// <summary>
    /// 嵌套声明是否位于所属类的 public 段。
    /// </summary>
    /// <remarks>
    /// clang 把访问说明符作为独立子节点序列化（<c>CXCursor_CXXAccessSpecifier</c>），
    /// 因此按声明顺序线性扫描父级 children，记录「最近一个访问说明符」，到目标声明为止。
    /// </remarks>
    private static bool IsNestedInPublicSection(CXCursor declaration)
    {
        var parent = declaration.SemanticParent;
        if (parent.IsNull || parent.kind is CXCursorKind.CXCursor_TranslationUnit)
            return true;

        // 类模板的成员挂在模板声明下，再往上找一层
        if (parent.kind is CXCursorKind.CXCursor_ClassTemplate
            or CXCursorKind.CXCursor_ClassTemplatePartialSpecialization)
        {
            var owner = parent.SemanticParent;
            if (!owner.IsNull && owner.kind is not CXCursorKind.CXCursor_TranslationUnit)
                parent = owner;
        }

        var current = parent.kind is CXCursorKind.CXCursor_ClassDecl
            ? CX_CXXAccessSpecifier.CX_CXXPrivate
            : CX_CXXAccessSpecifier.CX_CXXPublic;

        int count = parent.NumChildren;
        for (int i = 0; i < count; i++)
        {
            var child = parent.GetChild((uint)i);
            if (child.kind is CXCursorKind.CXCursor_CXXAccessSpecifier)
            {
                current = child.CXXAccessSpecifier;
                continue;
            }

            if (child.CanonicalCursor.Hash == declaration.CanonicalCursor.Hash)
                return current is CX_CXXAccessSpecifier.CX_CXXPublic;
        }

        // 找不到目标声明时按未匹配处理（保守视为不可见由调用方决定）
        return current is CX_CXXAccessSpecifier.CX_CXXPublic;
    }

    /// <summary>
    /// 目标类型的 <c>const</c> 限定前缀。
    /// </summary>
    private static string QualifierPrefix(CXType type)
        => type.IsConstQualified ? "const " : "";

    /// <summary>
    /// 重载标记：它之后的部分是「参数类型后缀」，之前的才是逻辑成员名。
    /// </summary>
    /// <remarks>
    /// C 导出不能重载，同名成员只能靠后缀区分；C# 侧要生成真正的重载，就必须知道后缀从哪开始。
    /// 标记用双下划线包起来，既在符号名里一眼可辨，也不会和普通成员名混淆。
    /// </remarks>
    internal const string OverloadMarker = "__overload__";

    /// <summary>
    /// 重载后缀：参数类别字母拼接，前面加上重载标记。
    /// </summary>
    protected static string BuildSymbol(string baseName, List<ShimParameterInfo> parameters)
    {
        if (parameters.Count is 0)
            return baseName;

        string suffix = string.Concat(parameters.Select(parameter => parameter.Suffix));
        return baseName + OverloadMarker + suffix;
    }

    protected virtual string ParameterSuffix(CXType canonical)
        => canonical.kind switch
        {
            CXTypeKind.CXType_Pointer => "p",
            CXTypeKind.CXType_LValueReference or CXTypeKind.CXType_RValueReference => "r",
            CXTypeKind.CXType_Bool => "b",
            CXTypeKind.CXType_Char_S or CXTypeKind.CXType_Char_U or CXTypeKind.CXType_SChar
                or CXTypeKind.CXType_UChar => "c",
            CXTypeKind.CXType_Short or CXTypeKind.CXType_UShort => "h",
            CXTypeKind.CXType_Int or CXTypeKind.CXType_UInt => "i",
            CXTypeKind.CXType_Long or CXTypeKind.CXType_ULong => "l",
            CXTypeKind.CXType_LongLong or CXTypeKind.CXType_ULongLong => "ll",
            CXTypeKind.CXType_Float => "f",
            CXTypeKind.CXType_Double => "d",
            CXTypeKind.CXType_Record => "o",
            CXTypeKind.CXType_Enum => "e",
            _ => "x",
        };

    /// <summary>
    /// 记录类型的 C 指针文本；未实例化模板等无合法 C 侧名称的情形降级为 <c>void*</c>。
    /// </summary>
    private string? HandlePointerOrNull(CXCursor declaration, string suffix)
    {
        string? handle = ResolveHandleName(declaration);
        if (handle is null)
            return "void" + suffix;

        return handle + suffix;
    }

    /// <summary>
    /// 参数对应的 C 类型文本；返回 null 表示该类型无法桥接到 C。
    /// </summary>
    protected virtual string? ParameterCType(CXType canonical, bool indirect)
    {
        // 不可见类型的降级必须**按位置区分**（降级规则表）：
        //   指针形参   → void* 合法可用
        //   引用形参   → 返回 null（不生成该导出）：降 void* 会让实参生成仍按引用解引用，产生 `*void`
        //   按值形参   → 返回 null（不生成该导出）：绝不能写 `void`，`void p3` 永远非法（C2860）
        if (!IsTypeVisible(canonical))
            return canonical.kind is CXTypeKind.CXType_Pointer ? "void*" : null;

        switch (canonical.kind)
        {
            case CXTypeKind.CXType_Pointer:
                {
                    var pointee = Canonical(canonical.PointeeType);
                    if (pointee.kind is CXTypeKind.CXType_Void)
                        return "void*";

                    // 指针形参按真实句柄类型写（cpp_shim_QString*），不抹成 void*：
                    // C 侧本来就是具名指针类型，托管侧因此能映射成对应句柄而不是 nint
                    if (pointee.kind is CXTypeKind.CXType_Record)
                        return HandlePointerOrNull(pointee.Declaration, indirect ? "**" : "*");

                    string? scalar = ScalarCType(pointee);
                    return scalar is null ? null : scalar + "*";
                }

            case CXTypeKind.CXType_LValueReference:
            case CXTypeKind.CXType_RValueReference:
                {
                    // 引用在 C 侧一律降级为指针，实现里再解引用；指针类型同样按真实句柄写，
                    // 不写 void*——否则托管侧的形参会退化成 nint，调用方还得自己转指针
                    var pointee = Canonical(canonical.PointeeType);
                    if (pointee.kind is CXTypeKind.CXType_Record)
                        return HandlePointerOrNull(pointee.Declaration, indirect ? "**" : "*");

                    string? scalar = ScalarCType(pointee);
                    return scalar is null ? null : scalar + "*";
                }

            case CXTypeKind.CXType_Record:
                return indirect
                    ? HandlePointerOrNull(canonical.Declaration, "**")
                    : HandlePointerOrNull(canonical.Declaration, "*");

            case CXTypeKind.CXType_Enum:
                return "int32_t";

            default:
                return ScalarCType(canonical);
        }
    }

    /// <summary>
    /// 标量类型对应的 C 文本；用户自定义类型返回 <c>null</c>（拼不出合法 C 指针）。
    /// </summary>
    /// <remarks>
    /// 以 <see cref="ScalarCType"/> 为唯一事实来源，避免「支持哪些标量」出现两份互不一致的白名单——
    /// <c>char16_t</c>/<c>char32_t</c> 曾只在 <see cref="ScalarCType"/> 里列过，
    /// 导致 <c>QChar::unicode</c> 被当成非标量、返回位多拼一层指针（C2440）。
    /// 仅额外排除 <c>void</c>（它不是可以作为返回值的标量）。
    /// </remarks>
    private string? ScalarCTypeOrNull(CXType type)
    {
        var canonical = Canonical(type);
        if (canonical.kind is CXTypeKind.CXType_Void)
            return null;

        return ScalarCType(canonical);
    }

    protected virtual string? ScalarCType(CXType canonical)
        => canonical.kind switch
        {
            CXTypeKind.CXType_Void => "void",
            CXTypeKind.CXType_Bool => "bool",
            // char 在 C 侧用 char，便于与 UTF-8 字符串 marshaller 对应
            CXTypeKind.CXType_Char_S or CXTypeKind.CXType_Char_U => "char",
            // Qt 的 QChar::unicode() 返回 char16_t，必须映射成定宽整型，否则返回位会退化成 void（C2562）
            CXTypeKind.CXType_Char16 => "uint16_t",
            CXTypeKind.CXType_Char32 => "uint32_t",
            CXTypeKind.CXType_SChar => "int8_t",
            CXTypeKind.CXType_UChar => "uint8_t",
            CXTypeKind.CXType_UShort => "uint16_t",
            CXTypeKind.CXType_Short => "int16_t",
            CXTypeKind.CXType_Int => "int32_t",
            CXTypeKind.CXType_UInt => "uint32_t",
            CXTypeKind.CXType_Long or CXTypeKind.CXType_LongLong => "int64_t",
            CXTypeKind.CXType_ULong or CXTypeKind.CXType_ULongLong => "uint64_t",
            CXTypeKind.CXType_Float => "float",
            CXTypeKind.CXType_Double => "double",
            _ => null,
        };

    /// <summary>
    /// 返回值能否桥接到 C。
    /// </summary>
    /// <remarks>
    /// 同样以 <see cref="ScalarCType"/> 为唯一事实来源，避免白名单遗漏：
    /// 任何能映射出标量 C 类型的原生类型都算支持，另外再放行指针、引用、记录、枚举。
    /// 之前这里单独列了一份标量清单，就漏掉了 <c>char16_t</c>/<c>char32_t</c>。
    /// </remarks>
    protected virtual bool IsSupportedReturn(CXType type)
    {
        var canonical = Canonical(type);
        if (canonical.kind is CXTypeKind.CXType_Void
            or CXTypeKind.CXType_Pointer
            or CXTypeKind.CXType_LValueReference
            or CXTypeKind.CXType_RValueReference
            or CXTypeKind.CXType_Record
            or CXTypeKind.CXType_Enum)
        {
            return true;
        }

        return ScalarCTypeOrNull(canonical) is not null;
    }

    /// <summary>
    /// 返回值的 C 类型文本；记录类型返回对应句柄指针，无法表达时返回 null。
    /// </summary>
    protected virtual string? ReturnCType(CXType resultType, string? handleFallback)
    {
        var result = Canonical(resultType);
        if (result.kind is CXTypeKind.CXType_Void)
            return "void";

        if (result.kind is CXTypeKind.CXType_Record)
        {
            // 按值返回的 record 一律不生成导出（C++ 侧返回的是对象本身），这里只服务剩余的指针语义场景；
            // 未实例化模板同样降级为 void*
            return HandlePointerOrNull(result.Declaration, "*");
        }

        if (result.kind is CXTypeKind.CXType_Enum)
            return "int32_t";

        // 标量必须在指针分支之前返回：否则形如 char16_t/ushort 的值返回会多拼一层 `*`
        // （QChar::unicode 曾因此生成 uint16_t*，C2440）
        if (ScalarCType(result) is { } scalarType)
            return scalarType;

        if (result.kind is CXTypeKind.CXType_Pointer
            or CXTypeKind.CXType_LValueReference
            or CXTypeKind.CXType_RValueReference)
        {
            return ParameterCType(result, indirect: false);
        }

        return handleFallback;
    }

    /// <summary>
    /// 返回值是否属于「无法安全桥接到 C」的记录类型（按值或以引用返回）。
    /// </summary>
    /// <remarks>
    /// shim 对记录类型一律用不透明句柄指针表达，而 C++ 侧 <c>return</c> 的是对象本身或引用，
    /// 塞进 <c>cpp_shim_X*</c> / <c>void*</c> 返回位都会报 C2440。
    /// C 侧既没有这些类型的完整定义，也无法安全地把它当成句柄长期持有，因此一律不生成导出。
    /// 必须**剥开引用**再看内层类型：Qt 常常 <c>QByteArray&amp;</c>、<c>QAnyStringView&amp;</c> 这样按引用返回，
    /// canonical kind 会是 <c>LValueReference</c> 而不是 <c>Record</c>，只判 Record 会全部漏网。
    /// 指针返回不受影响（它本来就是句柄语义）。
    /// </remarks>
    private static bool IsUnbindableValueReturn(CXType resultType)
    {
        var shape = PeelReference(Canonical(resultType));
        if (shape.kind is not CXTypeKind.CXType_Record)
            return false;

        var decl = shape.Declaration;
        if (decl.IsNull || decl.Definition.IsNull || decl.CXXRecord_IsAbstract || IsIteratorLikeType(decl))
            return true;

        string declName = decl.Spelling.ToString();
        if (declName is "QMutex" or "QBasicMutex" or "QRecursiveMutex" or "QBrushDataPtr"
            || RecordCppName(shape) is "QInputMethodEvent::Attribute"
            || RecordCppName(shape).Contains("unique_ptr", StringComparison.Ordinal))
        {
            return true;
        }

        if (HasIncompleteTemplateArgument(shape))
            return true;

        bool blocked = false;
        VisitChildren(decl.Definition, cursor =>
        {
            if (cursor.kind is CXCursorKind.CXCursor_Constructor && cursor.CXXConstructor_IsCopyConstructor)
            {
                if (cursor.IsDeleted || cursor.CXXAccessSpecifier is not (CX_CXXAccessSpecifier.CX_CXXPublic or CX_CXXAccessSpecifier.CX_CXXInvalidAccessSpecifier))
                    blocked = true;

                return CXChildVisitResult.CXChildVisit_Break;
            }

            if (cursor.kind is CXCursorKind.CXCursor_FieldDecl)
            {
                var fieldType = Canonical(cursor.Type);
                if (fieldType.kind is CXTypeKind.CXType_Record
                    && fieldType.Declaration is { IsNull: false } fieldDecl
                    && fieldDecl.Spelling.ToString().Contains("unique_ptr", StringComparison.Ordinal))
                {
                    blocked = true;
                    return CXChildVisitResult.CXChildVisit_Break;
                }
            }

            return CXChildVisitResult.CXChildVisit_Continue;
        });

        return blocked;
    }

    private static string? TryGetValueReturnCppType(CXType resultType)
    {
        var shape = PeelReference(Canonical(resultType));
        return shape.kind is CXTypeKind.CXType_Record ? RecordCppName(shape) : null;
    }

    /// <summary>
    /// 剥掉引用限定（引用指向的目标类型）。
    /// </summary>
    protected static CXType PeelReference(CXType type)
    {
        var current = type;
        for (int guard = 0; guard < 8; guard++)
        {
            if (current.kind is not (CXTypeKind.CXType_LValueReference or CXTypeKind.CXType_RValueReference))
                return current;

            current = Canonical(current.PointeeType);
        }

        return current;
    }

    /// <summary>
    /// 名称表明是迭代器/哨兵/私有信号之类的「依附型」类型。
    /// </summary>
    private static bool IsIteratorLikeType(CXCursor declaration)
    {
        string name = declaration.Spelling.ToString();
        return name.Contains("iterator", StringComparison.OrdinalIgnoreCase)
            || name.Contains("const_iterator", StringComparison.OrdinalIgnoreCase)
            || name is "It" or "Sentinel" or "_Sentinel"
            || name.EndsWith("Iterator", StringComparison.Ordinal)
            || name.EndsWith("ConstIterator", StringComparison.Ordinal);
    }

    /// <summary>
    /// 引用/代理类型：容器或算法提供的临时视图，不能由调用方构造。
    /// </summary>
    /// <remarks>
    /// 判定组合「名字以 <c>Ref</c> / <c>PointerRef</c> 之类视图名结尾 + 没有用户声明的公开构造函数」。
    /// 代理类型通常不声明构造函数（隐含的默认构造在这种「只由容器产生」的视图上没有意义），
    /// 因此这里判断的是「是否有用户声明的构造」，而不是「能否默认构造」。
    /// </remarks>
    private static bool IsProxyType(CXCursor declaration)
    {
        string name = declaration.Spelling.ToString();
        bool nameSuggestsProxy = name.EndsWith("Ref", StringComparison.Ordinal)
            || name.EndsWith("Refs", StringComparison.Ordinal)
            || name.EndsWith("PointerRef", StringComparison.Ordinal);

        if (!nameSuggestsProxy)
            return false;

        return !HasUserDeclaredConstructor(declaration);
    }

    /// <summary>
    /// 记录类型是否声明了任何（非隐式、非删除的）构造函数。
    /// </summary>
    /// <summary>
    /// 记录类型是否在源码中声明了任何构造函数。
    /// </summary>
    /// <remarks>
    /// 不能依赖 <c>CXCursor.IsImplicit</c>：只有声明、没有定义的构造函数也会被 libclang 标记为 implicit
    /// （实测 <c>QRef(int);</c> → <c>implicit=True</c>）。改为按「有参数」或「有源码位置」判断用户声明：
    /// 隐式生成的默认构造既没有参数、也指向类声明所在行。
    /// </remarks>
    private static bool HasUserDeclaredConstructor(CXCursor definition)
    {
        int count = definition.NumCtors;
        for (int i = 0; i < count; i++)
        {
            var ctor = definition.GetCtor((uint)i);
            if (ctor.IsDeleted)
                continue;

            // 有参数的重载必然是用户显式声明的
            if (ctor.NumArguments is not 0)
                return true;

            // 无参情形：隐式默认构造的位置与类声明重合，用户声明的则另有独立的源码位置
            if (HasOwnSourceLocation(definition, ctor))
                return true;
        }

        return false;
    }

    /// <summary>
    /// 构造函数的源码位置是否与类声明不同（即确实是源码里写出来的）。
    /// </summary>
    private static bool HasOwnSourceLocation(CXCursor definition, CXCursor ctor)
    {
        definition.Location.GetExpansionLocation(out var definitionFile, out uint definitionLine, out _, out _);
        ctor.Location.GetExpansionLocation(out var ctorFile, out uint ctorLine, out _, out _);
        if (ctorLine is 0 || definitionLine is 0)
            return false;

        return ctorFile.Name.ToString() != definitionFile.Name.ToString() || ctorLine != definitionLine;
    }

    protected string UniqueSymbol(string name)
    {
        string candidate = name;
        int suffix = 1;
        while (!UsedSymbols.Add(candidate))
        {
            suffix++;
            candidate = name + "_" + suffix.ToString(CultureInfo.InvariantCulture);
        }

        return candidate;
    }

    // ---- 名称 ----

    /// <summary>
    /// C++ 限定名（命名空间与嵌套类型用 <c>::</c> 连接）。
    /// </summary>
    protected static string QualifiedName(CXCursor declaration)
    {
        List<string> parts = [];
        var current = declaration;
        for (int guard = 0; guard < 16; guard++)
        {
            string spelling = current.Spelling.ToString();
            if (spelling.Length is not 0)
                parts.Add(spelling);

            var parent = current.SemanticParent;
            if (parent.IsNull || parent.kind is CXCursorKind.CXCursor_TranslationUnit)
                break;

            current = parent;
        }

        return string.Join("::", Enumerable.Reverse(parts));
    }

    /// <summary>
    /// 把任意名称转成合法的 C 标识符。
    /// </summary>
    protected static string ToIdentifier(string name)
    {
        if (name.Length is 0)
            return "_";

        int prefix = char.IsDigit(name[0]) ? 1 : 0;
        return string.Create(name.Length + prefix, (name, prefix), static (span, state) =>
        {
            if (state.prefix is 1)
                span[0] = '_';

            for (int i = 0; i < state.name.Length; i++)
            {
                char character = state.name[i];
                span[i + state.prefix] = char.IsLetterOrDigit(character) || character is '_' ? character : '_';
            }
        });
    }

    // ---- 输出 ----

    /// <summary>
    /// 按导出上限把函数划分到若干共享库与源文件。
    /// </summary>
    /// <remarks>
    /// 第一个库的名称即 <see cref="ICppShimGeneratorOptions.NativeName"/>，后续库追加序号。
    /// </remarks>
    protected virtual List<ShimLibrary> PlanLibraries()
    {
        List<ShimLibrary> libraries = [];
        int libraryIndex = 0;
        int sourceIndex = 0;

        ShimLibrary? library = null;
        ShimSource? source = null;

        foreach (var function in Functions)
        {
            if (library is null || library.Functions.Count >= ShimOptions.MaxExportsPerLibrary)
            {
                libraryIndex++;
                string name = libraryIndex is 1
                    ? ShimOptions.NativeName
                    : ShimOptions.NativeName + "." + libraryIndex.ToString(CultureInfo.InvariantCulture);

                library = new ShimLibrary(name, libraryIndex);
                libraries.Add(library);
                sourceIndex = 0;
                source = null;
            }

            if (source is null || source.Functions.Count >= ShimOptions.MaxExportsPerSource)
            {
                sourceIndex++;
                source = new ShimSource(sourceIndex);
                library.Sources.Add(source);
            }

            source.Functions.Add(function);
            library.Functions.Add(function);
            function.Library = library.Name;
        }

        // 每个库至少要有一个翻译单元，否则 CMake 目标没有源文件
        if (libraries.Count is 0)
        {
            ShimLibrary primary = new(ShimOptions.NativeName, 1);
            primary.Sources.Add(new ShimSource(1));
            libraries.Add(primary);
        }

        return libraries;
    }

    /// <summary>
    /// 写出前的自检：直接扫描**待写出的文本**，不再依赖登记阶段的判定缓存。
    /// </summary>
    /// <remarks>
    /// 缓存判定曾经因为逻辑写反而整体失效（B5），因此这里的防线必须与判定无关：
    /// 只要实际写出的 `.cpp` 里出现 <c>new 裸模板名()</c> 或 <c>reinterpret_cast&lt;裸模板名*&gt;</c>，
    /// 就说明产物编译不过，直接让生成失败并列出类型名。
    /// 判据仍只依赖 AST/文本本身，不维护名字黑名单——逐个列举必然随版本漏网。
    /// </remarks>
    /// <summary>
    /// 写出前自检：函数体里不得出现「与形参同名的局部变量声明」。
    /// </summary>
    /// <remarks>
    /// <c>QMetaContainer::copyIterator(void* target, void* source)</c> 曾因固定的 <c>auto* target</c>
    /// 与形参重名而报 C2082。局部名现在由 <see cref="LocalSelfName"/> 动态避让，这里做兜底校验。
    /// 判据只看生成的文本，与任何 AST 判定无关。
    /// </remarks>
    private static void AssertGeneratedOutputs(string outputDirectory, IEnumerable<string> fileNames, HashSet<string> templateNames)
    {
        List<string> bareTemplateOffenders = [];
        List<string> shadowOffenders = [];
        List<string> identifierOffenders = [];

        foreach (string fileName in fileNames)
        {
            string fullPath = Path.Combine(outputDirectory, fileName);
            bool isCpp = fileName.EndsWith(".cpp", StringComparison.Ordinal);

            string? prevPrev = null;
            string? prev = null;

            foreach (string line in File.ReadLines(fullPath))
            {
                foreach (Match match in EmittedSymbolRegex.Matches(line))
                {
                    string symbol = match.Groups["symbol"].Value;
                    if (!IsValidIdentifier(symbol) && !identifierOffenders.Contains(symbol, StringComparer.Ordinal))
                        identifierOffenders.Add(symbol);
                }

                foreach (Match match in EmittedTypedefRegex.Matches(line))
                {
                    string name = match.Groups["name"].Value;
                    if (!IsValidIdentifier(name) && !identifierOffenders.Contains(name, StringComparer.Ordinal))
                        identifierOffenders.Add(name);
                }

                if (!isCpp)
                    continue;

                if (VoidParameterRegex.IsMatch(line))
                    throw new InvalidOperationException("生成的 shim 形参表中出现了 void 形参（C2860）：" + fileName);

                if (VoidDereferenceRegex.IsMatch(line))
                    throw new InvalidOperationException("生成的 shim 中出现对 void* 的解引用（C2100）：" + fileName);

                if (DuplicateConstRegex.IsMatch(line))
                    throw new InvalidOperationException("生成的 shim 中出现了重复的 const 限定（duplicate 'const'）：" + fileName);

                foreach (string templateName in templateNames)
                {
                    if (ContainsBareNameUsage(line.AsSpan(), templateName.AsSpan())
                        && !bareTemplateOffenders.Contains(templateName, StringComparer.Ordinal))
                    {
                        bareTemplateOffenders.Add(templateName);
                    }
                }

                if (prevPrev is not null && prev is "{")
                {
                    string window = string.Concat(prevPrev, "\n", prev, "\n", line);
                    foreach (Match match in LocalDeclarationRegex.Matches(window))
                    {
                        string localName = match.Groups["name"].Value;
                        string parameterList = match.Groups["params"].Value;
                        if (DeclaresParameter(parameterList, localName)
                            && !shadowOffenders.Contains(localName, StringComparer.Ordinal))
                        {
                            shadowOffenders.Add(localName);
                        }
                    }
                }

                prevPrev = prev;
                prev = line;
            }
        }

        if (bareTemplateOffenders.Count is not 0)
        {
            bareTemplateOffenders.Sort(StringComparer.Ordinal);
            throw new InvalidOperationException(
                "生成的 shim 中出现了未实例化的类模板名，C++ 侧无法编译：" + string.Join(", ", bareTemplateOffenders));
        }

        if (shadowOffenders.Count is not 0)
        {
            shadowOffenders.Sort(StringComparer.Ordinal);
            throw new InvalidOperationException(
                "生成的 shim 中出现了与形参同名的局部变量，C++ 侧无法编译：" + string.Join(", ", shadowOffenders));
        }

        if (identifierOffenders.Count is not 0)
        {
            identifierOffenders.Sort(StringComparer.Ordinal);
            throw new InvalidOperationException(
                "生成的 shim 中出现了非法的 C 标识符：" + string.Join(", ", identifierOffenders));
        }
    }

    /// <summary>
    /// 形参表里是否声明了指定名字（取每段最后一个以空格分隔的标识符）。
    /// </summary>
    private static bool DeclaresParameter(string parameterList, string name)
    {
        var span = parameterList.AsSpan();
        foreach (var range in span.Split(','))
        {
            var text = span[range].Trim();
            if (text.Length is 0 || text is "void")
                continue;

            int lastSpace = text.LastIndexOf(' ');
            var parameterName = lastSpace < 0 ? text : text[(lastSpace + 1)..];
            if (parameterName.SequenceEqual(name.AsSpan()))
                return true;
        }

        return false;
    }

    /// <summary>
    /// 函数定义头 + 紧随其后的函数体局部声明；分别捕获形参表与局部变量名。
    /// </summary>
    /// <remarks>
    /// 只匹配 <c>CPP_SHIM_CALL ... (形参表)</c> 后第一个花括号块内的 <c>auto* 名字</c> 声明，
    /// 这是本生成器唯一会写出的局部变量形态，因此不必做完整的 C++ 语法解析。
    /// </remarks>
    [GeneratedRegex(@"CPP_SHIM_CALL[^\r\n]*\((?<params>[^)]*)\)\s*\r?\n\{\s*\r?\n\s*auto\* (?<name>[A-Za-z_][A-Za-z0-9_]*)\s*=", RegexOptions.Compiled | RegexOptions.CultureInvariant)]
    private static partial Regex LocalDeclarationRegex { get; }

    /// <summary>
    /// 写出前自检：形参表不得出现 <c>void</c> 形参，且不得出现对 <c>void*</c> 的解引用。
    /// </summary>
    /// <remarks>
    /// 这两条都是**降级策略用错位置**留下的痕迹，实测都曾引出成片错误：
    /// ① <c>void p3</c> 在形参表里永远非法（C2860×32）；
    /// ② <c>*reinterpret_cast&lt;void*&gt;(x)</c> 是对 void 的解引用（C2100×5）。
    /// 只要出现就说明某处把「不可绑定的值/引用」错误地降成了 <c>void</c>/<c>void*</c>，
    /// 因此直接让生成失败，而不是产出编译不过的产物。
    /// </remarks>
    /// <summary>
    /// 形参表里的 <c>void</c> 形参（排除表示无参的 <c>(void)</c>）。
    /// </summary>
    [GeneratedRegex(@"\(\s*void\s*[A-Za-z_][A-Za-z0-9_]*\s*[,)]|,\s*void\s*[,)]|,\s*void\s+[A-Za-z_][A-Za-z0-9_]*\s*[,)]", RegexOptions.Compiled | RegexOptions.CultureInvariant)]
    private static partial Regex VoidParameterRegex { get; }

    /// <summary>
    /// 重复 <c>const</c>：<c>const const</c>，或 <c>const * const</c> / <c>const* const</c>。
    /// </summary>
    [GeneratedRegex(@"const\s+const|const\s*\*\s*const", RegexOptions.Compiled | RegexOptions.CultureInvariant)]
    private static partial Regex DuplicateConstRegex { get; }

    /// <summary>
    /// 标识符是否只含字母、数字与下划线，且不以数字开头。
    /// </summary>
    private static bool IsValidIdentifier(string name)
    {
        if (name.Length is 0)
            return false;

        if (name[0] is not ('_' or (>= 'A' and <= 'Z') or (>= 'a' and <= 'z')))
            return false;

        foreach (char character in name)
        {
            if (character is '_' or (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9'))
                continue;

            return false;
        }

        return true;
    }

    /// <summary>
    /// 函数定义/声明里 <c>CPP_SHIM_CALL</c> 之后的符号名。
    /// </summary>
    /// <remarks>
    /// 纯函数名形态（<c>CPP_SHIM_CALL 名字(...)</c>）。函数指针上下文里的 <c>*名字</c>
    /// 由 <see cref="EmittedTypedefRegex"/> 单独处理，这里用 <c>[^\s(*]+</c> 排除 <c>*</c>，
    /// 避免把 <c>*名字)</c> 当成非法标识符误报。
    /// </remarks>
    [GeneratedRegex(@"CPP_SHIM_CALL\s+(?<symbol>[^\s(\)\*]+)\s*\(", RegexOptions.Compiled | RegexOptions.CultureInvariant)]
    private static partial Regex EmittedSymbolRegex { get; }

    /// <summary>
    /// 回调 typedef 里被声明的类型名（<c>typedef void (CPP_SHIM_CALL *名字)(...)</c>）。
    /// </summary>
    /// <remarks>
    /// 名字前有 <c>*</c>（函数指针），必须把它排除在捕获组之外，否则会把 <c>*名字</c> 当成非法标识符误报。
    /// </remarks>
    [GeneratedRegex(@"typedef\s+void\s*\(\s*CPP_SHIM_CALL\s*(?:\*\s*)?(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*\)", RegexOptions.Compiled | RegexOptions.CultureInvariant)]
    private static partial Regex EmittedTypedefRegex { get; }

    /// <summary>
    /// 对 <c>void*</c> 结果的解引用：<c>*reinterpret_cast&lt;void*&gt;(...)</c>。
    /// </summary>
    [GeneratedRegex(@"\*\s*reinterpret_cast<void\s*\*>", RegexOptions.Compiled | RegexOptions.CultureInvariant)]
    private static partial Regex VoidDereferenceRegex { get; }

    /// <summary>
    /// 文本中是否存在对 <paramref name="name"/> 的裸用法（不带模板参数列表）。
    /// </summary>
    /// <remarks>
    /// 逐处定位名字出现位置，检查其后是否紧跟 <c>&lt;</c>：紧跟即合法实例化，跳过；
    /// 否则再检查紧跟的是 <c>(</c>、<c>*</c> 或 <c>::</c> 才算裸用法（避免把注释、字符串或更长标识符误判）。
    /// </remarks>
    private static bool ContainsBareNameUsage(ReadOnlySpan<char> content, ReadOnlySpan<char> name)
    {
        int offset = 0;
        while (offset < content.Length)
        {
            int relative = content[offset..].IndexOf(name, StringComparison.Ordinal);
            if (relative < 0)
                return false;

            int index = offset + relative;
            int after = index + name.Length;
            bool startsLongerIdentifier = after < content.Length
                && (char.IsLetterOrDigit(content[after]) || content[after] is '_');
            bool hasTemplateArguments = after < content.Length && content[after] is '<';

            if (!startsLongerIdentifier && !hasTemplateArguments && after < content.Length)
            {
                char next = content[after];
                if (next is '(' or '*' or ':')
                    return true;
            }

            offset = index + 1;
        }

        return false;
    }

    /// <summary>
    /// 登记阶段识别出的未实例化模板名（C++ 侧拼写，不含模板参数）。
    /// </summary>
    /// <remarks>
    /// 在翻译单元存活期间收集，供写出前的文本自检使用；不维护手写黑名单。
    /// </remarks>
    private HashSet<string> UninstantiatedTemplateNames()
    {
        HashSet<string> names = [with(StringComparer.Ordinal)];
        foreach (var type in Types)
        {
            if (IsUninstantiatedTemplateByCache(type))
                names.Add(type.CppName);
        }

        return names;
    }

    /// <summary>
    /// 依据登记时缓存的判定结果（输出阶段不能访问 cursor）。
    /// </summary>
    private static bool IsUninstantiatedTemplateByCache(ShimTypeInfo type)
        => type.IsUninstantiatedTemplate;

}
