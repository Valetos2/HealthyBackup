using System.Diagnostics;
using System.Text.RegularExpressions;

namespace BackupArchiver;

internal static class SevenZipProbe
{
    public static (SevenZipCandidate? Selected, List<Diagnostic> Diagnostics) Detect()
    {
        List<Diagnostic> diagnostics = [];
        List<SevenZipCandidate> candidates = [];
        List<string> candidatesPaths = [Path.Combine(Program.Home, "7z.dll")];
        string wronglyNamed = Path.Combine(Program.Home, "7-zip.dll");
        if (File.Exists(wronglyNamed))
            diagnostics.Add(new Diagnostic { Scope = "7-Zip", Importance = Importance.Warning,
                Detail = $"Найден {wronglyNamed}, но требуется оригинальный файл с именем 7z.dll. Не переименовывайте произвольные DLL." });

        // ProgramW6432 всегда обозначает 64-разрядную Program Files даже из WOW64.
        // Приложение x64, но используем явную переменную, как и требуется.
        string? pf64 = Environment.GetEnvironmentVariable("ProgramW6432");
        if (string.IsNullOrWhiteSpace(pf64))
            pf64 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrWhiteSpace(pf64))
            candidatesPaths.Add(Path.Combine(pf64, "7-Zip", "7z.dll"));

        foreach (string path in candidatesPaths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(path)) continue;
            try
            {
                if (!IsAmd64Dll(path))
                {
                    diagnostics.Add(new Diagnostic { Scope = "7-Zip", Importance = Importance.Warning,
                        Detail = $"Пропущена DLL другой архитектуры или неверный PE: {path}" });
                    continue;
                }
                var vi = FileVersionInfo.GetVersionInfo(path);
                string text = vi.FileVersion ?? vi.ProductVersion ?? "";
                var parts = Regex.Match(text, @"(\d+)(?:\.(\d+))?(?:\.(\d+))?(?:\.(\d+))?");
                if (!parts.Success)
                {
                    diagnostics.Add(new Diagnostic { Scope = "7-Zip", Importance = Importance.Warning,
                        Detail = $"Не обнаружена версия DLL, файл пропущен: {path}" });
                    continue;
                }
                int[] nums = [0, 0, 0, 0];
                for (int i = 1; i <= 4; i++)
                    if (parts.Groups[i].Success) nums[i-1] = int.Parse(parts.Groups[i].Value);
                candidates.Add(new SevenZipCandidate { Path = path,
                    Version = new Version(nums[0], nums[1], nums[2], nums[3]) });
            }
            catch (Exception ex)
            {
                diagnostics.Add(new Diagnostic { Scope = "7-Zip", Importance = Importance.Warning,
                    Detail = $"Не удалось проверить {path}: {ex.Message}" });
            }
        }
        var ordered = candidates.OrderByDescending(x => x.Version).ToList();
        string? pinned = ArchiveEngine.SelectedLibraryPath;
        SevenZipCandidate? selected = null;
        var rejected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in ordered)
        {
            if (pinned is not null && !pinned.Equals(candidate.Path, StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                // Do not acquire the global archive gate here: Detect is also called from the UI.
                if (pinned is null) ArchiveEngine.ValidateNative(candidate.Path);
                selected = candidate;
                break;
            }
            catch (Exception ex)
            {
                rejected.Add(candidate.Path);
                diagnostics.Add(new Diagnostic { Scope = "7-Zip", Importance = Importance.Warning,
                    Detail = $"DLL {candidate.Path} не прошла проверку загрузки/экспорта: {ex.Message}" });
            }
        }
        foreach (var candidate in ordered)
        {
            if (rejected.Contains(candidate.Path)) continue;
            string reason = ReferenceEquals(candidate, selected)
                ? pinned is not null ? "выбрана уже закреплённая библиотека сеанса" :
                    rejected.Count > 0 ? "выбрана резервная работоспособная DLL" : "выбрана новейшая пригодная версия (при равенстве — локальная)"
                : pinned is not null ? "пропущена: другая DLL уже закреплена до перезапуска" :
                    selected is not null && candidate.Version.Equals(selected.Version) ? "версии совпадают, приоритет отдан локальной библиотеке" :
                    "пропущена, выбрана более новая пригодная версия";
            diagnostics.Add(new Diagnostic { Scope = "7-Zip", Importance = Importance.Info,
                Detail = $"DLL x64 {candidate.VersionText}: {candidate.Path} — {reason}" });
        }
        if (selected is null)
            diagnostics.Add(new Diagnostic { Scope = "7-Zip", Importance = Importance.Warning,
                Detail = "Совместимая x64 7z.dll не найдена. Анализ и обычное копирование доступны, но архивирование сейчас заблокировано." });
        return (selected, diagnostics);
    }

    private static bool IsAmd64Dll(string path)
    {
        using var fs = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var r = new BinaryReader(fs);
        if (r.ReadUInt16() != 0x5A4D || fs.Length < 64) return false;
        fs.Position = 0x3C;
        int offset = r.ReadInt32();
        if (offset < 64 || (long)offset + 6 > fs.Length) return false;
        fs.Position = offset;
        return r.ReadUInt32() == 0x00004550 && r.ReadUInt16() == 0x8664;
    }
}
