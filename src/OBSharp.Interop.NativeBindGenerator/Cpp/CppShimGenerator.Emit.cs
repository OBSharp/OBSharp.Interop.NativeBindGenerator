using System.Globalization;

using ClangSharp.Interop;

namespace OBSharp.Interop.NativeBindGenerator.Cpp;

public partial class CppShimGenerator
{
    public virtual void WriteOutputs()
    {
        Directory.CreateDirectory(ShimOptions.NativeOutput.FullName);

        string headerName = ShimOptions.NativeName + ".h";
        string pchName = ShimOptions.NativeName + ".pch.h";
        string cmakeName = ShimOptions.NativeName + ".cmake";

        var libraries = PlanLibraries();

        string outputDirectory = ShimOptions.NativeOutput.FullName;
        WrittenFiles.Clear();

        void WriteGeneratedFile(string fileName, Action<TextWriter> write)
        {
            using var writer = CreateFileWriter(Path.Combine(outputDirectory, fileName));
            write(writer);
            WrittenFiles.Add(fileName);
        }

        WriteGeneratedFile(headerName, WriteHeader);
        WriteGeneratedFile(pchName, WritePch);
        WriteGeneratedFile(cmakeName, writer => WriteCMake(writer, libraries));

        foreach (var library in libraries)
        {
            foreach (var source in library.Sources)
            {
                string sourceFileName = SourceFileName(library, source, libraries.Count);
                WriteGeneratedFile(sourceFileName, writer => WriteSource(writer, library, source));
            }
        }

        // 导出符号 → 库名清单：CBindingGenerator 据此生成每个函数的 LibraryImport 库名
        WriteGeneratedFile(ShimOptions.LibraryManifestOutputName, writer => WriteLibraryManifest(writer, libraries));

        // 从磁盘逐行回读执行自检，避免在内存中驻留全部产物文本
        AssertGeneratedOutputs(outputDirectory, WrittenFiles, UninstantiatedTemplateNames());

        if (ShimOptions.WriteMarshaller)
            CppShimMarshal.WriteTo(outputDirectory);

        RemoveStaleOutputs([.. WrittenFiles, CppShimMarshal.FileName]);

        if (ShimOptions.Quiet)
            return;

        Console.WriteLine(
            $"C++ shim 生成了 {Functions.Count} 个导出、{Types.Count} 个类型、{libraries.Count} 个库。");
    }

    /// <summary>
    /// 源文件名：单库时用 <c>基名.序号.cpp</c>，多库时用 <c>基名.库序号.源序号.cpp</c>。
    /// </summary>
    /// <remarks>
    /// 多库时两段式命名可避免 <c>基名.2.cpp</c> 与 <c>基名.2.1.cpp</c> 这类难以分辨的组合。
    /// </remarks>
    protected virtual string SourceFileName(ShimLibrary library, ShimSource source, int libraryCount)
        => libraryCount is 1
            ? ShimOptions.NativeName + "." + source.Index.ToString(CultureInfo.InvariantCulture) + ".cpp"
            : ShimOptions.NativeName + "." + library.Index.ToString(CultureInfo.InvariantCulture)
                + "." + source.Index.ToString(CultureInfo.InvariantCulture) + ".cpp";

    /// <summary>
    /// CMake 清单里显式库列表的变量名：目标名转大写，非字母数字字符统一替换为下划线。
    /// </summary>
    /// <remarks>
    /// CMake 目标名允许 <c>.</c>（如 <c>OBSharp.Interop.Qt.Native</c>），但带点号的变量名在
    /// <c>${}</c> / <c>LISTS</c> 中容易与组件语法混淆，因此列表变量一律规范化成字母数字与下划线。
    /// </remarks>
    private string LibraryListVariableName()
    {
        const string suffix = "_LIBRARIES";
        return string.Create(ShimOptions.NativeName.Length + suffix.Length, ShimOptions.NativeName, static (span, name) =>
        {
            for (int i = 0; i < name.Length; i++)
            {
                char character = char.ToUpperInvariant(name[i]);
                span[i] = char.IsLetterOrDigit(character) ? character : '_';
            }

            suffix.AsSpan().CopyTo(span[name.Length..]);
        });
    }

