using System.Text;
using System.Text.RegularExpressions;

namespace BackupArchiver;

internal static class IniReader
{
    private sealed record RawLine(int Number, string Value);
    private static readonly StringComparer KeyCmp = StringComparer.OrdinalIgnoreCase;
    private static readonly string[] GeneralKeys =
    ["Extensions", "Recursive", "MinFileAgeMinutes", "TailCheckBytes", "LargeFileThresholdGiB", "CopyBufferMiB", "RefreshSeconds", "ArchiveLevel", "HistoryAnchorMinDays", "AutoPlanMaxAgeDays", "CheckArchiveStructure", "FullCopySha256", "VerifyNewArchive",
     "ScanVerifyArchives", "ScanVerifyArchivesPerTask", "ScanVerifyArchivesMaxGiB",
     "ScanCompareCopies", "ScanCompareCopiesPerTask", "ScanCompareCopiesMaxGiB", "ScanResumeChecks", "ScanRecheckDays"];
    private static readonly string[] TaskKeys =
    ["Enabled", "Name", "Source", "Destination", "Mode", "PasswordMode", "AppendPwdSuffix", "AutoPlanMaxAgeDays"];

    public static ConfigReadResult Read(string path)
    {
        List<Diagnostic> errors = [];
        Dictionary<string, List<RawLine>> sections = new(KeyCmp);
        if (!File.Exists(path))
        {
            return new ConfigReadResult
            {
                Diagnostics = [new Diagnostic { Scope = "INI", Importance = Importance.Error,
                    Detail = $"Файл настроек отсутствует: {path}" }]
            };
        }

        try
        {
            var section = "";
            int lineNo = 0;
            foreach (var raw in File.ReadLines(path, new UTF8Encoding(false, true)))
            {
                lineNo++;
                var s = raw.Trim();
                if (s.Length == 0 || s.StartsWith(';') || s.StartsWith('#')) continue;
                if (s.StartsWith('['))
                {
                    if (!s.EndsWith(']') || s.Length < 3)
                    {
                        errors.Add(Err("INI", $"Строка {lineNo}: ошибочный заголовок секции."));
                        section = "";
                        continue;
                    }
                    section = s[1..^1].Trim();
                    if (!sections.TryAdd(section, []))
                        errors.Add(Err("INI", $"Строка {lineNo}: повторная секция [{section}]."));
                    continue;
                }
                if (string.IsNullOrEmpty(section))
                {
                    errors.Add(Err("INI", $"Строка {lineNo}: параметр вне секции."));
                    continue;
                }
                sections[section].Add(new RawLine(lineNo, raw));
            }
        }
        catch (Exception ex)
        {
            errors.Add(Err("INI", $"Не удалось прочитать файл: {ex.Message}"));
            return new ConfigReadResult { Diagnostics = errors };
        }

        foreach (var section in sections.Keys)
        {
            if (section.Equals("General", StringComparison.OrdinalIgnoreCase)) continue;
            var m = Regex.Match(section, @"^Task(\d{1,2})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (!m.Success || !int.TryParse(m.Groups[1].Value, out int num) || num < 1 || num > 20)
                errors.Add(Err("INI", $"Неизвестная секция [{section}]. Допустимо [General], [Task01]…[Task20]."));
        }

        var general = ReadSection("General", sections.GetValueOrDefault("General") ?? [], GeneralKeys, errors);
        var options = ParseGeneral(general, errors);
        List<TaskOptions> tasks = [];
        for (int i = 1; i <= 20; i++)
        {
            string id = $"Task{i:00}";
            // Разрешаем также [Task1], но не оба варианта сразу.
            string shortId = $"Task{i}";
            bool hasLong = sections.TryGetValue(id, out var longRows);
            bool hasShort = sections.TryGetValue(shortId, out var shortRows);
            if (hasLong && hasShort && !id.Equals(shortId, StringComparison.OrdinalIgnoreCase))
            {
                errors.Add(Err(id, "Секция одновременно указана в двух формах имени."));
                continue;
            }
            var lines = hasLong ? longRows! : hasShort ? shortRows! : null;
            if (lines is null) continue;

            // В выключенном задании игнорируется ВЕСЬ мусор, кроме Enabled.
            var enabledValues = lines.Select(l => (l, eq: l.Value.IndexOf('=')))
                .Where(t => t.eq > 0 && t.l.Value[..t.eq].Trim().Equals("Enabled", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (enabledValues.Count != 1)
            {
                errors.Add(Err(id, "Enabled должен присутствовать ровно один раз и иметь значение 0 или 1."));
                continue;
            }
            string enabled = enabledValues[0].l.Value[(enabledValues[0].eq + 1)..].Trim();
            if (enabled != "0" && enabled != "1")
            {
                errors.Add(Err(id, $"Неверный Enabled='{enabled}'. Допустимо только 0 или 1."));
                continue;
            }
            if (enabled == "0") continue;

            var values = ReadSection(id, lines, TaskKeys, errors);
            var parsed = ParseTask(id, i, values, errors);
            if (parsed != null) tasks.Add(parsed);
        }

        // Запрещаем писать результат прямо в источник и дважды использовать один target-каталог.
        foreach (var t in tasks)
        {
            if (PathsOverlap(t.Source, t.Destination))
                errors.Add(Err(t.DisplayId, "Source и Destination совпадают либо вложены друг в друга."));
        }
        for (int i = 0; i < tasks.Count; i++)
            for (int j = i + 1; j < tasks.Count; j++)
                if (string.Equals(tasks[i].Destination, tasks[j].Destination, StringComparison.OrdinalIgnoreCase))
                    errors.Add(Err("INI", $"{tasks[i].DisplayId} и {tasks[j].DisplayId} используют одинаковую Destination. Разделите каталоги."));

        return new ConfigReadResult
        {
            Config = errors.Any(d => d.Importance == Importance.Error) ? null :
                new Configuration { General = options, Tasks = tasks },
            Diagnostics = errors
        };
    }

    private static Dictionary<string, string> ReadSection(string name, List<RawLine> lines,
        string[] allowed, List<Diagnostic> errors)
    {
        Dictionary<string, string> d = new(KeyCmp);
        foreach (var l in lines)
        {
            int eq = l.Value.IndexOf('=');
            if (eq <= 0)
            {
                errors.Add(Err(name, $"Строка {l.Number}: требуется параметр=значение."));
                continue;
            }
            string key = l.Value[..eq].Trim();
            string value = l.Value[(eq + 1)..].Trim();
            if (!allowed.Contains(key, KeyCmp))
            {
                errors.Add(Err(name, $"Строка {l.Number}: неизвестный параметр '{key}'."));
                continue;
            }
            if (!d.TryAdd(key, value))
                errors.Add(Err(name, $"Строка {l.Number}: повторный параметр '{key}'."));
        }
        return d;
    }

    private static GeneralOptions ParseGeneral(Dictionary<string, string> d, List<Diagnostic> errors)
    {
        int age = Number("MinFileAgeMinutes", 15, 0, 10080);
        int tail = Number("TailCheckBytes", 10240, 1024, 1048576);
        int threshold = Number("LargeFileThresholdGiB", 10, 1, 10000);
        int buffer = Number("CopyBufferMiB", 4, 1, 64);
        int refresh = Number("RefreshSeconds", 3, 1, 60);
        int level = Number("ArchiveLevel", 1, 0, 9);
        int historyDays = Number("HistoryAnchorMinDays", 14, 1, 3650);
        int autoPlanDays = Number("AutoPlanMaxAgeDays", 14, 0, 3650);
        int checkArchive = Number("CheckArchiveStructure", 0, 0, 1);
        int fullCopyHash = Number("FullCopySha256", 0, 0, 1);
        int verifyNew = Number("VerifyNewArchive", 1, 0, 1);
        int scanArchives = Number("ScanVerifyArchives", 0, 0, 1);
        int scanArchiveCount = Number("ScanVerifyArchivesPerTask", 2, 0, 100);
        int scanArchiveSize = Number("ScanVerifyArchivesMaxGiB", 10, 0, 100000);
        int scanCopies = Number("ScanCompareCopies", 0, 0, 1);
        int scanCopyCount = Number("ScanCompareCopiesPerTask", 2, 0, 100);
        int scanCopySize = Number("ScanCompareCopiesMaxGiB", 10, 0, 100000);
        int resumeChecks = Number("ScanResumeChecks", 1, 0, 1);
        int recheckDays = Number("ScanRecheckDays", 90, 0, 3650);
        int recursive = Number("Recursive", 0, 0, 0);
        _ = recursive;
        var patterns = d.GetValueOrDefault("Extensions", "*.7z;*.dt").Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        List<string> ext = [];
        foreach (var pat in patterns)
        {
            if (!Regex.IsMatch(pat, @"^\*\.[A-Za-z0-9]+$"))
                errors.Add(Err("General", $"Extensions: недопустимая маска '{pat}' (пример: *.7z)."));
            else ext.Add(pat[1..].ToLowerInvariant());
        }
        if (ext.Count == 0) errors.Add(Err("General", "Extensions: требуется хотя бы одно расширение."));
        return new GeneralOptions { Extensions = ext.Distinct().ToArray(), MinFileAgeMinutes = age,
            TailCheckBytes = tail, LargeFileThresholdGiB = threshold, CopyBufferMiB = buffer,
            RefreshSeconds = refresh, ArchiveLevel = level, HistoryAnchorMinDays = historyDays,
            AutoPlanMaxAgeDays = autoPlanDays, CheckArchiveStructure = checkArchive == 1,
            FullCopySha256 = fullCopyHash == 1, VerifyNewArchive = verifyNew == 1,
            ScanVerifyArchives = scanArchives == 1, ScanVerifyArchivesPerTask = scanArchiveCount,
            ScanVerifyArchivesMaxGiB = scanArchiveSize, ScanCompareCopies = scanCopies == 1,
            ScanCompareCopiesPerTask = scanCopyCount, ScanCompareCopiesMaxGiB = scanCopySize,
            ScanResumeChecks = resumeChecks == 1, ScanRecheckDays = recheckDays };

        int Number(string key, int def, int min, int max)
        {
            string str = d.GetValueOrDefault(key, def.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (!int.TryParse(str, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out int result) || result < min || result > max)
            {
                errors.Add(Err("General", $"{key}='{str}': требуется целое число от {min} до {max}."));
                return def;
            }
            return result;
        }
    }

    private static TaskOptions? ParseTask(string id, int index, Dictionary<string, string> d,
        List<Diagnostic> errors)
    {
        int before = errors.Count;
        string name = d.GetValueOrDefault("Name", "");
        if (name.Length > 100 || name.Any(char.IsControl))
            errors.Add(Err(id, "Name: допускается русское или другое название длиной до 100 символов, без управляющих символов."));
        string source = ReadPath("Source");
        string destination = ReadPath("Destination");
        string mode = Required("Mode").ToLowerInvariant();
        string passwordMode = d.GetValueOrDefault("PasswordMode", "none").ToLowerInvariant();
        string suffix = d.GetValueOrDefault("AppendPwdSuffix", "0");
        int? autoPlanMaxAgeDays = null;
        if (d.TryGetValue("AutoPlanMaxAgeDays", out string? daysText) &&
            !string.IsNullOrWhiteSpace(daysText))
        {
            if (!int.TryParse(daysText, System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out int days) ||
                days is < 0 or > 3650)
                errors.Add(Err(id, "AutoPlanMaxAgeDays: требуется целое число от 0 до 3650 или пустое значение (наследовать General)."));
            else
                autoPlanMaxAgeDays = days;
        }
        if (mode is not ("copy" or "archive")) errors.Add(Err(id, "Mode: допустимо copy либо archive."));
        if (passwordMode is not ("none" or "optional" or "required"))
            errors.Add(Err(id, "PasswordMode: допустимо none, optional, required."));
        if (suffix is not ("0" or "1")) errors.Add(Err(id, "AppendPwdSuffix: допустимо 0 либо 1."));
        if (mode == "copy" && passwordMode != "none") errors.Add(Err(id, "Для Mode=copy требуется PasswordMode=none."));
        if (mode == "copy" && suffix == "1") errors.Add(Err(id, "Для Mode=copy требуется AppendPwdSuffix=0."));
        if (errors.Count != before) return null;
        return new TaskOptions { Number = index, Name = name, Source = source, Destination = destination,
            Mode = mode == "copy" ? WorkMode.Copy : WorkMode.Archive,
            PasswordMode = passwordMode switch { "required" => PasswordPolicy.Required,
                "optional" => PasswordPolicy.Optional, _ => PasswordPolicy.None },
            AppendPwdSuffix = suffix == "1", AutoPlanMaxAgeDays = autoPlanMaxAgeDays };

        string Required(string key)
        {
            if (!d.TryGetValue(key, out string? value) || string.IsNullOrWhiteSpace(value))
            {
                errors.Add(Err(id, $"Отсутствует обязательный параметр {key}."));
                return "";
            }
            return value;
        }
        string ReadPath(string key)
        {
            string raw = Required(key);
            if (raw.Length >= 2 && raw.StartsWith('"') && raw.EndsWith('"')) raw = raw[1..^1];
            raw = Environment.ExpandEnvironmentVariables(raw);
            if (!Path.IsPathFullyQualified(raw))
            {
                errors.Add(Err(id, $"{key}: требуется абсолютный путь с буквой диска либо UNC, получено '{raw}'."));
                return raw;
            }
            try
            {
                return Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));
            }
            catch (Exception ex)
            {
                errors.Add(Err(id, $"{key}: некорректный путь: {ex.Message}"));
                return raw;
            }
        }
    }

    private static bool PathsOverlap(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0) return false;
        string aa = Path.TrimEndingDirectorySeparator(a) + Path.DirectorySeparatorChar;
        string bb = Path.TrimEndingDirectorySeparator(b) + Path.DirectorySeparatorChar;
        return aa.StartsWith(bb, StringComparison.OrdinalIgnoreCase) ||
               bb.StartsWith(aa, StringComparison.OrdinalIgnoreCase);
    }
    private static Diagnostic Err(string scope, string detail) => new() { Scope = scope, Detail = detail, Importance = Importance.Error };
}
