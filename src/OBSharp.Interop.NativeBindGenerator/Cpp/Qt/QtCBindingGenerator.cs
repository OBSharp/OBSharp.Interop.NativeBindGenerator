using System.Globalization;
using System.Text;

using ClangSharp.Interop;

using Humanizer;

using OBSharp.Interop.NativeBindGenerator.C;

// 基类的嵌套类型（FunctionInfo、HostInfo 等）由 private protected 可见性守护，
// 只有派生类能拿到；这里的别名只是为了少写前缀，不影响可见性
using FunctionInfo = OBSharp.Interop.NativeBindGenerator.C.CBindingGenerator.FunctionInfo;
using HostInfo = OBSharp.Interop.NativeBindGenerator.C.CBindingGenerator.HostInfo;
using ParentGenerator = OBSharp.Interop.NativeBindGenerator.C.CBindingGenerator;

namespace OBSharp.Interop.NativeBindGenerator.Cpp.Qt;

/// <summary>
/// Qt 流程的 C# 绑定生成器：在通用绑定之上处理信号连接导出。
/// </summary>
/// <remarks>
/// 信号在 MOC 元对象里，shim 把它们导出成
/// <c>qt_shim_connection* cpp_shim_X_connect_y(cpp_shim_X* self, cpp_shim_X_y_callback callback, void* user)</c>；
/// 这类导出不能用「裸函数指针 + 用户数据」的通用封装表达，因此由本子类识别，
/// 并生成为「接收 <see cref="System.Action{T}"/>、返回连接句柄」的成员。
/// 连接句柄的释放函数是 <see cref="QtCBindingGeneratorOptions.DisconnectFunctionName"/>，
/// 它不带类前缀，因而还要额外的导出放行与句柄类内的导入声明。
/// </remarks>
public sealed class QtCBindingGenerator(QtCBindingGeneratorOptions options) : CBindingGenerator(options)
{
    /// <summary>
    /// 信号连接导出（返回句柄、接收回调与用户数据的函数）识别结果：键为原生符号名。
    /// </summary>
    /// <remarks>
    /// 键不能取游标哈希：同一声明在不同阶段经由不同的游标描述符取出时哈希并不一致，
    /// 识别结果与分析阶段就对不上；原生符号名在同一次生成里唯一且稳定。
    /// </remarks>
    private readonly Dictionary<string, ConnectionExport> _connectionExports = [with(StringComparer.Ordinal)];

    /// <summary>
    /// 连接句柄类名 → 导入方法名 → 导入声明源码。
    /// </summary>
    private readonly Dictionary<string, Dictionary<string, string>> _connectionHandleImports = [with(StringComparer.Ordinal)];

    /// <summary>
    /// 需要断开导入声明的连接句柄类名，导入写进该类的 <c>partial</c> 分片。
    /// </summary>
    private readonly HashSet<string> _connectionsNeedingDisconnect = [with(StringComparer.Ordinal)];

    /// <summary>
    /// 断开函数的分析结果：连接句柄的 <c>ReleaseHandle</c> 要调用它，但它本身不产生托管成员。
    /// </summary>
    private FunctionInfo? _disconnectFunction;

    /// <inheritdoc />
    private protected override void DiscoverExtensions(IEnumerable<CXCursor> functions)
    {
        foreach (CXCursor function in functions)
        {
            if (DiscoverConnection(function) is not { } connection)
                continue;

            // 注册表要在之后所有阶段可见：这里记下连接，成员生成与输出阶段都要用
            _connectionExports[connection.NativeName] = connection;
        }
    }

    /// <summary>
    /// 识别信号连接导出，并把它的句柄类型登记成「保管回调上下文」的包装类型。
    /// </summary>
    /// <remarks>
    /// 句柄类型 <c>qt_shim_connection</c> 只出现在签名里：必须先登记，返回值才映射成托管句柄；
    /// 登记时还不知道它是不是连接句柄，因此骨架按普通句柄写，识别成功后立即重写。
    /// </remarks>
    private ConnectionExport? DiscoverConnection(CXCursor function)
    {
        try
        {
            return DiscoverConnectionCore(function);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // 识别阶段先于类型与宿主建立，遇到意外的游标形态只应跳过这一条，不能拖垮整次生成
            Console.Error.WriteLine($"跳过信号连接 {function.Spelling}：{exception.GetType().Name}：{exception.Message}");
            return null;
        }
    }

