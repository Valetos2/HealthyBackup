using System.Text.Json;

namespace BackupArchiver;

/// <summary>Manual chain beginnings are identifiers, never file handles.</summary>
internal static class ChainStartOverrides
{
    public sealed record Entry(string Profile, int TaskNumber, string Series, string FileName);
    private static readonly object Gate = new();
    private static string PathName => Path.Combine(Program.Home, "chain-overrides.json");
    private static string Key(int taskNumber, string series) => taskNumber + "|" + series.ToUpperInvariant();

    public static Dictionary<string, string> Read(string profile)
    {
        lock (Gate)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in Load())
                if (string.Equals(e.Profile, System.IO.Path.GetFullPath(profile), StringComparison.OrdinalIgnoreCase))
                    result[Key(e.TaskNumber, e.Series)] = e.FileName;
            return result;
        }
    }

    public static void Set(string profile, int taskNumber, string series, string? fileName)
    {
        lock (Gate)
        {
            profile = System.IO.Path.GetFullPath(profile);
            var rows = Load();
            rows.RemoveAll(e => string.Equals(e.Profile, profile, StringComparison.OrdinalIgnoreCase) &&
                e.TaskNumber == taskNumber && e.Series.Equals(series, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(fileName)) rows.Add(new Entry(profile, taskNumber, series, fileName));
            string tmp = PathName + ".writing." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(tmp, JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = true }));
                if (File.Exists(PathName)) File.Replace(tmp, PathName, null);
                else File.Move(tmp, PathName);
            }
            finally { if (File.Exists(tmp)) File.Delete(tmp); }
        }
    }

    public static int LatestStart<T>(IReadOnlyList<T> ordered, Func<T, string> name,
        Func<T, long> bytes, Dictionary<string, string> overrides, int taskNumber, string series)
    {
        if (overrides.TryGetValue(Key(taskNumber, series), out string? chosen))
        {
            for (int i = 0; i < ordered.Count; i++)
                if (string.Equals(name(ordered[i]), chosen, StringComparison.OrdinalIgnoreCase)) return i;
        }
        return ChainAnalyzer.Analyze(ordered.Select(bytes).ToArray()).LatestStart;
    }

    private static List<Entry> Load()
    {
        if (!File.Exists(PathName)) return [];
        return JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(PathName)) ?? [];
    }
}
