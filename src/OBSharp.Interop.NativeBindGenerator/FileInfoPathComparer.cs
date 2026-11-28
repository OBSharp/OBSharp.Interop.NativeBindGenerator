using System.Diagnostics.CodeAnalysis;

namespace OBSharp.Interop.NativeBindGenerator;

public sealed class FileInfoPathComparer(StringComparison comparisonType) : IComparer<FileInfo>, IEqualityComparer<FileInfo>
{
    public int Compare(FileInfo? x, FileInfo? y)
        => string.Compare(x?.FullName, y?.FullName, comparisonType);

    public bool Equals(FileInfo? x, FileInfo? y)
        => x?.FullName.Equals(y?.FullName, comparisonType) ?? false;

    public int GetHashCode([DisallowNull] FileInfo obj)
        => obj.FullName.GetHashCode(comparisonType);
}