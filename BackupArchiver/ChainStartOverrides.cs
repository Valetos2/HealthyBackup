using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BackupArchiver;

// The source directory and series identify a chain, not a destination/profile.
internal static class ChainStartOverrides
{
    public sealed record Entry(string Profile, int TaskNumber, string Series, string FileName);
    public sealed class Store
    {
        public Dictionary<string, Dictionary<string, bool>> Rules { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Conflicts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Imported { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }
    public sealed record State(Dictionary<string, Dictionary<string, bool>> Rules, string Revision, string[] Conflicts);
    private static string LegacyPath => Path.Combine(Program.Home, "chain-overrides.json");
    private static string PathName => Path.Combine(Program.Home, "chain-overrides-v2.json");
    internal static string Key(string source, string series) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(source)) + "|" + series;
    private static string Revision() => File.Exists(PathName) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(PathName))) : "empty";
    private static T Locked<T>(Func<T> action)
    {
        string name = @"Global\BackupArchiver.ChainOverrides." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(PathName.ToUpperInvariant())));
        using var mutex = new Mutex(false, name);
        bool held;
        try { held = mutex.WaitOne(TimeSpan.FromSeconds(15)); }
        catch (AbandonedMutexException) { held = true; }
        if (!held) throw new IOException("Хранилище границ цепочек занято.");
        try { return action(); }
        finally { mutex.ReleaseMutex(); }
    }
    private static Store Load()
    {
        if (!File.Exists(PathName)) return new();
        var raw = JsonSerializer.Deserialize<Store>(File.ReadAllText(PathName)) ?? throw new InvalidDataException("Пустое хранилище цепочек.");
        if (raw.Rules is null || raw.Conflicts is null || raw.Imported is null || raw.Rules.Values.Any(v => v is null))
            throw new InvalidDataException("Некорректное хранилище цепочек.");
        return new Store {
            Rules = raw.Rules.ToDictionary(x => x.Key, x => new Dictionary<string, bool>(x.Value, StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase),
            Conflicts = new(raw.Conflicts, StringComparer.OrdinalIgnoreCase), Imported = new(raw.Imported, StringComparer.OrdinalIgnoreCase)
        };
    }
    private static void Save(Store store)
    {
        string tmp = PathName + ".writing." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(store, new JsonSerializerOptions { WriteIndented = true }));
            if (File.Exists(PathName)) File.Replace(tmp, PathName, null);
            else File.Move(tmp, PathName);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }
    // Legacy selection had no inventory/time boundary. Import only the explicit full,
    // never infer that files created after that old edit are incremental.
    private static void Migrate(Store store)
    {
        if (!File.Exists(LegacyPath)) return;
        var old = JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(LegacyPath)) ?? [];
        var pending = new List<(string Key, string Id, string File)>();
        foreach (var e in old)
        {
            if (e is null || string.IsNullOrWhiteSpace(e.Profile) || string.IsNullOrWhiteSpace(e.Series) || string.IsNullOrWhiteSpace(e.FileName))
                throw new InvalidDataException("Некорректная запись старых границ цепочек.");
            string id = string.Join("|", e.Profile, e.TaskNumber, e.Series, e.FileName);
            if (store.Imported.Contains(id) || !File.Exists(e.Profile)) continue;
            var cfg = IniReader.Read(e.Profile);
            if (!cfg.IsValid || cfg.Config is null) continue;
            var task = cfg.Config.Tasks.FirstOrDefault(t => t.Number == e.TaskNumber);
            if (task is null) continue;
            pending.Add((Key(task.Source, e.Series), id, e.FileName));
        }
        if (pending.Count == 0) return;
        foreach (var group in pending.GroupBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
        {
            var names = group.Select(x => x.File).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (names.Length != 1 || (store.Rules.TryGetValue(group.Key, out var existing) &&
                (existing.Count != 1 || !existing.TryGetValue(names[0], out bool full) || !full)))
                store.Conflicts.Add(group.Key);
            else if (!store.Rules.ContainsKey(group.Key)) store.Rules[group.Key] = new(StringComparer.OrdinalIgnoreCase) { [names[0]] = true };
            foreach (var e in group) store.Imported.Add(e.Id);
        }
        Save(store);
    }
    public static State Read() => Locked(() => { var store = Load(); Migrate(store); return new State(store.Rules, Revision(), store.Conflicts.ToArray()); });
    public static bool IsCurrent(string revision)
    {
        try { return revision.Length > 0 && Locked(() => { var s = Load(); Migrate(s); return Revision() == revision; }); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return false; }
    }
    // Reset clears this series only. Selecting a latest beginning classifies only
    // the filenames already visible in this inventory, not any future full archive.
    public static State Set(string source, string series, string? fileName, IEnumerable<string> laterNames, bool? explicitFull = null) => Locked(() =>
    {
        var store = Load(); Migrate(store); string key = Key(source, series);
        if (fileName is null) store.Rules.Remove(key);
        else
        {
            if (store.Conflicts.Contains(key) || !store.Rules.TryGetValue(key, out var rules))
                store.Rules[key] = rules = new(StringComparer.OrdinalIgnoreCase);
            rules[fileName] = explicitFull ?? true;
            if (explicitFull is null) foreach (var later in laterNames) rules[later] = false;
        }
        store.Conflicts.Remove(key); Save(store);
        return new State(store.Rules, Revision(), store.Conflicts.ToArray());
    });
    public static ChainAnalyzer.Analysis Analyze<T>(IReadOnlyList<T> ordered, Func<T, string> name,
        Func<T, long> bytes, Dictionary<string, Dictionary<string, bool>> rules, string source, string series)
    {
        rules.TryGetValue(Key(source, series), out var map);
        var sizes = ordered.Select(x => map is not null && map.TryGetValue(name(x), out bool full) && !full ? 0L : bytes(x)).ToArray();
        var analysis = ChainAnalyzer.Analyze(sizes);
        var starts = analysis.FullStarts.ToHashSet(); bool manualFull = false;
        for (int i = 0; i < ordered.Count; i++)
            if (map is not null && map.TryGetValue(name(ordered[i]), out bool full))
            {
                if (full) { starts.Add(i); manualFull = true; }
                else starts.Remove(i);
            }
        return new ChainAnalyzer.Analysis(starts.OrderBy(i => i).ToArray(), analysis.Confident || manualFull);
    }
}
