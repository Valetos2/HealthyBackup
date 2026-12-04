using System.Text.RegularExpressions;

namespace BackupArchiver;

internal static class NameLogic
{
    private static readonly Regex LongDate = new(@"(?<!\d)(?<y>20\d{2})[-_.]?(?<m>0[1-9]|1[0-2])[-_.]?(?<d>0[1-9]|[12]\d|3[01])(?!\d)", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex ShortDate = new(@"(?<!\d)(?<y>\d{2})(?<m>0[1-9]|1[0-2])(?<d>0[1-9]|[12]\d|3[01])(?!\d)", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex SanitizedSuffix = new(@"(?:(?:_repacked|_pwd)+|_2)+$", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static SourceItem Parse(FileInfo file)
    {
        string stem = Path.GetFileNameWithoutExtension(file.Name);
        // _2 may be a genuine source-side name (e.g. "База_260715 2.dt").
        // Remove it only for possible archive suffixes, not for .dt sources.
        stem = file.Extension.Equals(".7z", StringComparison.OrdinalIgnoreCase)
            ? SanitizedSuffix.Replace(stem, "")
            : Regex.Replace(stem, @"(?:_repacked|_pwd)+$", "", RegexOptions.IgnoreCase);
        Match m = LongDate.Match(stem);
        bool shortDate = false;
        if (!m.Success) { m = ShortDate.Match(stem); shortDate = true; }
        DateTime? parsed = null;
        if (m.Success)
        {
            try
            {
                int year = int.Parse(m.Groups["y"].Value);
                if (shortDate) year += 2000;
                int month = int.Parse(m.Groups["m"].Value);
                int day = int.Parse(m.Groups["d"].Value);
                parsed = new DateTime(year, month, day);
            }
            catch (ArgumentOutOfRangeException) { }
        }
        string series = (parsed is not null ? stem[..m.Index] : stem).Trim(' ', '-', '_', '.');
        // A filename consisting solely of a valid date (260106.7z, 2026-01-06.dt)
        // belongs to the SAME date-only series as its neighbours, not to a
        // separate one-file series named "260106".
        if (series.Length == 0)
            series = parsed is not null ? "(файлы без префикса)" : stem;

        if (parsed is null)
            return new SourceItem { File = file, Series = series, OrderDate = file.LastWriteTime,
                DateLabel = $"{file.LastWriteTime:dd.MM.yyyy HH:mm} (по файлу)", DateFromName = false };

        string trailing = stem[(m.Index + m.Length)..].ToLowerInvariant();
        // В пределах одного дня сортируем по времени СОЗДАНИЯ исходного файла.
        // Для destination-only это время соответствующего файла назначения.
        var created = file.CreationTime;
        var order = parsed.Value.Add(created.TimeOfDay);
        return new SourceItem { File = file, Series = series, OrderDate = order,
            DateLabel = parsed.Value.ToString("dd.MM.yyyy") + (trailing.Length > 0 ? " " + trailing.Trim('_', '-', ' ') : ""),
            DateFromName = true };
    }

    public static bool ShouldEncrypt(TaskOptions task, bool optionalEncryption) =>
        task.Mode == WorkMode.Archive && (task.PasswordMode == PasswordPolicy.Required ||
        (task.PasswordMode == PasswordPolicy.Optional && optionalEncryption));

    public static string TargetName(FileInfo file, TaskOptions task, bool optionalEncryption)
    {
        if (task.Mode == WorkMode.Copy) return file.Name;
        string stem = Path.GetFileNameWithoutExtension(file.Name);
        bool repacked = file.Extension.Equals(".7z", StringComparison.OrdinalIgnoreCase);
        if (repacked) stem += "_repacked";
        if (ShouldEncrypt(task, optionalEncryption) && task.AppendPwdSuffix) stem += "_pwd";
        return stem + ".7z";
    }

    public static IEnumerable<string> AlternativeNames(FileInfo source, TaskOptions task)
    {
        if (task.Mode != WorkMode.Archive) yield break;
        string stem = Path.GetFileNameWithoutExtension(source.Name);
        string baseStem = stem + (source.Extension.Equals(".7z", StringComparison.OrdinalIgnoreCase) ? "_repacked" : "");
        // .dt -> .7z without suffix, hand-added _2 (usual 7-Zip name collision),
        // as well as _pwd / _repacked combinations. They are only hypotheses:
        // without a journal record the archive is NEVER silently treated as identical.
        string[] stems = [stem, baseStem, stem + "_repacked", stem + "_pwd",
            baseStem + "_pwd", stem + "_repacked_pwd"];
        foreach (var candidate in stems.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            yield return candidate + ".7z";
            yield return candidate + "_2.7z";
        }
    }
}