    /// <summary>
    /// 写出导出符号到库名的映射清单，供 <see cref="C.CBindingGenerator"/> 使用。
    /// </summary>
    protected virtual void WriteLibraryManifest(TextWriter writer, List<ShimLibrary> libraries)
    {
        writer.WriteLine("# 导出符号 → 所属共享库；供 CBindingGenerator 生成 LibraryImport 库名。");
        writer.WriteLine("# 每行：<库名><TAB><符号>");
        writer.WriteLine();
        foreach (var library in libraries)
        {
            foreach (var function in library.Functions)
            {
                writer.Write(library.Name);
                writer.Write('\t');
                writer.WriteLine(function.Symbol);
            }
        }
    }

    /// <summary>
    /// 删除本轮并未产出的旧文件，避免残留头文件与最新实现不一致。
    /// </summary>
    /// <param name="produced">本轮实际写出的文件名集合。</param>
    private void RemoveStaleOutputs(HashSet<string> produced)
    {
        foreach (var file in ShimOptions.NativeOutput.EnumerateFiles("*", SearchOption.TopDirectoryOnly))
        {
            if (produced.Contains(file.Name))
                continue;

            // 只清理本生成器负责的扩展名，其它文件属于调用方
            if (file.Extension is ".h" or ".hpp" or ".cpp" or ".cmake")
                file.Delete();
        }
    }

    /// <summary>
    /// 写出 shim 头文件：句柄前置声明块与 extern "C" 导出声明。
    /// </summary>
    protected virtual void WriteHeader(TextWriter writer)
    {
        writer.WriteLine("// 由 OBSharp.Interop.NativeBindGenerator 生成：C++ 类型的 C 导出层。");
        writer.WriteLine("// 供 CBindingGenerator 按纯 C 声明生成 C# 绑定，请勿手工修改。");
        writer.WriteLine("#pragma once");
        writer.WriteLine();
        writer.WriteLine("#include <stdint.h>");
        writer.WriteLine("#if !defined(__cplusplus)");
        writer.WriteLine("#include <uchar.h>");
        writer.WriteLine("#endif");
        writer.WriteLine("#include \"" + CppShimMarshal.FileName + "\"");
        WriteExtraIncludes(writer);
        writer.WriteLine();
        writer.WriteLine("#if defined(__cplusplus)");
        writer.WriteLine("extern \"C\" {");
        writer.WriteLine("#endif");
        writer.WriteLine();

        WriteHandleDeclarations(writer);
        WriteExtraHeaderDeclarations(writer);

        foreach (var function in Functions)
            WriteFunctionDeclaration(writer, function);

        writer.WriteLine("#ifdef __cplusplus");
        writer.WriteLine("}");
        writer.WriteLine("#endif");
    }

    /// <summary>
    /// 派生类扩展点：在通用转换头之后写出额外的 <c>#include</c> 指令。
    /// </summary>
    protected virtual void WriteExtraIncludes(TextWriter writer)
    {
    }

    /// <summary>
    /// 派生类扩展点：在句柄前置声明块之后、导出函数声明之前写出额外声明。
    /// </summary>
    protected virtual void WriteExtraHeaderDeclarations(TextWriter writer)
    {
    }

    /// <summary>
    /// 统一的句柄前置声明块：每个句柄名只声明一次，已登记类型额外附上原生类型注释。
    /// </summary>
    private void WriteHandleDeclarations(TextWriter writer)
    {
        if (HandleDeclarations.Count is 0)
            return;

        writer.WriteLine("// 句柄前置声明：所有被引用的不透明类型，避免在 extern \"C\" 下出现未知类型。");
        writer.WriteLine("#if defined(__clang__)");
        writer.WriteLine("#define CPP_SHIM_BASE(name) __attribute__((annotate(\"cpp_shim_base:\" #name)))");
        writer.WriteLine("#else");
        writer.WriteLine("#define CPP_SHIM_BASE(name)");
        writer.WriteLine("#endif");

        // 已登记类型先按注释分组输出，保证「原生类型 → 句柄名」的对照信息仍在，且每个名字只声明一次
        HashSet<string> written = [with(StringComparer.Ordinal)];
        foreach (var type in Types)
        {
            if (!written.Add(type.HandleName))
                continue;

            writer.WriteLine("// " + type.Keyword + " " + type.CppName);
            if (type.BaseHandleName is { Length: > 0 } baseHandle)
                writer.WriteLine("typedef struct " + type.HandleName + " " + type.HandleName + " CPP_SHIM_BASE(" + baseHandle + ");");
            else
                writer.WriteLine("typedef struct " + type.HandleName + " " + type.HandleName + ";");
        }

        // 其余只在参数/返回值里出现过的临时类型（嵌套类、模板实例等）没有成员导出，只补声明
        foreach (string handle in HandleDeclarations.OrderBy(value => value, StringComparer.Ordinal))
        {
            if (written.Add(handle))
                writer.WriteLine("typedef struct " + handle + " " + handle + ";");
        }

        writer.WriteLine();
    }

