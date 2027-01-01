using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using BackupDancer.Core;

namespace BackupDancer;

internal sealed class JobEditor
{
    private readonly CheckBox _global = new() { Content = "Use global exclusions" };
    private readonly TextBox _rules = new() { AcceptsReturn = true, Height = 112, FontSize = 12 };
    private readonly ComboBox _mode = new() { ItemsSource = new[] { "Use global schedule", "At regular intervals", "Daily or weekly", "Manual only" } };
    private readonly NumericUpDown _every = new() { Minimum = 1, Maximum = 999, FormatString = "0", Width = 120 };
    private readonly ComboBox _unit = new() { ItemsSource = new[] { "minutes", "hours", "days" } };
    private static readonly int[] UnitMinutes = [1, 60, 1440];
    private readonly ComboBox _day = new() { ItemsSource = new[] { "Every day" }.Concat(Enum.GetNames<DayOfWeek>()).ToArray() };
    private readonly TimePicker _time = new();
    private readonly ComboBox _watch = new() { ItemsSource = new[] { "Use global monitoring setting", "Send changes as they happen", "Off" } };
    public TabItem Filters { get; }
    public TabItem Schedule { get; }
    public event Action? FiltersChanged;

    public JobEditor(JobSettings job)
    {
        _global.IsChecked = job.UseGlobal;
        _rules.Text = string.Join(Environment.NewLine, job.Excludes ?? []);
        _rules.PlaceholderText = "**/bin/Debug/**";
        _rules.TextChanged += (_, _) => FiltersChanged?.Invoke();
        _global.IsCheckedChanged += (_, _) => FiltersChanged?.Invoke();
        var reset = new Button { Content = "Restore defaults", Classes = { "quiet" } };
        reset.Click += (_, _) => { _global.IsChecked = true; _rules.Text = ""; };
        var developer = new Button { Content = "Developer defaults", Classes = { "quiet" } };
        developer.Click += (_, _) => _rules.Text = string.Join(Environment.NewLine,
            Rules().Union(Excludes.DeveloperDefaults, StringComparer.OrdinalIgnoreCase));
        Filters = new TabItem { Header = "Exclusions", Content = new StackPanel { Spacing = 6, Children =
        {
            Row(_global, developer, reset),
            Hint("Additional exclusions for this folder, one per line. Names match anywhere. Paths start at the backup root. * and ? match within a name; ** spans folders."),
            _rules,
            Hint("Developer defaults skip .git, including unpushed commits and stashes. Excluded files are removed from the backup on the next full check.")
        }}};

        _mode.SelectedIndex = (int)job.Mode;
        _unit.SelectedIndex = Array.FindLastIndex(UnitMinutes, unit => job.Minutes % unit == 0);
        _every.Value = job.Minutes / UnitMinutes[_unit.SelectedIndex];
        _day.SelectedIndex = job.Day is { } day ? (int)day + 1 : 0;
        _time.SelectedTime = TimeSpan.FromMinutes(job.At);
        _watch.SelectedIndex = job.Watch switch { true => 1, false => 2, null => 0 };
        var interval = Row(Hint("Interval"), _every, _unit, Hint("Minimum 5 minutes"));
        _unit.SelectionChanged += (_, _) => _every.Minimum = _unit.SelectedIndex == 0 ? 5 : 1;
        _every.Minimum = _unit.SelectedIndex == 0 ? 5 : 1;
        var scheduled = Row(_day, Hint("at"), _time);
        var hint = Hint("");
        void Update()
        {
            var mode = (ScanMode)_mode.SelectedIndex;
            interval.IsVisible = mode == ScanMode.Interval;
            scheduled.IsVisible = mode == ScanMode.Scheduled;
            _watch.IsEnabled = mode != ScanMode.Manual;
            hint.Text = _watch.IsEnabled ? "Full checks also run when the backup starts. Monitoring sends changes between checks."
                : "Monitoring and automatic checks are off. Use Sync now to run this backup.";
        }
        Update();
        _mode.SelectionChanged += (_, _) => Update();
        Schedule = new TabItem { Header = "Schedule", Content = new StackPanel { Spacing = 9, Children =
        {
            Hint("Full checks"), _mode, interval, scheduled, Hint("Real-time monitoring"), _watch, hint
        }}};
    }

    private static TextBlock Hint(string text) => new() { Text = text, FontSize = 12, TextWrapping = TextWrapping.Wrap,
        VerticalAlignment = VerticalAlignment.Center, Opacity = 0.8 };

    private static StackPanel Row(params Control[] controls)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        row.Children.AddRange(controls);
        return row;
    }

    private string[] Rules() => (_rules.Text ?? "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    public JobSettings Read()
    {
        var rules = Rules();
        return new JobSettings(_global.IsChecked == true, rules.Length == 0 ? null : rules,
            _watch.SelectedIndex switch { 1 => true, 2 => false, _ => null }, (ScanMode)_mode.SelectedIndex,
            (int)(_every.Value ?? _every.Minimum) * UnitMinutes[_unit.SelectedIndex], _day.SelectedIndex > 0 ? (DayOfWeek)(_day.SelectedIndex - 1) : null,
            (int)(_time.SelectedTime ?? TimeSpan.FromHours(2)).TotalMinutes);
    }
}