    private ConnectionExport? DiscoverConnectionCore(CXCursor function)
    {
        if (function.NumArguments is not 3
            || function.Type.IsFunctionTypeVariadic
            || TryGetSignatureRecord(function.ResultType, out CXCursor handleRecord) is false)
        {
            return null;
        }

        // ① self：宿主对象指针，指向**本连接的宿主**；返回值的句柄类型与宿主是两回事，不能拿来互相比对。
        //    宿主在识别阶段可能还没登记，因此按「首参不是同一个句柄类型」判定。
        CXType selfRaw = ClangCollector.UnwrapType(function.GetArgument(0).Type);
        if (selfRaw.kind is not CXTypeKind.CXType_Pointer)
            return null;

        CXType selfPointee = ClangCollector.UnwrapType(selfRaw.PointeeType);
        uint handleKey = KeyOf(handleRecord);
        bool selfIsHandle = selfPointee.kind is CXTypeKind.CXType_Record
            && selfPointee.Declaration.IsNull is false
            && KeyOf(selfPointee.Declaration) == handleKey;
        if (selfIsHandle)
            return null;

        // ② 回调：C 函数指针，首参为用户数据、其余对应信号形参。
        //    导出层是生成器自己写的 `typedef void (CPP_SHIM_CALL *xxx_callback)(void* user, ...)`，
        //    但经过解析后拼写可能已经丢失 typedef 名（只剩 `void (void *, int, int)`），
        //    因此按「首参 void*、函数指针」的结构判定，不依赖任何名字。
        CXType callbackType = function.GetArgument(1).Type.CanonicalType;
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

        string callbackSpelling = callbackType.PointeeType.Spelling.ToString();

        // 回调形参按符号位置的规则映射：结构体、指针保持原生形态，不引入句柄封送
        List<CallbackParameter> callbackParameters = [];
        int argumentCount = callbackPointee.NumArgTypes;
        for (int i = 1; i < argumentCount; i++)
        {
            CXType type = callbackPointee.GetArgType((uint)i);
            MappedType mapped;
            try
            {
                mapped = MapExtensionType(type, TypeUsage.Nested);
            }
            catch (NotSupportedException ex)
            {
                // 回调签名不能缺项，任一形参无法映射时整条连接跳过
                Console.Error.WriteLine($"跳过信号连接 {callbackSpelling}：回调形参 {type.Spelling} 无法映射（{ex.Message}）");
                return null;
            }

            callbackParameters.Add(new CallbackParameter(mapped.Type, type.Spelling.ToString()));
        }

        // 句柄登记：返回值已解析成「签名引入的未定义记录」，此时把它登记成句柄宿主。
        // 它可能是第一个出现的对象，也可能已被别的导出引入，RegisterWrapperType 对两者都幂等
        string handleName = RegisterWrapperType(
            handleRecord,
            "_handle",
            EmitConnectionHandleType,
            out _);

        return new ConnectionExport(
            ResolveHost(name, out string remainder),
            EscapeIdentifier((remainder.Length is 0 ? TrimPrefix(name) : remainder).Pascalize()),
            name,
            callbackSpelling,
            callbackParameters)
        {
            HandleName = handleName,
            HandleKey = handleKey,
            HandleNativeName = NativeSpellingOf(handleKey),
        };
    }

    /// <inheritdoc />
    private protected override string? EmitExtensionMember(FunctionInfo info)
    {
        if (options.DisconnectFunctionName is { Length: > 0 } disconnectName)
            _disconnectFunction ??= FunctionNamed(disconnectName);

        if (_connectionExports.TryGetValue(info.NativeName, out ConnectionExport? connection) is false)
            return null;

        // 连接导出的首参是宿主、第二参是函数指针，按角色看会被判成 setter；
        // 基类在属性/访问器分流之前调用本扩展点，正是为了避免这一点
        string memberName = AllocateExtensionMemberName(info.Host, info.ManagedName);
        _connectionsNeedingDisconnect.Add(connection.HandleName);
        return EmitConnection(connection, info.Host, memberName, info.ImportName);
    }

    /// <inheritdoc />
    private protected override void WriteExtensionImports(string header)
    {
        // 断开函数在基类里按「句柄创建/释放关联函数」被跳过，没有托管成员；
        // 它的分析结果要到输出前才齐全（形参映射、库名、调用约定），因此在这里统一补导入
        if (_disconnectFunction is { } disconnect)
        {
            foreach (string handleName in _connectionsNeedingDisconnect)
                EmitReleaseImport(handleName, disconnect);
        }

        foreach (string handleName in _connectionsNeedingDisconnect.OrderBy(name => name, StringComparer.Ordinal))
        {
            Dictionary<string, string> imports = _connectionHandleImports.GetValueOrDefault(handleName) ?? [];
            WriteHostImportParts(
                handleName,
                header,
                imports.OrderBy(entry => entry.Key, StringComparer.Ordinal).Select(entry => entry.Value));
        }
    }

    /// <summary>
    /// 连接句柄骨架：<c>ReleaseHandle</c> 先断开原生连接，再解除回调上下文固定。
    /// </summary>
    private string EmitConnectionHandleType(string name, string nativeName)
        => EmitHandleType(
            name,
            nativeName,
            releaseFunc: EscapeIdentifierOrNull(options.DisconnectFunctionName),
            disconnectFunctionName: null,
            keepsCallbackContext: true);