    protected virtual void WriteFunctionDeclaration(TextWriter writer, ShimFunctionInfo function)
    {
        writer.Write("CPP_SHIM_EXPORT ");
        writer.Write(function.ReturnCType);
        writer.Write(" CPP_SHIM_CALL ");
        writer.Write(function.Symbol);
        writer.Write('(');
        writer.Write(function.Role is ShimRole.Extra && function.ExtraDeclaration is not null
            ? function.ExtraDeclaration
            : DeclarationParameters(function));
        writer.WriteLine(");");
    }

    /// <summary>
    /// 声明中的参数列表；实例成员在首位插入 self 句柄。
    /// </summary>
    protected virtual string DeclarationParameters(ShimFunctionInfo function)
    {
        List<string> parts = [];

        // 构造没有 self；析构与实例方法的首位是对应句柄
        if (function.Owner is not null && function.Role is not ShimRole.New)
            parts.Add(function.Owner.HandleName + "* self");

        foreach (var parameter in function.Parameters)
            parts.Add(parameter.CType!);

        return parts.Count is 0 ? "void" : string.Join(", ", parts);
    }

    /// <summary>
    /// 写出单个实现文件。
    /// </summary>
    protected virtual void WriteSource(TextWriter writer, ShimLibrary library, ShimSource source)
    {
        writer.WriteLine("// 由 OBSharp.Interop.NativeBindGenerator 生成：C++ 类型的 C 导出层实现。");
        writer.WriteLine("// 所属库：" + library.Name + "，请勿手工修改。");
        writer.WriteLine("#include \"" + ShimOptions.NativeName + ".pch.h\"");
        writer.WriteLine("#include \"" + ShimOptions.NativeName + ".h\"");
        writer.WriteLine();

        foreach (var function in source.Functions)
            WriteFunctionDefinition(writer, function);
    }

    protected virtual void WriteFunctionDefinition(TextWriter writer, ShimFunctionInfo function)
    {
        // 自定义导出的形参表来自派生类给出的原文
        string parameters = function.Role is ShimRole.Extra && function.ExtraDeclaration is not null
            ? function.ExtraDeclaration
            : DefinitionParameters(function);

        if (function.Role is ShimRole.Extra && function.ExtraDeclaration is null)
            parameters = "void";

        writer.WriteLine(function.ReturnCType + " CPP_SHIM_CALL " + function.Symbol
            + "(" + parameters + ")");
        writer.WriteLine("{");

        // 自定义导出：实现体由派生类给出，这里只负责包裹函数外壳
        if (function.Role is ShimRole.Extra && function.ExtraBody is not null)
        {
            foreach (var line in function.ExtraBody.AsSpan().EnumerateLines())
            {
                if (line.Length is not 0)
                    writer.Write("    ");

                writer.WriteLine(line);
            }

            writer.WriteLine("}");
            writer.WriteLine();
            return;
        }

        switch (function.Role)
        {
            case ShimRole.New:
                writer.WriteLine("    return reinterpret_cast<" + function.Owner!.HandleName + "*>(new " + function.Owner.CppName + "(" + ArgumentList(function) + "));");
                break;

            case ShimRole.Finalize:
                writer.WriteLine("    delete reinterpret_cast<" + function.Owner!.CppName + "*>(self);");
                break;

            case ShimRole.Method:
                {
                    // 局部变量名必须避开形参：`QMetaContainer::copyIterator(void* target, void* source)`
                    // 的形参就叫 target，固定名会让函数体里 `auto* target` 形参重定义（C2082）
                    string local = LocalSelfName(function);
                    writer.WriteLine("    auto* " + local + " = reinterpret_cast<" + function.Owner!.CppName + "*>(self);");
                    string call = local + "->" + function.MethodName + "(" + ArgumentList(function) + ")";
                    writer.WriteLine(function.ReturnsVoid ? "    " + call + ";" : "    return " + ReturnExpression(function, call) + ";");
                    break;
                }

            default:
                {
                    string call = function.FreeQualifiedName + function.TemplateArgumentSuffix
                        + "(" + ArgumentList(function) + ")";
                    writer.WriteLine("    return " + ReturnExpression(function, call) + ";");
                    break;
                }
        }

        writer.WriteLine("}");
        writer.WriteLine();
    }

