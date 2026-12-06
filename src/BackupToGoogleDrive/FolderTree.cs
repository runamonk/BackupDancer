using System.Collections.Concurrent;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using BackupToGoogleDrive.Core;

namespace BackupToGoogleDrive;

// A folder's subfolders with checkboxes and sizes. Each folder's own subfolders load the first time
// it's opened, so a huge tree shows up straight away; sizes are added up in the background.
internal sealed class FolderTree : TreeView
{
    private static readonly EnumerationOptions Options = new() { AttributesToSkip = 0, IgnoreInaccessible = true };

    private FolderSelection _selection = new([], _ => []);
    private Excludes _excludes = new([]);
    private readonly ConcurrentDictionary<string, long> _sizes = new(PathRules.Comparer);
    private readonly Dictionary<string, TextBlock> _sizeLabels = new(PathRules.Comparer);
    private long? _total;
    private CancellationTokenSource? _counting;

    // Without this a subclass gets no template and draws nothing at all.
    protected override Type StyleKeyOverride => typeof(TreeView);

    public string Root { get; private set; } = "";
    public IReadOnlyList<string> Skipped => _selection.Skipped;
    // "Selected: 12 GB of 45 GB", once the sizes are in.
    public event Action<string>? SummaryChanged;

    public void Load(string root, IEnumerable<string> skipped, Excludes excludes)
    {
        Root = root;
        _excludes = excludes;
        _selection = new FolderSelection(skipped, Subfolders);
        _sizes.Clear();
        _sizeLabels.Clear();
        _total = null;
        Items.Clear();
        var top = Subfolders("");
        foreach (var folder in top) Items.Add(Node(folder));
        Count(top);
    }

    // What the mirror would see: hidden folders included, excludes, links and junctions left out.
    private List<string> Subfolders(string path)
    {
        try
        {
            return new DirectoryInfo(Path.Combine(Root, path)).EnumerateDirectories("*", Options)
                .Where(d => !d.Attributes.HasFlag(FileAttributes.ReparsePoint) && !_excludes.IsExcluded(d.Name))
                .Select(d => path == "" ? d.Name : Path.Combine(path, d.Name))
                .Order(StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    private TreeViewItem Node(string path)
    {
        var size = new TextBlock { Opacity = 0.55, FontSize = 12, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        _sizeLabels[path] = size;
        ShowSize(path, size);
        var box = new CheckBox
        {
            IsThreeState = true,
            Content = new StackPanel { Orientation = Orientation.Horizontal, Children = { new TextBlock { Text = Path.GetFileName(path) }, size } }
        };
        var item = new TreeViewItem { Header = box, Tag = path };
        box.Click += (_, _) =>
        {
            // Partly or unchecked both become checked, like Google's old Backup and Sync.
            if (_selection.StateOf(path) == CheckState.Checked) _selection.Uncheck(path);
            else _selection.Check(path);
            Refresh(Items);
            ShowSummary();
        };
        // A stand-in child so the arrow shows; swapped for the real ones on first open.
        if (Subfolders(path).Count > 0) item.Items.Add(new TreeViewItem { Header = "…" });
        var loaded = false;
        item.PropertyChanged += (_, e) =>
        {
            if (e.Property != TreeViewItem.IsExpandedProperty || !item.IsExpanded || loaded) return;
            loaded = true;
            item.Items.Clear();
            foreach (var folder in Subfolders(path)) item.Items.Add(Node(folder));
        };
        Show(box, path);
        return item;
    }

    private void Refresh(ItemCollection items)
    {
        foreach (var item in items.OfType<TreeViewItem>())
        {
            if (item is { Header: CheckBox box, Tag: string path }) Show(box, path);
            Refresh(item.Items);
        }
    }

    private void Show(CheckBox box, string path) => box.IsChecked = _selection.StateOf(path) switch
    {
        CheckState.Checked => true,
        CheckState.Unchecked => false,
        _ => null
    };

    // One walk of the whole folder notes every subfolder's size, so opening one later costs nothing.
    // The top-level folders' sizes show as each one finishes.
    private void Count(List<string> top)
    {
        _counting?.Cancel();
        var counting = _counting = new CancellationTokenSource();
        var cancel = counting.Token;
        var (root, excludes) = (Root, _excludes);
        ShowSummary();
        _ = Task.Run(() =>
        {
            try
            {
                var total = Measure(root, "", excludes, filesOnly: true, cancel);
                foreach (var folder in top)
                {
                    total += Measure(root, folder, excludes, filesOnly: false, cancel);
                    Dispatcher.UIThread.Post(() => { if (!cancel.IsCancellationRequested) ShowSizes(); });
                }
                Dispatcher.UIThread.Post(() =>
                {
                    if (cancel.IsCancellationRequested) return;
                    _total = total;
                    ShowSummary();
                });
            }
            catch (OperationCanceledException) { }
        }, cancel);
    }

    private long Measure(string root, string path, Excludes excludes, bool filesOnly, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        long total = 0;
        try
        {
            foreach (var entry in new DirectoryInfo(Path.Combine(root, path)).EnumerateFileSystemInfos("*", Options))
            {
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint) || excludes.IsExcluded(entry.Name)) continue;
                if (entry is FileInfo file) total += file.Length;
                else if (!filesOnly) total += Measure(root, path == "" ? entry.Name : Path.Combine(path, entry.Name), excludes, false, cancel);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        if (path != "") _sizes[path] = total;
        return total;
    }

    private void ShowSizes()
    {
        foreach (var (path, label) in _sizeLabels) ShowSize(path, label);
    }

    private void ShowSize(string path, TextBlock label) =>
        label.Text = !_sizes.TryGetValue(path, out var size) ? "…" : size == 0 ? "empty" : MainWindow.Size(size);

    private void ShowSummary()
    {
        if (_total is not { } total)
        {
            SummaryChanged?.Invoke("Adding up sizes…");
            return;
        }
        // Unchecked folders never overlap, so their sizes simply add up.
        var left = _selection.Skipped.Sum(s => _sizes.GetValueOrDefault(s));
        SummaryChanged?.Invoke($"Selected: {MainWindow.Size(total - left)} of {MainWindow.Size(total)}");
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _counting?.Cancel();
        base.OnDetachedFromVisualTree(e);
    }
}
