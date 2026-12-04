using System.Runtime.InteropServices;

namespace BackupArchiver;

internal enum SimulationVerdict { Ready, Conditional, Conflict, Blocked }

internal sealed record SimulationFileResult(int Index, SimulationVerdict Verdict,
    string Status, string Detail, long? FreeAfterBytes);

internal sealed record SimulationProgress(int Completed, int Total, string CurrentPath,
    SimulationFileResult? Result);

internal sealed record SimulationSummary(int Checked, int Ready, int Conditional,
    int Conflicts, int Blocked, bool Cancelled);

/// <summary>
/// Read-only preflight of the SAME queue that a future executor will consume.
/// No output FileStream, write/access tests, temporary files, or backups are created.
/// Only Journal.Write may write to the local JSONL beside the EXE.
/// </summary>
internal static class SimulationEngine
{
    public static SimulationSummary Run(IReadOnlyList<ScanRow> queue, GeneralOptions opts,
        bool optionalEncryption, SevenZipCandidate? sevenZip, Journal journal, string iniPath,
        CancellationToken ct, IProgress<SimulationProgress>? progress)
    {
        journal.Write("SimulationStarted", new { ini = iniPath, count = queue.Count, readOnly = true });
        int ready = 0, conditional = 0, conflicts = 0, blocked = 0, checkedCount = 0;
        bool cancelled = false;
        bool failed = false;
        var reservedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var freeByRoot = new Dictionary<string, long?>(StringComparer.OrdinalIgnoreCase);
        var totalByRoot = queue.GroupBy(r => Path.GetPathRoot(r.Task.Destination) ?? r.Task.Destination,
            StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key,
            g => g.Sum(r => r.Size), StringComparer.OrdinalIgnoreCase);
        try
        {
            for (int i = 0; i < queue.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var item = queue[i];
                progress?.Report(new SimulationProgress(checkedCount, queue.Count,
                    item.Source.File.FullName, null));
                var result = CheckOne(item, i, opts, optionalEncryption, sevenZip, reservedPaths,
                    freeByRoot, totalByRoot, ct);
                checkedCount++;
                switch (result.Verdict)
                {
                    case SimulationVerdict.Ready: ready++; break;
                    case SimulationVerdict.Conditional: conditional++; break;
                    case SimulationVerdict.Conflict: conflicts++; break;
                    case SimulationVerdict.Blocked: blocked++; break;
                }
                journal.Write(result.Verdict switch
                {
                    SimulationVerdict.Ready or SimulationVerdict.Conditional => "SimulationFileReady",
                    SimulationVerdict.Conflict => "SimulationFileConflict",
                    _ => "SimulationFileSkipped"
                }, new { ini = iniPath, task = item.Task.DisplayId,
                    source = item.Source.File.FullName, target = item.TargetPath,
                    operation = item.Operation, status = result.Status, detail = result.Detail });
                progress?.Report(new SimulationProgress(checkedCount, queue.Count,
                    item.Source.File.FullName, result));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            cancelled = true;
        }
        catch
        {
            failed = true;
            throw;
        }
        finally
        {
            journal.Write(failed ? "SimulationFailed" : cancelled ? "SimulationStopped" : "SimulationCompleted",
                new { ini = iniPath, checkedCount, total = queue.Count, ready, conditional, conflicts, blocked });
        }
        return new SimulationSummary(checkedCount, ready, conditional, conflicts, blocked, cancelled);
    }

    private static SimulationFileResult CheckOne(ScanRow item, int index, GeneralOptions opts,
        bool optionalEncryption, SevenZipCandidate? sevenZip, HashSet<string> reservedPaths,
        Dictionary<string, long?> freeByRoot, Dictionary<string, long> totalByRoot,
        CancellationToken ct)
    {
        static SimulationFileResult Fail(int index, SimulationVerdict verdict, string status, string reason) =>
            new(index, verdict, status, reason, null);
        try
        {
            ct.ThrowIfCancellationRequested();
            var source = new FileInfo(item.Source.File.FullName);
            source.Refresh();
            if (!source.Exists) return Fail(index, SimulationVerdict.Blocked, "Источник исчез", "Исходный файл больше не существует.");
            if (source.Length == 0) return Fail(index, SimulationVerdict.Blocked, "Нулевой источник", "Исходный файл имеет размер 0.");
            if (source.Length != item.SourceSizeAtInventory ||
                source.LastWriteTimeUtc != item.SourceModifiedAtInventory)
                return Fail(index, SimulationVerdict.Blocked, "Изменился source",
                    "Размер или время изменения отличаются от результатов описи — требуется пересканирование.");
            if ((DateTime.UtcNow - source.LastWriteTimeUtc).TotalMinutes < opts.MinFileAgeMinutes)
                return Fail(index, SimulationVerdict.Blocked, "Файл формируется",
                    "Исходный файл слишком недавно изменялся.");
            ct.ThrowIfCancellationRequested();
            // FileShare.Read lets Windows detect a writer on LOCAL files. For SMB sources
            // use the same best-effort convention as the scanner.
            bool remoteSource = item.Task.Source.StartsWith(@"\\", StringComparison.Ordinal);
            using (var stream = new FileStream(source.FullName, FileMode.Open, FileAccess.Read,
                remoteSource ? FileShare.ReadWrite | FileShare.Delete : FileShare.Read))
            {
                if (stream.Length != item.SourceSizeAtInventory)
                    return Fail(index, SimulationVerdict.Blocked, "Изменился source", "Размер изменился при открытии исходного файла.");
            }
            ct.ThrowIfCancellationRequested();
            string directory = item.Task.Destination;
            if (!Directory.Exists(directory))
                return Fail(index, SimulationVerdict.Blocked, "Нет destination",
                    "Каталог назначения не существует или недоступен: " + directory);
            // Enumerate one entry to verify listing permissions. Never create a test file.
            using (var entries = Directory.EnumerateFileSystemEntries(directory).GetEnumerator())
                _ = entries.MoveNext();
            ct.ThrowIfCancellationRequested();
            if (File.Exists(item.TargetPath) || Directory.Exists(item.TargetPath))
                return Fail(index, SimulationVerdict.Conflict, "Имя занято", "Конечный путь уже существует; запись и перезапись запрещены.");
            if (item.Task.Mode == WorkMode.Archive)
            {
                foreach (string alt in NameLogic.AlternativeNames(source, item.Task))
                {
                    ct.ThrowIfCancellationRequested();
                    string altPath = Path.Combine(directory, alt);
                    if (!altPath.Equals(item.TargetPath, StringComparison.OrdinalIgnoreCase) && File.Exists(altPath))
                        return Fail(index, SimulationVerdict.Conflict, "Другая форма уже есть",
                            "Найден потенциально соответствующий архив: " + altPath + ". Требуется решение пользователя.");
                }
            }
            if (reservedPaths.Contains(item.TargetPath))
                return Fail(index, SimulationVerdict.Conflict, "Повтор имени в очереди",
                    "Несколько запланированных операций имеют один и тот же конечный путь.");

            if (item.Task.Mode == WorkMode.Archive && sevenZip is null)
                return Fail(index, SimulationVerdict.Blocked, "Нет 7z.dll",
                    "Не найдена подходящая 64-битная библиотека 7z.dll. Архивирование будет заблокировано.");

            string root = Path.GetPathRoot(directory) ?? directory;
            if (!freeByRoot.TryGetValue(root, out long? available))
            {
                available = TryFreeSpace(directory, out ulong value)
                    ? (value > long.MaxValue ? long.MaxValue : (long)value) : null;
                freeByRoot[root] = available;
            }
            long reserve = Math.Max(512L * 1024 * 1024, totalByRoot.GetValueOrDefault(root) / 20);
            if (available.HasValue && available.Value < item.Size + reserve)
                return Fail(index, SimulationVerdict.Blocked, "Недостаточно места",
                    $"Для текущего файла нужно {ScanEngine.FormatSize(item.Size)} и резерв {ScanEngine.FormatSize(reserve)}, " +
                    $"условно осталось {ScanEngine.FormatSize(available.Value)}.");
            long? after = available.HasValue ? available.Value - item.Size : null;
            freeByRoot[root] = after;

            // No write probe is possible without changing the target. An x64 7z.dll
            // detection does not prove that our not-yet-built C++ adapter can load it.
            string remark = after.HasValue
                ? $"Условный остаток на {root}: {ScanEngine.FormatSize(after.Value)} (резерв {ScanEngine.FormatSize(reserve)}). "
                : "Свободное место определить не удалось. ";
            if (item.Task.Mode == WorkMode.Archive)
            {
                bool password = NameLogic.ShouldEncrypt(item.Task, optionalEncryption);
                remark += password ? "При реальном запуске потребуется сеансовый пароль; " : "Архивирование без пароля; ";
                remark += "Архивирование через 7z.dll экспериментальное; операция не проверялась симуляцией на практике. ";
            }
            remark += "Права на СОЗДАНИЕ файла не проверены (симуляция ничего не записывает).";
            reservedPaths.Add(item.TargetPath);
            return new SimulationFileResult(index, SimulationVerdict.Conditional,
                "Предварительно готов", remark, after);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        {
            return Fail(index, SimulationVerdict.Blocked, "Ошибка доступа/чтения", ex.Message);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string directory,
        out ulong freeAvailable, out ulong totalBytes, out ulong totalFreeBytes);

    private static bool TryFreeSpace(string directory, out ulong free)
    {
        string name = Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar;
        return GetDiskFreeSpaceEx(name, out free, out _, out _);
    }
}
