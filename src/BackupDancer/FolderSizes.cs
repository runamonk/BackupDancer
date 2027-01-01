using BackupDancer.Core;

namespace BackupDancer;

internal sealed class FolderSizes(string root, Excludes excludes, CancellationToken cancel)
{
    public long Filtered { get; private set; }
    public bool Incomplete { get; private set; }

    // Count filtered bytes separately so unchecking a parent never counts them twice.
    public long Measure(Action<string, long> measured, string path = "", bool filtered = false)
    {
        long included = 0;
        try
        {
            foreach (var entry in new DirectoryInfo(Path.Combine(root, path)).EnumerateFileSystemInfos())
            {
                cancel.ThrowIfCancellationRequested();
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                var child = Path.Combine(path, entry.Name);
                var skip = filtered || excludes.IsExcluded(child);
                if (entry is DirectoryInfo) included += Measure(measured, child, skip);
                else if (entry is FileInfo file)
                {
                    if (skip) Filtered += file.Length;
                    else included += file.Length;
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Incomplete = true; }
        if (!filtered && path != "") measured(path, included);
        return included;
    }
}