    /// <summary>
    /// 返回位是否与 C++ 实际返回值类型不兼容：一旦不兼容就说明 shim 会产出编译不过的代码。
    /// </summary>
    /// <remarks>
    /// 覆盖三类实测问题：
    /// ① C++ 返回记录/类类型（含按**引用**返回），C 侧却被映射成 <c>void*</c> 或其它指针
    ///    （<c>QByteArray&amp; → void*</c>、<c>QAnyStringView&amp; → void*</c>、<c>const void* → void*</c>）；
    /// ② C++ 返回标量，C 侧被映射成指针（<c>char → char*</c>）；
    /// ③ C++ 返回值带 <c>const</c> 限定而 C 侧去掉了限定（<c>const char* → char*</c>）。
    /// 枚举按 <c>static_cast</c> 处理，属于已知可转换的组合，不在此列。
    /// </remarks>
    private bool IsInconsistentReturn(CXType resultType, string returnCType)
    {
        // 引用必须先剥开：Qt 大量按 QByteArray& / QAnyStringView& 返回，只判 canonical 会全部漏网
        var result = PeelReference(Canonical(resultType));
        if (result.kind is CXTypeKind.CXType_Enum or CXTypeKind.CXType_Void)
            return false;

        bool cIsPointer = returnCType.EndsWith('*');
        bool cIsVoidPointer = returnCType is "void*";

        switch (result.kind)
        {
            // 记录/类类型按值返回：C 侧指针可通过堆分配（new CppType(call)）承载
            case CXTypeKind.CXType_Record:
                return !cIsPointer;

            // 标量不可能"是指针"；映射出指针说明类型映射本身错了。
            // 这里按「能否映射出标量 C 类型」判断，而不是逐个枚举 kind，
            // 避免以后新增标量类型（如 char16_t）时又要同步修改多份清单
            case CXTypeKind.CXType_Bool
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
                or CXTypeKind.CXType_Double:
                return cIsPointer;

            case CXTypeKind.CXType_Pointer:
                {
                    // 指针值可以隐式转成另一个指针，但丢 const 限定或语义完全不同的 void* 承接会产生 C2440
                    if (!cIsPointer)
                        return true;

                    var pointee = Canonical(result.PointeeType);
                    bool cppConst = pointee.IsConstQualified || result.PointeeType.IsConstQualified;

                    // const T* 不能喂给 T*：C 层必须保留 const 限定（Qt 的 constData()/const_iterator 大量踩中）
                    // 注意要连同未剥壳的 pointee 一起看：storage_type 这类 typedef 剥壳后可能丢掉 const
                    if (cppConst && !returnCType.StartsWith("const ", StringComparison.Ordinal))
                        return true;

                    // T* 的 T 必须是能桥接成 C 标量的类型；用户自定义类型（迭代器、嵌套常量等）拼不出合法 C 指针
                    if (ScalarCTypeOrNull(pointee) is null && pointee.kind is not CXTypeKind.CXType_Void)
                        return true;

                    // const 目标类型喂给 void* 同样会丢掉限定
                    if (cppConst && cIsVoidPointer)
                        return true;

                    return false;
                }

            default:
                return false;
        }
    }

    /// <summary>
    /// 实例方法体里指向宿主的局部变量名：固定从 <c>target</c> 开始，与任何形参重名时追加下划线。
    /// </summary>
    /// <remarks>
    /// 形参名来自原生声明，无法预先约束，因此局部名必须动态避让；
    /// 这与「能力方法是成员」无关，只是同一作用域内的名字冲突。
    /// </remarks>
    private static string LocalSelfName(ShimFunctionInfo function)
    {
        string name = "target";
        while (function.Parameters.Any(parameter => parameter.Name == name))
            name += "_";

        return name;
    }