    /// <summary>
    /// 为断开函数生成导入声明：句柄的 <c>ReleaseHandle</c> 要调用它，而它本身不产生托管成员。
    /// </summary>
    /// <remarks>
    /// 导入必须落在**连接句柄类**里，<c>ReleaseHandle</c> 就在那个类中；形参按原生指针声明，
    /// 因为 <c>ReleaseHandle</c> 手里只有 <c>handle</c> 值，走 SafeHandle 封送反而要把已释放的句柄再包一层。
    /// 连接句柄类的导入与托管成员分片写盘，因此这里记录到「连接句柄类名 → 导入声明」表，
    /// 由 <see cref="WriteExtensionImports"/> 统一落盘。
    /// </remarks>
    private void EmitReleaseImport(string handleName, FunctionInfo info)
    {
        if (_connectionHandleImports.TryGetValue(handleName, out Dictionary<string, string>? imports) is false)
        {
            imports = [with(StringComparer.Ordinal)];
            _connectionHandleImports.Add(handleName, imports);
        }

        if (imports.ContainsKey(info.ImportName))
            return;

        imports[info.ImportName] = BuildImportDeclaration(info, info.ImportName, "internal");
    }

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
    /// </list>
    /// 每条连接各自一个 <c>file</c> 级上下文类型，类型名带方法名，同一宿主上的多条连接因此不会互相覆盖；
    /// 宿主拆到多个文件时也不会重复定义。
    /// </remarks>
    private string EmitConnection(ConnectionExport connection, HostInfo hostInfo, string memberName, string importName)
    {
        List<CallbackParameter> parameters = connection.Parameters;
        using StringWriter writer = CreateWriter();

        string contextType = "_" + connection.HandleName + EscapeIdentifier(memberName) + "Context";
        string forwardName = contextType.TrimStart('_') + "Forward";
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
            forwardName,
            parameterDeclarations,
            argumentNames);

        // 上下文类型与异常上报入口登记到「文件级辅助声明」：由 CSharpWrapGenerator 写到宿主首个文件末尾
        using StringWriter appendage = CreateWriter();
        appendage.WriteLine();
        appendage.WriteLine("/// <summary>");
        appendage.Write("/// 原生 <c>");
        appendage.Write(XmlEscape(connection.NativeName));
        appendage.WriteLine("</c> 的回调上下文：持有托管回调，由连接句柄保管到连接释放为止。");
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
        appendage.WriteLine("/// 回调在原生栈上同步执行，异常既不能返回调用方，也绝不能抛回原生栈；这里只负责上报，不静默。");
        appendage.WriteLine("/// </remarks>");
        appendage.Write("file static class ");
        appendage.Write(contextType);
        appendage.WriteLine("ExceptionReporter");
        appendage.WriteLine("{");
        appendage.WriteLine("    public static void Report(Exception exception)");
        appendage.WriteLine("    {");
        appendage.WriteLine("        // 交给运行时按「未处理异常」处理：异常仍属托管执行流，由 AppDomain 兜底生效；");
        appendage.WriteLine("        // 这里不 await，因此不会把异常带回原生调用栈");
        appendage.WriteLine("        global::System.Threading.Tasks.Task.Run(() => throw exception);");
        appendage.WriteLine("    }");
        appendage.WriteLine("}");

        AddFileScopedDeclaration(hostInfo, contextType, appendage.ToString());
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
    /// 转发函数：取回上下文、调用托管回调，异常一律交给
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
        /// <summary>
        /// 连接所属的宿主（分析阶段解析出的那个，识别阶段可能只是占位）。
        /// </summary>
        public HostInfo Host { get; } = host;

        /// <summary>
        /// 托管成员名。
        /// </summary>
        public string MemberName { get; } = memberName;

        /// <summary>
        /// 原生符号名：导入声明的 <c>EntryPoint</c>。
        /// </summary>
        public string NativeName { get; } = nativeName;

        /// <summary>
        /// 回调 typedef 自身的拼写（只用于注释与诊断）。
        /// </summary>
        public string CallbackSpelling { get; } = callbackSpelling;

        /// <summary>
        /// 回调形参列表（不含用户数据）。
        /// </summary>
        public List<CallbackParameter> Parameters { get; } = parameters;

        /// <summary>
        /// 连接句柄的托管类型名：连接导出返回的包装类型。
        /// </summary>
        public required string HandleName { get; init; }

        /// <summary>
        /// 连接句柄的规范记录键：用来定位句柄宿主，导入声明必须写进这个宿主类。
        /// </summary>
        public required uint HandleKey { get; init; }

        /// <summary>
        /// 连接句柄的原生类型名（<c>qt_shim_connection</c>），生成代码只以注释形式提及。
        /// </summary>
        public required string HandleNativeName { get; init; }
    }
}
