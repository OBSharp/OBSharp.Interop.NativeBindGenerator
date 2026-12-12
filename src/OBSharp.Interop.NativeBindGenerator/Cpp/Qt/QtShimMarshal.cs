using System.Text;

namespace OBSharp.Interop.NativeBindGenerator.Cpp.Qt;

/// <summary>
/// <see cref="Cpp.Qt.QTShimGenerator"/> 使用的 Qt 类型转换头（<c>qt_shim_marshal.hpp</c>）。
/// </summary>
internal static class QtShimMarshal
{
    public const string FileName = "qt_shim_marshal.hpp";

    private const string ResourceName = "OBSharp.Interop.NativeBindGenerator.Cpp.Qt.qt_shim_marshal.hpp";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// 从程序集嵌入资源读取头文件内容。
    /// </summary>
    /// <exception cref="InvalidOperationException">程序集中缺少嵌入式头文件资源。</exception>
    public static string ReadSource()
    {
        using var stream = OpenResourceStream();
        using StreamReader reader = new(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// 将嵌入式头文件以 CRLF 换行流式写入指定目录。
    /// </summary>
    public static void WriteTo(string directory)
    {
        using var source = OpenResourceStream();
        using StreamReader reader = new(source, Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
        using FileStream output = new(
            Path.Combine(directory, FileName),
            FileMode.Create,
            FileAccess.Write,
            FileShare.Read);
        using StreamWriter writer = new(output, Utf8NoBom) { NewLine = "\r\n" };

        while (reader.ReadLine() is { } line)
            writer.WriteLine(line);
    }

    private static Stream OpenResourceStream()
        => typeof(QtShimMarshal).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"程序集中缺少嵌入资源 {ResourceName}");
}