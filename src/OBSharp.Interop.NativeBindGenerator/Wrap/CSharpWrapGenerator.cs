using System.Text;

namespace OBSharp.Interop.NativeBindGenerator.Wrap;

/// <summary>
/// 把阶段 2 的 <c>LibraryImport</c> 声明包装成公共 API，并按需把指针 + 长度参数对绑定为 Span 视图。
/// </summary>
public sealed class CSharpWrapGenerator(CSharpWrapGeneratorOptions options)
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    /// <summary>
    /// 生成一个封装方法。
    /// </summary>
    public static string EmitMethod(WrapFunction function)
    {
        string signature = MethodSignature(function);
        string call = BuildCall(function);

        if (!NeedsBlock(function))
            return JoinComments(function.CommentLines, $"{signature} => {call};");

        using var writer = CreateWriter();
        WriteComments(writer, function.CommentLines);
        writer.WriteLine(signature);
        writer.WriteLine("{");
        WriteBlockBody(writer, function, call);
        writer.Write("}");
        return writer.ToString();
    }

    /// <summary>
    /// 生成一个托管属性；getter/setter 各自决定能否写成表达式主体。
    /// </summary>
    public static string EmitProperty(WrapProperty property)
    {
        using var writer = CreateWriter();
        WriteComments(writer, property.CommentLines);
        writer.Write(property.IsStatic ? "public static " : "public ");
        writer.Write(property.Type);
        writer.Write(' ');
        writer.WriteLine(property.Name);
        writer.WriteLine("{");

        if (property.Getter is { } getter)
        {
            WriteAccessor(writer, "get", getter, null);
            if (property.Setter is not null)
                writer.WriteLine();
        }

        if (property.Setter is { } setter)
            WriteAccessor(writer, "set", setter, "value");

        writer.Write("}");
        return writer.ToString();
    }

    /// <summary>
    /// 将宿主的封装成员按 <see cref="CSharpWrapGeneratorOptions.MethodsPerFile"/> 拆分流式写盘。
    /// 文件级辅助声明仅追加到首个文件末尾。
    /// </summary>
    public void WriteHostFiles(
        string hostName,
        WrapHostKind kind,
        IReadOnlyList<string> members,
        IReadOnlyList<string>? fileScopedDeclarations = null)
    {
        if (members.Count is 0)
            return;

        string header = Header();
        int part = 0;
        for (int offset = 0; offset < members.Count; offset += options.MethodsPerFile)
        {
            part++;
            using var file = CreateFileWriter($"{hostName}.g.{part}.cs");
            file.Write(header);
            file.WriteLine(PartialDeclaration(hostName, kind));
            file.WriteLine("{");

            for (int i = offset; i < Math.Min(offset + options.MethodsPerFile, members.Count); i++)
            {
                if (i > offset)
                    file.WriteLine();

                WriteIndented(file, members[i], 4);
            }

            file.WriteLine();
            file.Write("}");

            // file 类型只能出现在命名空间顶层（CS9054）
            if (part is 1 && fileScopedDeclarations is { Count: > 0 })
            {
                foreach (string declaration in fileScopedDeclarations)
                {
                    file.WriteLine();
                    file.WriteLine();
                    WriteNormalized(file, declaration);
                }
            }
        }
    }

    /// <summary>
    /// 清空输出目录中本阶段之前生成的文件，保留其他来源的文件。
    /// </summary>
    public void CleanOutput()
    {
        Directory.CreateDirectory(options.Output.FullName);
        foreach (var file in options.Output.EnumerateFiles("*.cs", SearchOption.TopDirectoryOnly))
        {
            if (file.Name.Contains(".g.", StringComparison.Ordinal))
                file.Delete();
        }
    }

    // ---- 方法体 ----

    /// <summary>
    /// 需要块主体的情形：结构体实例要取自身指针、有 Span 形参要钉住、返回 Span 要声明局部变量。
    /// </summary>
    private static bool NeedsBlock(WrapFunction function)
        => function.IsStructInstance
            || function.SpanReturn is not null
            || function.FixedPointers.Count is not 0;

    private static void WriteBlockBody(TextWriter writer, WrapFunction function, string call)
    {
        if (function.SpanReturn is { } spanReturn)
        {
            if (function.IsStructInstance)
                writer.WriteLine($"    {function.SelfType}* self = ({function.SelfType}*)global::System.Runtime.CompilerServices.Unsafe.AsPointer(ref this);");

            writer.WriteLine($"    {spanReturn.CountType} {spanReturn.CountLocal};");
            writer.WriteLine($"    {spanReturn.ElementType}* {spanReturn.PointerLocal} = {call};");
            writer.WriteLine($"    return {SpanConstruction(spanReturn)};");
            return;
        }

        int indent = 4;
        if (function.IsStructInstance)
        {
            writer.WriteLine($"    fixed ({function.SelfType}* self = &this)");
            indent = 8;
        }

        foreach (var fixedPointer in function.FixedPointers)
        {
            writer.WriteLine($"{new string(' ', indent)}fixed ({fixedPointer.ElementType}* {fixedPointer.PointerName} = {fixedPointer.SpanName})");
            indent += 4;
        }

        writer.Write(new string(' ', indent));
        writer.WriteLine(function.ReturnType is "void" ? $"{call};" : $"return {call};");
    }

    /// <summary>
    /// 生成 Span 构造表达式；<c>count</c> 是原生长度局部变量，超出 <see cref="int"/> 范围时按平台语义截断。
    /// </summary>
    private static string SpanConstruction(WrapSpanReturn spanReturn)
    {
        string spanType = SpanTypeName(spanReturn.ElementType, spanReturn.ReadOnly);
        return $"{spanReturn.PointerLocal} is null ? default : new {spanType}({spanReturn.PointerLocal}, checked((int){spanReturn.CountLocal}))";
    }

    private static void WriteAccessor(TextWriter writer, string keyword, WrapFunction accessor, string? valueArgument)
    {
        string call = BuildCall(accessor, valueArgument);

        if (!NeedsBlock(accessor))
        {
            writer.WriteLine($"    {keyword} => {call};");
            return;
        }

        writer.WriteLine($"    {keyword}");
        writer.WriteLine("    {");

        if (accessor.SpanReturn is { } spanReturn)
        {
            if (accessor.IsStructInstance)
                writer.WriteLine($"        {accessor.SelfType}* self = ({accessor.SelfType}*)global::System.Runtime.CompilerServices.Unsafe.AsPointer(ref this);");

            writer.WriteLine($"        {spanReturn.CountType} {spanReturn.CountLocal};");
            writer.WriteLine($"        {spanReturn.ElementType}* {spanReturn.PointerLocal} = {call};");
            writer.WriteLine($"        return {SpanConstruction(spanReturn)};");
            writer.WriteLine("    }");
            return;
        }

        int indent = 8;
        if (accessor.IsStructInstance)
        {
            writer.WriteLine($"        fixed ({accessor.SelfType}* self = &this)");
            indent = 12;
        }

        foreach (var fixedPointer in accessor.FixedPointers)
        {
            writer.WriteLine($"{new string(' ', indent)}fixed ({fixedPointer.ElementType}* {fixedPointer.PointerName} = {fixedPointer.SpanName})");
            indent += 4;
        }

        writer.Write(new string(' ', indent));
        writer.WriteLine(accessor.ReturnType is "void" ? $"{call};" : $"return {call};");
        writer.WriteLine("    }");
    }

    // ---- 签名与调用 ----

    private static string MethodSignature(WrapFunction function)
    {
        using var writer = CreateWriter();
        writer.Write(function.IsInstance ? "public " : "public static ");
        writer.Write(function.ReturnType);
        writer.Write(' ');
        writer.Write(function.MemberName);
        writer.Write('(');

        List<string> parameters = [];
        foreach (var parameter in function.Parameters)
            parameters.Add($"{parameter.Type} {parameter.Name}");

        writer.Write(string.Join(", ", parameters));
        writer.Write(')');
        return writer.ToString();
    }

    /// <summary>
    /// 生成调用表达式：实例成员补 <c>this</c>/<c>self</c>。
    /// setter 的原生实参是唯一一个值参数，因此用 <c>value</c> 替换它而不是追加。
    /// </summary>
    private static string BuildCall(WrapFunction function, string? valueArgument = null)
    {
        List<string> parameters = valueArgument is null
            ? [.. function.Arguments]
            : [valueArgument];

        List<string> arguments = [];
        if (function.IsInstance)
            arguments.Add(function.IsStructInstance ? "self" : "this");

        arguments.AddRange(parameters);
        return $"{function.ImportName}({string.Join(", ", arguments)})";
    }

    private static string SpanTypeName(string elementType, bool readOnly)
        => readOnly
            ? $"global::System.ReadOnlySpan<{elementType}>"
            : $"global::System.Span<{elementType}>";

    /// <summary>
    /// 把注释行拼到表达式体成员之前，保持「注释 + 单行成员」的紧凑形态。
    /// </summary>
    private static string JoinComments(IReadOnlyList<string> comments, string member)
        => comments.Count is 0 ? member : string.Join("\r\n", comments) + "\r\n" + member;

    private static void WriteComments(TextWriter writer, IReadOnlyList<string> comments)
    {
        foreach (string comment in comments)
            writer.WriteLine(comment);
    }

    // ---- 输出 ----

    private string Header()
    {
        using var writer = CreateWriter();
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

    private static string PartialDeclaration(string hostName, WrapHostKind kind)
        => kind switch
        {
            WrapHostKind.Struct => $"public unsafe partial struct {hostName}",
            WrapHostKind.NativeMethods => $"public static unsafe partial class {hostName}",
            WrapHostKind.HandleAlt => $"public unsafe partial class {hostName}",
            _ => $"public unsafe partial class {hostName}",
        };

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

    private static void WriteNormalized(TextWriter writer, ReadOnlySpan<char> source)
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

    private StreamWriter CreateFileWriter(string fileName)
    {
        FileStream stream = new(
            Path.Combine(options.Output.FullName, fileName),
            FileMode.Create,
            FileAccess.Write,
            FileShare.Read);

        return new(stream, Utf8NoBom) { NewLine = "\r\n" };
    }

    private static StringWriter CreateWriter() => new() { NewLine = "\r\n" };
}