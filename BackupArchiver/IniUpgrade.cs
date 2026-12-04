using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace BackupArchiver;

/// <summary>
/// Safe, opt-in migration from any supported older INI to the embedded current
/// commented template. User parameter values are never inferred from comments.
/// Unknown active settings abort migration rather than being silently lost.
/// </summary>
internal static class IniUpgrade
{
    private const int TemplateVersion = 7;
    private const string ResourceName = "BackupArchiver.DefaultIni";
    private static readonly Regex VersionMark = new(
        @"^\s*[;#]\s*HealthyBackup\s+IniTemplateVersion\s*=\s*(\d+)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Multiline);
    private static readonly Regex Section = new(
        @"^\[\s*([^\]]+)\s*\]$", RegexOptions.CultureInvariant);
    private static readonly Regex Task = new(
        @"^Task(\d{1,2})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal sealed record Preview(string Path, byte[] OriginalHash, string NewText,
        int PreservedParameters, int NewParameters, bool NeedsUpdate);

    public static bool IsOutdated(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            string content = File.ReadAllText(path, new UTF8Encoding(false, true));
            Match match = VersionMark.Match(content);
            // Do not suggest downgrading an unknown newer configuration.
            if (match.Success && int.TryParse(match.Groups[1].Value, out int version) &&
                version > TemplateVersion) return false;
            if (!match.Success || match.Groups[1].Value != TemplateVersion.ToString()) return true;
            var current = Parse(content);
            var template = Parse(LoadTemplate());
            return template.Values.Any(section => !current.Values.TryGetValue(section.Key, out var fields) ||
                section.Value.Keys.Any(key => !fields.ContainsKey(key)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            // Leave a visible attempt available: clicking provides a specific error.
            return true;
        }
    }

    public static Preview Prepare(string path)
    {
        path = System.IO.Path.GetFullPath(path);
        byte[] bytes = File.ReadAllBytes(path);
        string existing = new UTF8Encoding(false, true).GetString(bytes.AsSpan(
            bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0));
        var mark = VersionMark.Match(existing);
        if (mark.Success && int.TryParse(mark.Groups[1].Value, out int version) && version > TemplateVersion)
            throw new InvalidDataException($"INI использует более новую схему (версия {version}); понижать её нельзя.");

        string templateText = LoadTemplate();
        var old = Parse(existing);
        var template = Parse(templateText);
        var unknown = old.Values.SelectMany(section =>
            section.Value.Keys.Where(key => !template.Values.TryGetValue(section.Key, out var expected) ||
                !expected.ContainsKey(key)).Select(key => $"[{section.Key}] {key}"))
            .ToArray();
        if (unknown.Length != 0)
            throw new InvalidDataException("Обнаружены неизвестные активные параметры. " +
                "Чтобы не потерять настройки, обновление остановлено: " +
                string.Join(", ", unknown.Take(12)) +
                (unknown.Length > 12 ? $" (и ещё {unknown.Length - 12})" : "") + ".");

        string sectionName = "";
        int existingCount = 0;
        int newCount = 0;
        var output = new StringBuilder(templateText.Length + 256);
        foreach (var line in ReadLines(templateText))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
                sectionName = CanonicalSection(trimmed[1..^1].Trim());
            int eq = trimmed.IndexOf('=');
            if (eq > 0 && !trimmed.StartsWith(';') && !trimmed.StartsWith('#') &&
                template.Values.TryGetValue(sectionName, out var templValues))
            {
                string key = trimmed[..eq].Trim();
                if (templValues.ContainsKey(key))
                {
                    if (old.Values.TryGetValue(sectionName, out var values) &&
                        values.TryGetValue(key, out string? value))
                    {
                        output.Append(key).Append('=').Append(value).AppendLine();
                        existingCount++;
                        continue;
                    }
                    newCount++;
                }
            }
            output.AppendLine(line);
        }
        var updatedText = output.ToString();
        bool outdated = !string.Equals(existing.Replace("\r\n", "\n"),
            updatedText.Replace("\r\n", "\n"), StringComparison.Ordinal);
        return new Preview(path, SHA256.HashData(bytes), updatedText,
            existingCount, newCount, outdated);
    }

    public static string Apply(Preview preview)
    {
        string path = preview.Path;
        string backupPath = path + ".bak." + DateTime.Now.ToString("yyyyMMdd_HHmmssfff") + "." +
            Guid.NewGuid().ToString("N")[..8];
        string tempPath = path + ".updating." + Guid.NewGuid().ToString("N") + ".tmp";
        if (!preview.NeedsUpdate) throw new InvalidDataException("Нечего обновлять.");
        if (!File.Exists(path) || !CryptographicOperations.FixedTimeEquals(
                SHA256.HashData(File.ReadAllBytes(path)), preview.OriginalHash))
            throw new InvalidDataException("INI изменился после предпросмотра; обновление отменено.");
        try
        {
            File.WriteAllText(tempPath, preview.NewText, new UTF8Encoding(false));
            var validation = IniReader.Read(tempPath);
            if (!validation.IsValid)
                throw new InvalidDataException("Результат не прошёл проверку конфигурации: " +
                    string.Join("; ", validation.Diagnostics
                        .Where(x => x.Importance == Importance.Error)
                        .Take(6).Select(x => x.Detail)));
            // The replacement and the backup are a single filesystem operation
            // on Windows; both names are on the same volume by construction.
            if (!CryptographicOperations.FixedTimeEquals(
                SHA256.HashData(File.ReadAllBytes(path)), preview.OriginalHash))
                throw new InvalidDataException("INI изменился во время подготовки; обновление отменено.");
            File.Replace(tempPath, path, backupPath, ignoreMetadataErrors: false);
            return backupPath;
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); }
            catch (IOException) { /* A failed cleanup must not hide the main error. */ }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static string LoadTemplate()
    {
        using var stream = typeof(IniUpgrade).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidDataException("В EXE отсутствует встроенный эталонный INI.");
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true), true);
        return reader.ReadToEnd();
    }

    private static IEnumerable<string> ReadLines(string text)
    {
        using var sr = new StringReader(text);
        string? line;
        while ((line = sr.ReadLine()) is not null) yield return line;
    }

    private sealed record IniContents(Dictionary<string, Dictionary<string, string>> Values);

    private static IniContents Parse(string text)
    {
        var sections = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        string? section = null;
        int lineNo = 0;
        foreach (var original in ReadLines(text))
        {
            lineNo++;
            string line = original.Trim();
            if (line.Length == 0 || line.StartsWith(';') || line.StartsWith('#')) continue;
            if (line.StartsWith('['))
            {
                var match = Section.Match(line);
                if (!match.Success) throw new InvalidDataException($"Строка {lineNo}: неверный заголовок секции.");
                section = CanonicalSection(match.Groups[1].Value.Trim());
                if (!sections.TryAdd(section, new(StringComparer.OrdinalIgnoreCase)))
                    throw new InvalidDataException($"Строка {lineNo}: повторная секция [{section}].");
                continue;
            }
            if (section is null)
                throw new InvalidDataException($"Строка {lineNo}: параметр указан вне секции.");
            int eq = line.IndexOf('=');
            if (eq < 1)
                throw new InvalidDataException($"Строка {lineNo}: ожидается имя=значение.");
            string key = line[..eq].Trim();
            string value = line[(eq + 1)..].Trim();
            if (!sections[section].TryAdd(key, value))
                throw new InvalidDataException($"Строка {lineNo}: повтор параметра {key}.");
        }
        return new IniContents(sections);
    }

    private static string CanonicalSection(string name)
    {
        if (name.Equals("General", StringComparison.OrdinalIgnoreCase)) return "General";
        var match = Task.Match(name);
        if (match.Success && int.TryParse(match.Groups[1].Value, out int n) && n is >= 1 and <= 20)
            return $"Task{n:00}";
        return name;
    }
}