    /// <summary>
    /// 返回语句里的表达式：C 侧返回类型与 C++ 实际返回值不一致时补显式转换。
    /// </summary>
    /// <remarks>
    /// 强类型枚举（<c>enum class</c>）映射为 <c>int32_t</c>，C++ 不会隐式转换，必须 <c>static_cast</c>；
    /// 其余标量与指针本就按原类型返回，不做多余转换（尤其不能把 <c>const T*</c> 强制转成 <c>T*</c>）。
    /// </remarks>
    private static string ReturnExpression(ShimFunctionInfo function, string call)
    {
        if (function.ReturnCType is "const char16_t*" && function.ValueReturnCppType is "QString")
            return "([](const QString& s) { thread_local std::u16string buf; buf.assign(reinterpret_cast<const char16_t*>(s.utf16()), static_cast<size_t>(s.size())); return buf.c_str(); })(" + call + ")";

        if (function.ValueReturnCppType is { } valueCppType)
            return "reinterpret_cast<" + function.ReturnCType + ">(new " + valueCppType + "(" + call + "))";

        if (function.ReturnsEnum && function.ReturnCType is "int32_t")
            return "static_cast<int32_t>(" + call + ")";

        // 宽字符指针：C 侧是定宽无符号整型指针，与 C++ 的 char16_t*/char32_t* 不兼容
        if (function.ReturnsWideCharPointer)
            return "reinterpret_cast<" + function.ReturnCType + ">(" + call + ")";

        return call;
    }

    /// <summary>
    /// 实现中的参数列表：类型必须与头文件声明一致。
    /// 构造（<c>new</c>）没有 self；析构与实例方法的首位是具体句柄类型的 self。
    /// </summary>
    protected virtual string DefinitionParameters(ShimFunctionInfo function)
    {
        List<string> parts = [];
        if (function.Owner is not null && function.Role is not ShimRole.New)
            parts.Add(function.Owner.HandleName + "* self");

        foreach (var parameter in function.Parameters)
            parts.Add(parameter.CType! + " " + parameter.Name);

        return parts.Count is 0 ? "void" : string.Join(", ", parts);
    }

    /// <summary>
    /// 调用实参：按参数类型把 C 值还原成 C++ 值。
    /// </summary>
    protected virtual string ArgumentList(ShimFunctionInfo function)
        => string.Join(", ", function.Parameters.Select(parameter => parameter.ToCppExpression));

    /// <summary>
    /// 写出预编译头候选文件。
    /// </summary>
    private void WritePch(TextWriter writer)
    {
        writer.WriteLine("// 由 OBSharp.Interop.NativeBindGenerator 生成的预编译头候选文件。");
        writer.WriteLine("#pragma once");
        writer.WriteLine();

        foreach (var header in ShimOptions.Headers)
            writer.WriteLine("#include \"" + IncludePath(header.FullName) + "\"");
    }

    /// <summary>
    /// PCH 与实现文件 preamble 里的头文件路径。
    /// </summary>
    private string IncludePath(string header)
    {
        if (!ShimOptions.RelativeIncludes)
            return header.Replace('\\', '/');

        string absolute = Path.GetFullPath(header);
        string outputRoot = Path.GetFullPath(ShimOptions.NativeOutput.FullName);
        string relative = Path.GetRelativePath(outputRoot, absolute);
        return relative.Replace('\\', '/');
    }

    /// <summary>
    /// 写出 CMake 清单：每个库一个共享库目标。
    /// </summary>
    protected virtual void WriteCMake(TextWriter writer, List<ShimLibrary> libraries)
    {
        writer.WriteLine("# 由 OBSharp.Interop.NativeBindGenerator 生成，请勿手工修改。");
        writer.WriteLine("# 每个库一个共享库目标；C# 侧 LibraryImport 使用的库名与下列目标输出名一致。");
        writer.WriteLine();

        string libraryVariable = LibraryListVariableName();
        writer.WriteLine("set(" + libraryVariable);
        foreach (var library in libraries)
            writer.WriteLine("    \"" + library.Name + "\"");

        writer.WriteLine(")");
        writer.WriteLine();

        foreach (var library in libraries)
        {
            string variable = "CPP_SHIM_SOURCES_" + library.Index.ToString(CultureInfo.InvariantCulture);
            writer.WriteLine("set(" + variable);
            foreach (var source in library.Sources)
                writer.WriteLine("    \"${CMAKE_CURRENT_LIST_DIR}/" + SourceFileName(library, source, libraries.Count) + "\"");

            writer.WriteLine(")");
            writer.WriteLine();
            writer.WriteLine("add_library(" + library.Name + " SHARED ${" + variable + "})");
            writer.WriteLine("target_include_directories(" + library.Name + " PUBLIC \"${CMAKE_CURRENT_LIST_DIR}\")");
            writer.WriteLine("target_compile_features(" + library.Name + " PUBLIC cxx_std_17)");
            writer.WriteLine("set_target_properties(" + library.Name + " PROPERTIES OUTPUT_NAME \"" + library.Name + "\")");
            writer.WriteLine();
        }
    }

