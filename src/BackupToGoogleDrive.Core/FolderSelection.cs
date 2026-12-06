namespace BackupToGoogleDrive.Core;

public enum CheckState { Checked, Unchecked, Partly }

// Which subfolders of a mirrored folder are left out, as the tree of checkboxes sees it. Only the
// unchecked folders are kept, so a subfolder that turns up later is included without asking.
// Paths are relative to the mirrored folder.
public sealed class FolderSelection(IEnumerable<string> skipped, Func<string, IEnumerable<string>> subfolders)
{
    private readonly List<string> _skipped = [.. skipped.Distinct(PathRules.Comparer)];

    public IReadOnlyList<string> Skipped => _skipped.Order(StringComparer.OrdinalIgnoreCase).ToList();

    public CheckState StateOf(string path) =>
        _skipped.Any(s => PathRules.IsSameOrDescendant(path, s)) ? CheckState.Unchecked
        : _skipped.Any(s => PathRules.IsSameOrDescendant(s, path)) ? CheckState.Partly
        : CheckState.Checked;

    // Everything under it goes too, so anything already unchecked below is folded into this one.
    public void Uncheck(string path)
    {
        if (StateOf(path) == CheckState.Unchecked) return;
        _skipped.RemoveAll(s => PathRules.IsSameOrDescendant(s, path));
        _skipped.Add(path);
    }

    public void Check(string path)
    {
        _skipped.RemoveAll(s => PathRules.IsSameOrDescendant(s, path));
        // Inside an unchecked folder: that folder comes back, but only the way down to this one.
        // Its other subfolders, and theirs on the way down, stay out.
        if (_skipped.FirstOrDefault(s => PathRules.IsSameOrDescendant(path, s)) is not { } above) return;
        _skipped.Remove(above);
        var parts = path.Split(Path.DirectorySeparatorChar);
        for (var depth = above.Split(Path.DirectorySeparatorChar).Length; depth < parts.Length; depth++)
        {
            var step = string.Join(Path.DirectorySeparatorChar, parts[..depth]);
            var next = string.Join(Path.DirectorySeparatorChar, parts[..(depth + 1)]);
            _skipped.AddRange(subfolders(step).Where(f => !PathRules.AreEqual(f, next)));
        }
    }
}
