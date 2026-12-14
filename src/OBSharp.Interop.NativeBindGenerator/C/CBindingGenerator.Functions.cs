using System.Globalization;

using ClangSharp.Interop;

using Humanizer;

using OBSharp.Interop.NativeBindGenerator.Wrap;

namespace OBSharp.Interop.NativeBindGenerator.C;

public partial class CBindingGenerator
{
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
            if (info.Parameters is [{ Mapped.Type: var valueType }] && IsPropertyType(valueType))
                return FunctionRole.Setter;

            return FunctionRole.Method;
        }

        return info.Parameters.Count is 0 && IsPropertyType(info.Return.Type)
            ? FunctionRole.Getter
            : FunctionRole.Method;
    }

    private static bool IsPropertyType(string type)
        => type is "string?" || IsValueType(type);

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

}