    // ---- 文件 ----

    private static StreamWriter CreateFileWriter(string path)
    {
        FileStream stream = new(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        return new(stream, Utf8NoBom) { NewLine = "\r\n" };
    }

    protected static StringWriter CreateWriter() => new() { NewLine = "\r\n" };

    // ---- 数据模型 ----

    /// <summary>
    /// 一个共享库：承载不超过导出上限的符号集合。
    /// </summary>
    protected sealed class ShimLibrary(string name, int index)
    {
        public string Name { get; } = name;
        public int Index { get; } = index;
        public List<ShimSource> Sources { get; } = [];
        public List<ShimFunctionInfo> Functions { get; } = [];
    }

    /// <summary>
    /// 一个实现文件，承载该库里不超过单文件上限的符号。
    /// </summary>
    protected sealed class ShimSource(int index)
    {
        public int Index { get; } = index;
        public List<ShimFunctionInfo> Functions { get; } = [];
    }

    /// <summary>
    /// 遍历顶层声明时使用的可变收集器。
    /// </summary>
    private sealed class DeclarationCollector
    {
        public List<CXCursor> Results { get; } = [];

        public int Depth { get; set; }
    }

    /// <summary>
    /// 导出项的角色。
    /// </summary>
    protected internal enum ShimRole
    {
        New,
        Finalize,
        Method,
        Free,

        /// <summary>
        /// 框架特有的额外导出（例如 Qt 的信号连接），输出形态由派生类决定。
        /// </summary>
        Extra,
    }

    /// <summary>
    /// 一个要导出的记录类型；全部输出所需信息在翻译单元存活期间就已取出并缓存。
    /// </summary>
    protected internal sealed class ShimTypeInfo(uint key, CXCursor declaration, string cppName, string symbolPrefix, string handleName, string keyword)
    {
        public uint Key { get; } = key;
        public CXCursor Declaration { get; } = declaration;
        public string CppName { get; } = cppName;

        /// <summary>
        /// 导出符号前缀：由限定名换算得到的合法 C 标识符。
        /// </summary>
        public string SymbolPrefix { get; } = symbolPrefix;

        public string HandleName { get; } = handleName;
        public string Keyword { get; } = keyword;
        public string? BaseHandleName { get; set; }
        public List<ShimFunctionInfo> Functions { get; } = [];

        /// <summary>
        /// 派生类在发现阶段标记的框架特征（例如是否为 <c>QObject</c> 派生）。
        /// </summary>
        /// <remarks>
        /// 必须在翻译单元存活期间填好：输出阶段 <see cref="Declaration"/> 已失效，不能再访问 cursor。
        /// </remarks>
        public bool IsFrameworkType { get; set; }

        /// <summary>
        /// 登记时该声明是否为未实例化的类模板（输出阶段的自检依据）。
        /// </summary>
        /// <remarks>
        /// 必须在翻译单元存活期间计算并缓存；输出阶段访问 cursor 会导致崩溃。
        /// </remarks>
        public bool IsUninstantiatedTemplate { get; set; }

        /// <summary>
        /// 类型声明链上是否带 Qt 导出宏（<c>Q_CORE_EXPORT</c> 之类）。
        /// </summary>
        /// <remarks>
        /// 必须在翻译单元存活期间计算并缓存；输出阶段 cursor 已失效。
        /// 没有导出宏的类型，其成员只能导出在头文件里有定义的那些。
        /// </remarks>
        public bool IsExported { get; set; }
    }

    /// <summary>
    /// 一个导出函数；调用形态与返回类型文本在翻译单元存活期间就已取出。
    /// </summary>
    protected internal sealed class ShimFunctionInfo(
        ShimTypeInfo? owner,
        ShimRole role,
        List<ShimParameterInfo> parameters,
        string symbol,
        string returnCType,
        string? methodName,
        bool returnsVoid,
        string? freeQualifiedName)
    {
        public ShimTypeInfo? Owner { get; } = owner;
        public ShimRole Role { get; } = role;
        public List<ShimParameterInfo> Parameters { get; } = parameters;
        public string Symbol { get; } = symbol;
        public string ReturnCType { get; } = returnCType;
        public string? ValueReturnCppType { get; init; }

        /// <summary>
        /// 该导出所属的共享库名；由 <see cref="PlanLibraries"/> 在输出阶段指派。
        /// </summary>
        public string Library { get; set; } = "";

        /// <summary>
        /// 实例成员的原生方法名。
        /// </summary>
        public string? MethodName { get; } = methodName;

        /// <summary>
        /// 实例成员的返回类型是否为 <c>void</c>。
        /// </summary>
        public bool ReturnsVoid { get; } = returnsVoid;

        /// <summary>
        /// 自由函数的 C++ 限定名。
        /// </summary>
        public string? FreeQualifiedName { get; } = freeQualifiedName;

        /// <summary>
        /// <see cref="ShimRole.Extra"/> 角色的头文件声明原文（不含导出宏与调用约定）。
        /// </summary>
        public string? ExtraDeclaration { get; init; }

        /// <summary>
        /// <see cref="ShimRole.Extra"/> 角色的实现体语句块原文。
        /// </summary>
        public string? ExtraBody { get; init; }

        /// <summary>
        /// 该导出是否需要写入 shim 头文件的声明。
        /// </summary>
        public bool NeedsDeclaration { get; init; } = true;

        /// <summary>
        /// 原生返回值是否为枚举：C 侧统一映射为 <c>int32_t</c>，C++ 侧需要显式转换。
        /// </summary>
        /// <remarks>
        /// 必须在翻译单元存活期间计算并缓存；输出阶段 cursor 已失效。
        /// </remarks>
        public bool ReturnsEnum { get; init; }

        /// <summary>
        /// 原生返回 <c>char16_t*</c>/<c>char32_t*</c>：C 侧对应 <c>uint16_t*</c>/<c>uint32_t*</c>，
        /// 指针目标类型不同，返回时必须显式 <c>reinterpret_cast</c>。
        /// </summary>
        /// <remarks>
        /// 必须在翻译单元存活期间计算并缓存；输出阶段 cursor 已失效。
        /// </remarks>
        public bool ReturnsWideCharPointer { get; init; }

        /// <summary>
        /// 函数模板显式特化的模板实参文本（如 <c>&lt;2&gt;</c>），拼在调用里的函数名之后。
        /// </summary>
        /// <remarks>
        /// 特化的模板实参不一定能从形参推导（<c>qbswap</c> 的 <c>Size</c> 只出现在模板实参表里），
        /// 省略就会因为推导失败而报「没有重载函数接受 N 个参数」（C2661）。
        /// 必须在翻译单元存活期间取出；输出阶段 cursor 已失效。
        /// </remarks>
        public string? TemplateArgumentSuffix { get; init; }
    }

    /// <summary>
    /// 一个导出参数：C 形参名、C 类型文本，以及把 C 值还原为 C++ 实参的表达式。
    /// </summary>
    protected internal sealed class ShimParameterInfo(
        string name,
        CXType canonical,
        string suffix,
        string? cType,
        string cppType,
        string toCppExpression)
    {
        public string Name { get; } = name;
        public CXType Canonical { get; } = canonical;
        public string Suffix { get; } = suffix;
        public string? CType { get; } = cType;

        /// <summary>
        /// C++ 侧类型文本，用于还原强转。
        /// </summary>
        public string CppType { get; } = cppType;

        /// <summary>
        /// 把 C 形参还原成 C++ 调用实参的表达式；具体转换由生成器在构造时决定，
        /// 便于派生类（如 Qt）替换字符串、容器等特化转换。
        /// </summary>
        public string ToCppExpression { get; } = toCppExpression;
    }
}
