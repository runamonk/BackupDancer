using System.IO.Enumeration;

namespace BackupToGoogleDrive.Core;

// Patterns match single file or folder names, with * and ?. An excluded folder skips everything in it.
public sealed class Excludes(IEnumerable<string> patterns)
{
    // Syncthing's own files, its half-written downloads, conflict copies, and Windows/Office clutter.
    public static readonly string[] Defaults =
    [
        ".stfolder", ".stignore", ".stversions", ".syncthing.*.tmp", "~syncthing~*.tmp", "*.sync-conflict-*",
        "desktop.ini", "Thumbs.db", "~$*"
    ];

    private readonly string[] _patterns = patterns.Select(p => p.Trim()).Where(p => p.Length > 0).ToArray();

    public bool IsExcluded(string relativePath)
    {
        foreach (var name in relativePath.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            foreach (var pattern in _patterns)
                if (FileSystemName.MatchesSimpleExpression(pattern, name, ignoreCase: true)) return true;
        return false;
    }
}
