using System.IO.Enumeration;

namespace BackupDancer.Core;

// Names match anywhere. Patterns containing a separator start at the backup root.
public sealed class Excludes
{
    // Syncthing's own files, its half-written downloads, conflict copies, and Windows/Office clutter.
    public static readonly string[] Defaults =
    [
        ".stfolder", ".stignore", ".stversions", ".syncthing.*.tmp", "~syncthing~*.tmp", "*.sync-conflict-*",
        "desktop.ini", "Thumbs.db", "~$*"
    ];

    public static readonly string[] DeveloperDefaults =
    [
        ".git", "node_modules", ".npm", ".next", ".nuxt", ".parcel-cache", ".turbo",
        "**/bin/Debug/**", "**/bin/Release/**", "**/obj/Debug/**", "**/obj/Release/**",
        "**/artifacts/**", "**/.vs/**", "**/TestResults/**",
        "__pycache__", ".pytest_cache", ".mypy_cache", ".ruff_cache", ".venv", ".tox",
        ".gradle", ".dart_tool", ".nyc_output", ".eslintcache", "*.tsbuildinfo",
        "*.suo", "*.VC.db", "*.VC.opendb", "ipch", "*.nupkg", "*.snupkg", "BenchmarkDotNet.Artifacts",
        "**/.yarn/cache/**", ".pnpm-store", ".vite", ".svelte-kit", "**/.angular/cache/**",
        ".hypothesis", ".nox", ".pytype", "*.pyc", "*.pyo", ".phpunit.cache", ".phpunit.result.cache",
        "**/.bundle/cache/**", "**/target/debug/**", "**/target/release/**", ".cxx", ".externalNativeBuild",
        ".terraform", ".pub-cache", "coverage", ".coverage", "htmlcov", ".cache-loader", ".sass-cache"
    ];

    private readonly List<string> _names = [];
    private readonly List<string[]> _paths = [];

    public Excludes(IEnumerable<string> patterns)
    {
        foreach (var pattern in patterns.Select(p => p.Trim()))
        {
            if (pattern.Length == 0) continue;
            if (!pattern.Contains('/') && !pattern.Contains('\\')) _names.Add(pattern);
            else if (pattern.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries) is { Length: > 0 } parts)
                _paths.Add(parts);
        }
    }

    public bool IsExcluded(string relativePath)
    {
        var parts = relativePath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var name in parts)
            foreach (var pattern in _names)
                if (FileSystemName.MatchesSimpleExpression(pattern, name, ignoreCase: true)) return true;
        foreach (var pattern in _paths)
            if (MatchesPath(pattern, parts)) return true;
        return false;
    }

    // A matched ancestor excludes all descendants, including individual watcher events.
    private static bool MatchesPath(string[] pattern, string[] parts)
    {
        int p = 0, i = 0, star = -1, retry = 0;
        while (p < pattern.Length)
        {
            if (pattern[p] == "**") { star = p++; retry = i; }
            else if (i == parts.Length) return false;
            else if (FileSystemName.MatchesSimpleExpression(pattern[p], parts[i], ignoreCase: true)) { p++; i++; }
            else if (star >= 0) { p = star + 1; i = ++retry; }
            else return false;
        }
        return true;
    }
}
