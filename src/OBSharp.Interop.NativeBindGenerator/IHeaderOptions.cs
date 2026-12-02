namespace OBSharp.Interop.NativeBindGenerator;

public interface IHeaderOptions
{
    IReadOnlyList<FileInfo> Headers { get; }
}

public static class HeaderOptionsExtensions
{
    extension(IHeaderOptions options)
    {
        /// <summary>
        /// 把全部头文件写成临时源文件里的 <c>#include</c> 列表。
        /// </summary>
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
