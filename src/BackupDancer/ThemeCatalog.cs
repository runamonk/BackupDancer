using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia.Media;
using BackupDancer.Core;

namespace BackupDancer;

// Same themes.json format as Brain Pending, so a palette can be copied across.
internal sealed class ThemeCatalog(string folder)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true, PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public string FilePath { get; } = Path.Combine(folder, "themes.json");
    public IReadOnlyList<AppColorTheme> Themes { get; private set; } = AppThemes.All;

    public AppColorTheme Resolve(AppSettings settings, bool? systemDark = null)
    {
        var fallback = AppThemes.Resolve(settings, systemDark);
        return Themes.FirstOrDefault(t => string.Equals(t.Name, settings.ColorTheme, StringComparison.OrdinalIgnoreCase))
            ?? Themes.FirstOrDefault(t => t.Name == fallback.Name)
            ?? fallback;
    }

    public void EnsureFile()
    {
        if (!File.Exists(FilePath)) AtomicFile.WriteAllText(FilePath, JsonSerializer.Serialize(AppThemes.All, JsonOptions) + Environment.NewLine);
    }

    // Only publishes a fully valid catalog; a broken file keeps the current themes.
    // Built-ins as they used to ship. An unchanged copy of one that was dropped leaves the file, unless it's the one in use;
    // an unchanged copy of one that was restyled is swapped for the new look in its place.
    private static readonly AppColorTheme[] Retired =
    [
        new("Tokyo Night", true, "#1A1B26", "#C0CAF5", "#7AA2F7", "#283457", "#7DCFFF", "#3B4261", "#BB9AF7", Code: "#24283B"),
        new("Futura", true, "#292C34", "#F5F0E5", "#F2B134", "#514634", "#F2C66D", "#75613C", "#80CBC4", Code: "#393C42"),
        new("Midnight", true, "#182238", "#E2E9F7", "#729EFF", "#2D4269", "#91B7FF", "#405D8A", "#82CFFF", Code: "#283247"),
        new("Titanium", true, "#302F3F", "#F0EBF7", "#C293EF", "#514365", "#D3AEF2", "#75608C", "#E6A0D8", Code: "#3F3E4E")
    ];

    public void Reload(string? inUse = null)
    {
        EnsureFile();
        var themes = Parse(File.ReadAllText(FilePath));
        // The file is written once, so built-ins added later are put in it here, and retired ones taken out.
        var kept = themes
            .Select(t => Retired.Contains(t) && AppThemes.All.FirstOrDefault(b => string.Equals(b.Name, t.Name, StringComparison.OrdinalIgnoreCase)) is { } now ? now : t)
            .Where(t => !Retired.Contains(t) || string.Equals(t.Name, inUse, StringComparison.OrdinalIgnoreCase)).ToList();
        var added = AppThemes.All.Where(b => !kept.Any(t => string.Equals(t.Name, b.Name, StringComparison.OrdinalIgnoreCase))).ToList();
        if (!kept.SequenceEqual(themes) || added.Count > 0)
        {
            themes = [.. kept, .. added];
            AtomicFile.WriteAllText(FilePath, JsonSerializer.Serialize(themes, JsonOptions) + Environment.NewLine);
        }
        Themes = themes;
    }

    // The editor's save: refused if the file changed since the editor read it. The old file is kept as a .bak.
    public void SaveText(string json, string original)
    {
        var themes = Parse(json);
        if (!File.Exists(FilePath) || File.ReadAllText(FilePath) != original)
            throw new IOException("The theme file changed outside this window. Reopen the editor to load those changes before saving.");
        File.Copy(FilePath, FilePath + $".{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.bak");
        AtomicFile.WriteAllText(FilePath, json);
        Themes = themes;
    }

    internal static string Serialize(IEnumerable<AppColorTheme> themes) =>
        JsonSerializer.Serialize(themes, JsonOptions) + Environment.NewLine;

    internal static AppColorTheme[] Parse(string json)
    {
        var themes = JsonSerializer.Deserialize<AppColorTheme[]>(json, JsonOptions);
        if (themes == null || themes.Length == 0) throw new InvalidDataException("Themes must be a non-empty JSON array.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var theme in themes)
        {
            if (theme == null || string.IsNullOrWhiteSpace(theme.Name) || theme.Name != theme.Name.Trim())
                throw new InvalidDataException("Every theme needs a name without leading or trailing spaces.");
            if (!names.Add(theme.Name)) throw new InvalidDataException($"Duplicate theme name: {theme.Name}.");
            foreach (var property in typeof(AppColorTheme).GetProperties().Where(p => p.PropertyType == typeof(string) && p.Name != "Name"))
            {
                var value = (string?)property.GetValue(theme);
                if (value == null && property.Name is nameof(AppColorTheme.Swatch) or nameof(AppColorTheme.Code) or nameof(AppColorTheme.Tooltip)
                    or nameof(AppColorTheme.AccentText) or nameof(AppColorTheme.Notice) or nameof(AppColorTheme.NoticeText) or nameof(AppColorTheme.Error)) continue; // Optional.
                if (value == null || !Color.TryParse(value, out _))
                    throw new InvalidDataException($"Theme '{theme.Name}' has an invalid or missing {property.Name} color.");
            }
        }
        return themes;
    }
}
