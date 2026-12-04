using System.Drawing;
using System.Text.Json;

namespace BackupArchiver;

// UI configuration is deliberately kept separate from the user-selected backup INI.
// It contains ONLY window geometry and table column layout; never source/dest data or secrets.
internal sealed class UiSettings
{
    public Rectangle? WindowBounds { get; set; }
    public int LayoutVersion { get; set; } = 1;
    public double DiagnosticsTopRatio { get; set; } = 0.76;
    public double FilesTopRatio { get; set; } = 0.68;
    public List<UiColumnSettings> FileColumns { get; set; } = [];
    public List<UiColumnSettings> ProblemColumns { get; set; } = [];
    public Rectangle? SimulationWindowBounds { get; set; }
    public List<UiColumnSettings> SimulationColumns { get; set; } = [];
    public Dictionary<string, int> SimulationRowHeights { get; set; } = new(StringComparer.Ordinal);
}

internal sealed class UiColumnSettings
{
    public string Name { get; set; } = "";
    public int DisplayIndex { get; set; }
    public int Width { get; set; }
}

internal static class UiSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static UiSettings Load(string path)
    {
        if (!File.Exists(path)) return new UiSettings();
        try
        {
            return JsonSerializer.Deserialize<UiSettings>(File.ReadAllText(path), JsonOptions)
                ?? new UiSettings();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // A malformed layout must not prevent using the backup scanner.
            return new UiSettings();
        }
    }

    public static void Save(string path, UiSettings settings)
    {
        // A single JSON file beside the EXE, updated immediately after a UI change.
        // Atomic rename prevents a truncated preferences file if the app is interrupted.
        string temporary = path + "." + Environment.ProcessId + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(settings, JsonOptions));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch (IOException) { }
        }
    }
}
