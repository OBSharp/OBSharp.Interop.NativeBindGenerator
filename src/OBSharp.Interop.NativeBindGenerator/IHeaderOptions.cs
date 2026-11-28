namespace OBSharp.Interop.NativeBindGenerator;

public interface IHeaderOptions
{
    IReadOnlyList<FileInfo> Headers { get; }

    /// <summary>
    /// 校验并补全头文件列表：<c>--header-directory</c> 递归发现的结果追加到 <c>--header</c>。
    /// </summary>
    /// <remarks>
    /// 命令行已经按路径语义解析成 <see cref="FileInfo"/> 与 <see cref="DirectoryInfo"/>，
    /// 这里只做存在性校验与去重，不再从字符串重新解析路径。
    /// </remarks>
    /// <returns>绝对路径形式的头文件列表。</returns>
    /// <exception cref="InvalidOperationException">没有任何头文件，或某个目录不存在。</exception>
    static List<FileInfo> HeaderPaths(IReadOnlyList<FileInfo> headerFiles, IReadOnlyList<DirectoryInfo> headerDirectory, IReadOnlyList<string> headerExclude)
    {
        FileInfoPathComparer comparer = OperatingSystem.IsWindows()
            ? new(StringComparison.OrdinalIgnoreCase)
            : new(StringComparison.Ordinal);

        List<FileInfo> headers = [];
        HashSet<FileInfo> seen = [with(comparer)];
        foreach (FileInfo header in headerFiles)
        {
            if (header.Exists is false)
                throw new InvalidOperationException($"头文件不存在：{header.FullName}");

            if (seen.Add(header))
                headers.Add(header);
        }

        foreach (DirectoryInfo directory in headerDirectory)
        {
            if (directory.Exists is false)
                throw new InvalidOperationException($"头文件目录不存在：{directory.FullName}");

            var files = directory
                .EnumerateFiles("*", SearchOption.AllDirectories)
                .OrderBy(file => file, comparer);

            foreach (var file in files)
            {
                string extension = file.Extension;
                bool supported = extension.Equals(".h", StringComparison.OrdinalIgnoreCase)
                    || extension.Equals(".hpp", StringComparison.OrdinalIgnoreCase);
                if (!supported)
                    continue;

                string relative = Path.GetRelativePath(directory.FullName, file.FullName).Replace('\\', '/');
                if (headerExclude.Any(exclude => MatchesExclude(relative, exclude)))
                    continue;

                if (seen.Add(file))
                    headers.Add(file);
            }
        }

        if (headers.Count is 0)
            throw new InvalidOperationException("必须通过 --header 或 --header-directory 至少指定一个头文件");

        return headers;
    }

    /// <summary>
    /// 一个 <c>--header-exclude</c> 片段是否命中相对路径。
    /// </summary>
    /// <remarks>
    /// 片段是相对路径的子串匹配（目录名或文件名），因此按片段文本比较；
    /// 路径按 <c>/</c> 归一后比较，形如 <c>util/windows</c> 的片段因此不依赖平台分隔符。
    /// </remarks>
    private static bool MatchesExclude(string relativePath, string exclude)
    {
        string normalized = exclude.Replace('\\', '/').Trim('/');
        return normalized.Length is not 0
            && relativePath.Contains(normalized, StringComparison.OrdinalIgnoreCase);
    }
}

public static class HeaderOptionsExtensions
{
    extension(IHeaderOptions options)
    {
        public void CreateSource(FileInfo source)
        {
            using var writer = source.CreateText();
            foreach (var header in options.Headers)
            {
                writer.Write("#include \"");
                writer.Write(header.FullName.Replace('\\', '/'));
                writer.WriteLine("\"");
            }
        }
    }
}