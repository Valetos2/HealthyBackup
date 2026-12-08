using System.Diagnostics;
using System.Runtime.InteropServices;

namespace BackupArchiver;

/// <summary>Two-phase, read-only scan. First inventories every task; then inspects
/// one file at a time in GLOBAL newest-day-first order, across all tasks.
/// The snapshot retains everything already completed when cancellation is requested.</summary>
internal static class ScanEngine
{
    public static ScanSnapshot Scan(Configuration cfg, bool encryptOptional, Journal journal,
        CancellationToken ct, IProgress<ScanProgress>? progress = null,
        SmbCredentialsManager? smb = null, string? profilePath = null)
    {
        var snapshot = new ScanSnapshot { General = cfg.General };
        var reporter = new ScanProgressReporter(progress, snapshot);
        var history = journal.VerifiedArchiveIndex();
        var interrupted = journal.InterruptedTargetIndex();
        if (profilePath is not null)
        {
            snapshot.PriorChainObservations.AddRange(journal.ReadChainHistory(profilePath));
            try
            {
                var chainState = ChainStartOverrides.Read();
                snapshot.ChainRevision = chainState.Revision;
                foreach (var (key, value) in chainState.Rules) snapshot.ManualChainStarts[key] = value;
                foreach (var conflict in chainState.Conflicts.Where(c => cfg.Tasks.Any(t => c.StartsWith(ChainStartOverrides.Key(t.Source, ""), StringComparison.OrdinalIgnoreCase))))
                {
                    snapshot.ConflictingChainKeys.Add(conflict);
                    snapshot.ManualChainStarts.Remove(conflict);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                snapshot.Diagnostics.Add(new Diagnostic { Scope = "Цепочки", Importance = Importance.Error,
                    Detail = "Не удалось прочитать ручные границы цепочек: " + ex.Message });
            }
        }
        try
        {
            // PHASE ONE: ONLY enumerate files and read directory entries / metadata.
            // Do not open any backup file or read its data in this phase.
            foreach (var task in cfg.Tasks.OrderBy(t => t.Number))
            {
                ct.ThrowIfCancellationRequested();
                int diagStart = snapshot.Diagnostics.Count;
                var rows = InventoryTask(task, cfg.General, encryptOptional, snapshot,
                    ct, reporter, smb, history, out bool sourceAvailable);
                snapshot.Rows.AddRange(rows);
                snapshot.CheckedTaskList.Add(task);
                snapshot.CheckedTasks++;
                snapshot.TotalByTask[task.Number] = rows.Count;
                snapshot.CompletedByTask[task.Number] = rows.Count(r => r.CheckState != ScanCheckState.Pending);
                foreach (var d in snapshot.Diagnostics.Skip(diagStart).Where(d => d.Importance != Importance.Info))
                    journal.Write("ScanDiagnostic", new { d.Scope, importance = d.Importance.ToString(), d.Detail });
                foreach (var problem in rows.Where(r => r.Importance == Importance.Error))
                    journal.Write("ScanFileIssue", new
                    {
                        taskId = problem.Task.DisplayId,
                        sourcePath = problem.IsDestinationRecord ? null : problem.Source.File.FullName,
                        targetPath = problem.DestinationFileExists == true ? problem.DisplayDestinationPath : problem.TargetPath,
                        plannedTargetPath = problem.TargetPath, status = problem.Status, explanation = problem.Explanation
                    });
                foreach (var destRow in rows.Where(r => r.IsDestinationRecord))
                    journal.Write("ScanDestinationOnly", new
                    {
                        taskId = destRow.Task.DisplayId,
                        destinationPath = destRow.TargetPath,
                        sizeBytes = destRow.Kind == RowKind.DestinationOnlyMetadataError ? (long?)null : destRow.Size,
                        sourceComparable = destRow.Kind is not (RowKind.DestinationUncomparable or RowKind.DestinationOnlyMetadataError)
                    });
                reporter.ReportRows(task, "Первичная опись готова", task.Source, ScanUpdateType.TaskListed,
                    rows.OrderByDescending(r => r.Source.DateFromName)
                        .ThenByDescending(r => r.Source.OrderDate)
                        .ThenByDescending(r => r.Source.File.Name, StringComparer.OrdinalIgnoreCase).ToArray(),
                    force: true);
            }
            // No expensive checks until every task has completed the inventory.
            CheckOutputCollisions(snapshot);
            snapshot.TotalFiles = snapshot.Rows.Count;
            snapshot.CompletedFiles = snapshot.Rows.Count(r => r.CheckState != ScanCheckState.Pending);
            foreach (var task in cfg.Tasks)
                snapshot.CompletedByTask[task.Number] = snapshot.Rows.Count(r =>
                    r.Task.Number == task.Number && r.CheckState != ScanCheckState.Pending);
            snapshot.InventoryComplete = true;
            foreach (var issue in snapshot.Diagnostics.Where(d => d.Scope == "План" && d.Importance == Importance.Error))
                journal.Write("ScanDiagnostic", new { issue.Scope, importance = issue.Importance.ToString(), issue.Detail });
            reporter.ReportRows(null, "Все каталоги перечислены; начинаю проверку блоков", "",
                ScanUpdateType.InventoryComplete,
                snapshot.Rows.Where(r => r.Explanation.StartsWith("Несколько файлов претендуют", StringComparison.Ordinal))
                    .ToArray(), force: true);

            var groupIndex = snapshot.Rows.Where(r => !r.IsDestinationRecord)
                .GroupBy(r => (r.Task.Number, r.Source.Series.ToUpperInvariant()))
                .ToDictionary(g => g.Key, g => g.ToList());

            // ALL tasks for one day, then previous day, etc. Unknown-name dates
            // use LastWriteTime as a fallback (NameLogic.Parse).
            var inspectionQueue = snapshot.Rows.Where(r => r.CheckState == ScanCheckState.Pending)
                .OrderByDescending(r => r.Source.OrderDate.Date)
                .ThenBy(r => r.Task.Number)
                .ThenByDescending(r => r.Source.OrderDate)
                .ThenByDescending(r => r.Source.File.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            foreach (var row in inspectionQueue)
            {
                ct.ThrowIfCancellationRequested();
                var task = row.Task;
                reporter.Activity(task, "Проверка файла (новые даты прежде старых)", row.Source.File.FullName);
                ProcessFile(row, cfg.General, history, interrupted, reporter, ct);
                row.CheckState = ScanCheckState.Completed;
                snapshot.CompletedFiles++;
                snapshot.CompletedByTask[task.Number] = snapshot.CompletedByTask.GetValueOrDefault(task.Number) + 1;
                var changed = new List<ScanRow> { row };
                if (groupIndex.TryGetValue((task.Number, row.Source.Series.ToUpperInvariant()), out var group))
                    changed.AddRange(ReclassifyMissing(group, snapshot.LatestChainRowKeys, cfg.General));
                reporter.ReportRows(task, "Файл проверен", row.Source.File.FullName,
                    ScanUpdateType.RowsChecked, changed.DistinctBy(x => x.RowKey).ToList());
                if (row.Importance == Importance.Error)
                    journal.Write("ScanFileIssue", new
                    {
                        taskId = row.Task.DisplayId,
                        sourcePath = row.IsDestinationRecord ? null : row.Source.File.FullName,
                        targetPath = row.DestinationFileExists == true ? row.DisplayDestinationPath : row.TargetPath,
                        plannedTargetPath = row.TargetPath, status = row.Status, explanation = row.Explanation
                    });
            }
            reporter.FlushPending();
            reporter.Activity(null, "Сканирование завершено", "", true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            snapshot.WasCancelled = true;
            reporter.FlushPending();
            if (!snapshot.InventoryComplete)
            {
                snapshot.TotalFiles = snapshot.Rows.Count;
                snapshot.CompletedFiles = snapshot.Rows.Count(r => r.CheckState != ScanCheckState.Pending);
            }
            reporter.Activity(null, "Остановлено пользователем; результаты сохранены", "", true);
        }
        // Re-run the chain classification after completion or cancellation; in particular,
        // report conflicts in the last chain as bold red, never include them in the plan.
        foreach (var group in snapshot.Rows.Where(r => !r.IsDestinationRecord)
                     .GroupBy(r => (r.Task.Number, r.Source.Series.ToUpperInvariant())))
            ReclassifyMissing(group.ToList(), snapshot.LatestChainRowKeys, cfg.General);
        foreach (var conflict in snapshot.ConflictingChainKeys)
        {
            bool present = snapshot.Rows.Any(r => !r.IsDestinationRecord &&
                ChainStartOverrides.Key(r.Task.Source, r.Source.Series).Equals(conflict, StringComparison.OrdinalIgnoreCase));
            snapshot.ChainRulesConflict |= present;
            snapshot.Diagnostics.Add(new Diagnostic { Scope = "Цепочки", Importance = present ? Importance.Error : Importance.Warning,
                Detail = "Противоречащие ручные границы: " + conflict + (present ? ". Выберите границу вручную; запись заблокирована." : ". Серия отсутствует в текущей описи.") });
        }
        // Visuals reflect only observed files and never draw forecast placeholders.
        BuildChainVisualizations(snapshot);
        // Capacity checks use only already validated candidates. Incomplete rows
        // are always excluded from the copy plan.
        CheckCapacity(snapshot);
        return snapshot;
    }

    private sealed class ScanProgressReporter(IProgress<ScanProgress>? sink, ScanSnapshot snapshot)
    {
        private long _lastTick;
        private long _lastRowsReport;
        private readonly Dictionary<string, ScanRowView> _pendingRows = new(StringComparer.OrdinalIgnoreCase);
        private TaskOptions? _lastRowsTask;
        private string _lastRowsStage = "";
        private string _lastRowsPath = "";
        private long _bytes;
        private long _ticks;
        public void AddDestinationRead(long bytes, long durationTicks)
        {
            if (bytes <= 0 || durationTicks <= 0) return;
            _bytes += bytes;
            _ticks += durationTicks;
        }
        private ScanProgress Build(TaskOptions? task, string stage, string path,
            ScanUpdateType type, IReadOnlyList<ScanRowView>? changed) =>
            new(task?.Number ?? 0, task?.DisplayName ?? "Общее", stage, path,
                _bytes, _bytes > 0 && _ticks > 0 ? _bytes * (double)Stopwatch.Frequency / _ticks / 1024 : null,
                type, changed, snapshot.TotalFiles, snapshot.CompletedFiles,
                task is null ? 0 : snapshot.TotalByTask.GetValueOrDefault(task.Number),
                task is null ? 0 : snapshot.CompletedByTask.GetValueOrDefault(task.Number),
                task?.Source ?? "", task?.Destination ?? "");
        public void Activity(TaskOptions? task, string stage, string path, bool force = false)
        {
            if (sink is null) return;
            long now = Stopwatch.GetTimestamp();
            if (!force && now - _lastTick < Stopwatch.Frequency / 5) return;
            _lastTick = now;
            sink.Report(Build(task, stage, path, ScanUpdateType.Activity, null));
        }
        public void ReportRows(TaskOptions? task, string stage, string path, ScanUpdateType type,
            IReadOnlyList<ScanRow> changed, bool force = false)
        {
            if (sink is null) return;
            if (type != ScanUpdateType.RowsChecked)
            {
                FlushPending();
                sink.Report(Build(task, stage, path, type, changed.Select(ScanRowView.From).ToArray()));
                return;
            }
            // File content checks can finish thousands of times per second. Sending
            // a UI event for every file causes a backlog and interrupted WinForms paints.
            // Coalesce updated rows for up to 120 ms, while retaining every result in
            // the authoritative scan snapshot (and delivering a final flush).
            foreach (var row in changed)
            {
                var view = ScanRowView.From(row);
                _pendingRows[view.Key] = view;
            }
            _lastRowsTask = task;
            _lastRowsStage = stage;
            _lastRowsPath = path;
            long now = Stopwatch.GetTimestamp();
            if (force || _pendingRows.Count >= 90 ||
                now - _lastRowsReport >= Stopwatch.Frequency * 120 / 1000)
                FlushPending();
        }

        public void FlushPending()
        {
            if (sink is null || _pendingRows.Count == 0) return;
            var views = _pendingRows.Values.ToArray();
            _pendingRows.Clear();
            _lastRowsReport = Stopwatch.GetTimestamp();
            sink.Report(Build(_lastRowsTask, _lastRowsStage, _lastRowsPath,
                ScanUpdateType.RowsChecked, views));
        }
    }

    private static List<ScanRow> InventoryTask(TaskOptions task, GeneralOptions g, bool optionalPassword,
        ScanSnapshot snapshot, CancellationToken ct, ScanProgressReporter reporter,
        SmbCredentialsManager? smb, Dictionary<string, Journal.VerifiedArchive> history, out bool sourceAvailable)
    {
        sourceAvailable = false;
        bool destAvailable = false;
        var source = new List<SourceItem>();
        var targets = new Dictionary<string, FileInfo>(StringComparer.OrdinalIgnoreCase);
        var unreadableTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rows = new List<ScanRow>();
        reporter.Activity(task, "Быстрое перечисление source (без чтения данных)", task.Source, true);
        try
        {
            foreach (string path in EnumerateWithSmbRetry(task.Source, smb, ct, snapshot, task))
            {
                ct.ThrowIfCancellationRequested();
                reporter.Activity(task, "Имена и размеры source", path);
                if (!g.Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)) continue;
                try
                {
                    var fi = new FileInfo(path);
                    _ = fi.Length; // Snapshot size early; catch disappeared or unreadable files.
                    source.Add(NameLogic.Parse(fi));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { snapshot.Diagnostics.Add(D(task.DisplayId, Importance.Error, $"Метаданные source {path}: {ex.Message}")); }
            }
            sourceAvailable = true;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { snapshot.Diagnostics.Add(D(task.DisplayId, Importance.Error, $"Источник недоступен: {task.Source} — {ex.Message}")); }

        reporter.Activity(task, "Быстрое перечисление destination (без чтения данных)", task.Destination, true);
        try
        {
            foreach (string path in EnumerateWithSmbRetry(task.Destination, smb, ct, snapshot, task))
            {
                ct.ThrowIfCancellationRequested();
                reporter.Activity(task, "Имена и размеры destination", path);
                // Keep the enumerated name even if reading its metadata fails.
                var fi = new FileInfo(path);
                if (!targets.TryAdd(fi.Name, fi))
                {
                    unreadableTargets.Add(fi.Name);
                    snapshot.Diagnostics.Add(D(task.DisplayId, Importance.Error,
                        $"Дублирующееся имя в destination (без учёта регистра): {fi.Name}"));
                    continue;
                }
                try { _ = fi.Length; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    unreadableTargets.Add(fi.Name);
                    snapshot.Diagnostics.Add(D(task.DisplayId, Importance.Error, $"Метаданные destination {path}: {ex.Message}"));
                }
            }
            destAvailable = true;
            snapshot.DestinationRootByTask[task.Number] = Path.GetPathRoot(task.Destination) ?? task.Destination;
            if (TryFreeSpace(task.Destination, out ulong free))
                snapshot.FreeBytesByTask[task.Number] = free > long.MaxValue ? long.MaxValue : (long)free;
            else
            {
                snapshot.FreeBytesByTask[task.Number] = null;
                snapshot.Diagnostics.Add(D(task.DisplayId, Importance.Warning,
                    $"Свободное место определить не удалось: {task.Destination}."));
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { snapshot.Diagnostics.Add(D(task.DisplayId, Importance.Error, $"Назначение недоступно: {task.Destination} — {ex.Message}")); }

        if (sourceAvailable && source.Count == 0)
            snapshot.Diagnostics.Add(D(task.DisplayId, Importance.Info, "В source не найдено подходящих файлов."));
        var represented = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var reservedNames = source.Select(x => NameLogic.TargetName(x.File, task, optionalPassword))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var originalNames = source.Select(x => x.File.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // A historical journal record may describe a different naming convention.
        // Use it only within this very destination folder and for this source path.
        var historicalNames = history.Values
            .Where(x => Path.GetExtension(x.TargetPath).Equals(".7z", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Path.GetDirectoryName(x.TargetPath), Path.TrimEndingDirectorySeparator(task.Destination), StringComparison.OrdinalIgnoreCase))
            .ToLookup(x => x.SourcePath, x => Path.GetFileName(x.TargetPath)!, StringComparer.OrdinalIgnoreCase);
        var candidatesBySource = source.DistinctBy(x => x.File.FullName, StringComparer.OrdinalIgnoreCase).ToDictionary(x => x.File.FullName, x =>
            NameLogic.AlternativeNames(x.File, task).Append(x.File.Name)
                .Concat(historicalNames[x.File.FullName])
                .Where(n => targets.ContainsKey(n) && !reservedNames.Contains(n) &&
                    (!originalNames.Contains(n) || n.Equals(x.File.Name, StringComparison.OrdinalIgnoreCase)))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), StringComparer.OrdinalIgnoreCase);
        var candidateOwners = candidatesBySource.Values.SelectMany(names => names)
            .GroupBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        foreach (var group in source.GroupBy(x => x.Series, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var ordered = group.OrderBy(x => x.OrderDate)
                .ThenBy(x => x.File.Name, StringComparer.OrdinalIgnoreCase).ToList();
            var analysis = ChainStartOverrides.Analyze(ordered, x => x.File.Name,
                x => x.File.Length, snapshot.ManualChainStarts, task.Source, group.Key);
            int manualStart = analysis.LatestStart;
            var chain = manualStart < 0 ? new List<SourceItem>() : ordered.Skip(manualStart).ToList();
            IEnumerable<SourceItem> effectiveChain = analysis.Confident
                ? chain : Array.Empty<SourceItem>();
            var chainFiles = effectiveChain.Select(x => x.File.FullName)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (chain.Count > 0)
            {
                string desc = $"{task.DisplayId}, серия «{group.Key}»: предполагаемая последняя цепочка " +
                    $"с {chain[0].OrderDate:yyyy-MM-dd}, файлов: {chain.Count}. Определена только по размерам.";
                snapshot.ChainSuggestions[task.Number] = snapshot.ChainSuggestions.GetValueOrDefault(task.Number, "") +
                    desc + Environment.NewLine;
            }
            foreach (var item in ordered)
            {
                ct.ThrowIfCancellationRequested();
                string targetName = NameLogic.TargetName(item.File, task, optionalPassword);
                represented.Add(targetName);
                string path = Path.Combine(task.Destination, targetName);
                bool exact = destAvailable && targets.TryGetValue(targetName, out _);
                var candidates = task.Mode == WorkMode.Archive && destAvailable && !exact
                    ? candidatesBySource[item.File.FullName] : Array.Empty<string>();
                bool JournalMatchesSource(string name) => history.TryGetValue(targets[name].FullName, out var saved) &&
                    saved.SourcePath.Equals(item.File.FullName, StringComparison.OrdinalIgnoreCase);
                string? alternative = candidates
                    .OrderByDescending(n => JournalMatchesSource(n) && !n.Equals(item.File.Name, StringComparison.OrdinalIgnoreCase))
                    .ThenByDescending(n => candidateOwners[n] == 1)
                    .ThenByDescending(n => n.Equals(item.File.Name, StringComparison.OrdinalIgnoreCase))
                    .FirstOrDefault();
                bool ambiguous = alternative is not null && candidateOwners[alternative] > 1 && !JournalMatchesSource(alternative);
                if (alternative is not null) represented.Add(alternative);
                var row = new ScanRow
                {
                    Task = task, Source = item, TargetPath = path,
                    DestinationFileExists = destAvailable ? exact || alternative is not null : null,
                    MatchedDestinationPath = exact ? targets[targetName].FullName : alternative is null ? null : targets[alternative].FullName,
                    DeepAlternativePaths = task.Mode == WorkMode.Archive && destAvailable
                        ? candidatesBySource[item.File.FullName].Where(n => candidateOwners[n] == 1 || JournalMatchesSource(n))
                            .Select(n => targets[n].FullName).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() : [],
                    SourceSizeAtInventory = item.File.Length,
                    SourceModifiedAtInventory = item.File.LastWriteTimeUtc,
                    CreatedAtInventory = item.File.CreationTime,
                    Operation = task.Mode == WorkMode.Copy ? "Копирование" :
                        NameLogic.ShouldEncrypt(task, optionalPassword) ? "Архивирование*" : "Архивирование",
                    Kind = RowKind.New, Include = false
                };
                if (chainFiles.Contains(item.File.FullName))
                    snapshot.LatestChainRowKeys.Add(row.RowKey);
                // Metadata-only issues are terminal; network/file reads are deferred.
                if ((exact && unreadableTargets.Contains(targetName)) ||
                    (alternative is not null && unreadableTargets.Contains(alternative)))
                { row.Kind = RowKind.SourceError; row.Explanation = "Имя в destination обнаружено, но метаданные недоступны; запись запрещена."; }
                else if (ambiguous)
                { row.Kind = RowKind.SourceError; row.Explanation = "Имя в destination может соответствовать нескольким исходным файлам; требуется ручная проверка."; }
                else if ((exact && targets[targetName].Length == 0) ||
                    (alternative is not null && targets[alternative].Length == 0))
                { row.Kind = RowKind.DestinationZero; row.Explanation = "Файл destination равен нулю; запись запрещена."; }
                else if (item.File.Length == 0)
                { row.Kind = RowKind.SourceZero; row.Explanation = "Исходный файл нулевой длины."; }
                else if ((DateTime.UtcNow - item.File.LastWriteTimeUtc).TotalMinutes < g.MinFileAgeMinutes)
                { row.Kind = RowKind.SourceRecent; row.Explanation = $"Изменялся менее {g.MinFileAgeMinutes} минут назад."; }
                else if (!destAvailable)
                { row.Kind = RowKind.DestinationUnavailable; row.Explanation = "Нет доступа к destination."; }
                else if (exact && task.Mode == WorkMode.Copy && targets[targetName].Length != item.File.Length)
                { row.Kind = RowKind.ExistingConflict; row.Explanation = $"Размер отличается: source {item.File.Length:N0}, destination {targets[targetName].Length:N0}."; }
                else
                { row.Kind = exact ? RowKind.ExistsUnverified : alternative is not null ? RowKind.AlternativeRepresentation : RowKind.New; }
                if (row.Kind is RowKind.DestinationZero or RowKind.SourceZero or RowKind.SourceRecent or
                    RowKind.DestinationUnavailable or RowKind.ExistingConflict or RowKind.SourceError)
                    row.CheckState = ScanCheckState.MetadataOnly;
                rows.Add(row);
            }
        }

        if (destAvailable)
        {
            foreach (var file in targets.Values)
            {
                ct.ThrowIfCancellationRequested();
                if (!g.Extensions.Contains(file.Extension, StringComparer.OrdinalIgnoreCase) &&
                    !(task.Mode == WorkMode.Archive && file.Extension.Equals(".7z", StringComparison.OrdinalIgnoreCase)))
                    continue;
                if (sourceAvailable && represented.Contains(file.Name)) continue;
                ScanRow UnreadableRow() => new()
                {
                    Task = task, Source = new SourceItem { File = file, Series = file.Name,
                        OrderDate = DateTime.MinValue, DateLabel = "—", DateFromName = false },
                    TargetPath = file.FullName, DestinationFileExists = true,
                    Operation = "—", Kind = RowKind.DestinationOnlyMetadataError,
                    CheckState = ScanCheckState.MetadataOnly,
                    Explanation = "Имя обнаружено в destination, но метаданные недоступны."
                };
                if (unreadableTargets.Contains(file.Name))
                {
                    rows.Add(UnreadableRow());
                    continue;
                }
                try
                {
                    var meta = NameLogic.Parse(file);
                    bool sourceKnown = sourceAvailable;
                    rows.Add(new ScanRow
                    {
                        Task = task, Source = meta, TargetPath = file.FullName,
                        SourceSizeAtInventory = file.Length,
                        CreatedAtInventory = file.CreationTime,
                        DestinationFileExists = true, Operation = "—", Include = false,
                        Kind = !sourceKnown ? RowKind.DestinationUncomparable :
                            file.Length == 0 ? RowKind.DestinationOnlyZero : RowKind.DestinationOnly,
                        CheckState = ScanCheckState.MetadataOnly,
                        Explanation = !sourceKnown ? "Источник недоступен, сравнение невозможно." :
                            file.Length == 0 ? "Только в destination, размер 0; ничего не удаляется." :
                            "Только в destination; ничего не планируется и не изменяется."
                    });
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    rows.Add(UnreadableRow());
                    snapshot.Diagnostics.Add(D(task.DisplayId, Importance.Error, $"Метаданные destination {file.FullName}: {ex.Message}"));
                }
            }
        }
        return rows;
    }

    private static string[] EnumerateWithSmbRetry(string path, SmbCredentialsManager? smb,
        CancellationToken ct, ScanSnapshot snapshot, TaskOptions task)
    {
        try { return Directory.EnumerateFiles(path, "*", SearchOption.TopDirectoryOnly).ToArray(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (smb is null || SmbCredentialsManager.TryUnc(path) is null) throw;
            if (smb.TryAuthorize(path, ex, ct, out string detail))
            {
                snapshot.Diagnostics.Add(D(task.DisplayId, Importance.Info, detail));
                return Directory.EnumerateFiles(path, "*", SearchOption.TopDirectoryOnly).ToArray();
            }
            if (detail != ex.Message)
                snapshot.Diagnostics.Add(D(task.DisplayId, Importance.Warning, detail));
            throw;
        }
    }

    private static void ProcessFile(ScanRow row, GeneralOptions g,
        Dictionary<string, Journal.VerifiedArchive> history,
        Dictionary<string, Journal.InterruptedTarget> interrupted,
        ScanProgressReporter reporter, CancellationToken ct)
    {
        var source = row.Source.File;
        string? actualDest = row.DestinationFileExists == true ? row.DisplayDestinationPath : null;
        try
        {
            ct.ThrowIfCancellationRequested();
            source.Refresh();
            if (!source.Exists || source.Length != row.SourceSizeAtInventory ||
                source.LastWriteTimeUtc != row.SourceModifiedAtInventory)
            {
                row.Kind = RowKind.SourceError;
                row.Explanation = "Source изменился или исчез после первичной описи; повторите сканирование.";
                return;
            }
            // Only local files are checked for a writer lock. For remote sources
            // metadata consistency and read availability are best-effort checks.
            if (!row.Task.Source.StartsWith(@"\\", StringComparison.Ordinal) &&
                !CanOpenWithoutWriter(source.FullName, out string? reason))
            {
                row.Kind = RowKind.SourceBusy;
                row.Explanation = reason ?? "Исходный файл занят.";
                return;
            }
            if (actualDest is not null &&
                interrupted.TryGetValue(actualDest, out var previousStop) &&
                Journal.MatchesInterruptedTarget(previousStop, source.FullName, actualDest, ct))
            {
                row.Kind = RowKind.InterruptedTarget;
                row.Include = false;
                row.EligibleForPlan = false;
                bool shorter = !previousStop.IsArchive &&
                    previousStop.TargetSize is long size &&
                    previousStop.ExpectedBytes > 0 && size < previousStop.ExpectedBytes;
                row.Explanation = previousStop.Diagnosis is string diagnostic
                    ? "ПРЕРВАНО: " + diagnostic + " Автоматическая перезапись запрещена."
                    : shorter
                    ? "ОШИБКА: файл был намеренно прерван пользователем при записи HealthyBackup. " +
                      "Сохранён неполный результат, автоматическое продолжение и перезапись запрещены. " +
                      "Требуется ручная проверка/замена файла."
                    : "ОШИБКА: запись была прервана пользователем. Файл сохранился, " +
                      "но его целостность не подтверждена; автоматическая перезапись запрещена.";
                return;
            }
            if (actualDest is null)
            {
                row.EligibleForPlan = true;
                row.Kind = RowKind.New;
                row.Explanation = "Нет в destination; выполнена предварительная проверка доступности source.";
                return;
            }
            var destination = new FileInfo(actualDest);
            destination.Refresh();
            if (!destination.Exists || destination.Length == 0)
            {
                row.Kind = RowKind.ExistingConflict;
                row.Explanation = "Файл destination исчез/изменился после описи; повторите сканирование.";
                return;
            }
            bool alternativeName = !Path.GetFileName(actualDest).Equals(Path.GetFileName(row.TargetPath), StringComparison.OrdinalIgnoreCase);
            bool hasJournal = history.ContainsKey(actualDest);
            if (alternativeName)
            {
                // A same-named .dt or .7z left by historical copying must NOT trigger
                // another automatic archive operation. Check edge hashes only to
                // recognize a matching legacy copy; unknown representations are not conflicts.
                if (source.Name.Equals(Path.GetFileName(actualDest), StringComparison.OrdinalIgnoreCase) &&
                    !hasJournal)
                {
                    var existing = new FileInfo(actualDest);
                    existing.Refresh();
                    if (!existing.Exists || existing.Length == 0)
                    {
                        row.Kind = RowKind.ExistingConflict;
                        row.Explanation = "Файл destination исчез или стал пустым после описи; повторите сканирование.";
                        return;
                    }
                    if (existing.Length != source.Length)
                    {
                        row.Kind = RowKind.AlternativeRepresentation;
                        row.Explanation = "Файл присутствует в destination, размер отличается. Возможно, ранее переархивирован вручную. " +
                            "Соответствие исходнику не подтверждено; автоматическая запись запрещена.";
                        return;
                    }
                    var srcStamp = (source.Length, source.LastWriteTimeUtc);
                    var dstStamp = (existing.Length, existing.LastWriteTimeUtc);
                    FileStamp.Capture(source.FullName, srcStamp.Item1, srcStamp.Item2);
                    FileStamp.Capture(actualDest, dstStamp.Item1, dstStamp.Item2);
                    reporter.Activity(row.Task, "Проверка старой формы source", source.FullName, true);
                    var srcDigest = EdgeHash.Calculate(source.FullName, g.TailCheckBytes, ct, srcStamp.Item1);
                    FileStamp.Capture(source.FullName, srcStamp.Item1, srcStamp.Item2);
                    FileStamp.Capture(actualDest, dstStamp.Item1, dstStamp.Item2);
                    reporter.Activity(row.Task, "Проверка старой формы destination", actualDest, true);
                    long started = Stopwatch.GetTimestamp();
                    var destDigest = EdgeHash.Calculate(actualDest, g.TailCheckBytes, ct, dstStamp.Item1);
                    reporter.AddDestinationRead(destDigest.BytesRead, Stopwatch.GetTimestamp() - started);
                    source.Refresh(); existing.Refresh();
                    if (source.Length != srcStamp.Item1 || source.LastWriteTimeUtc != srcStamp.Item2 ||
                        existing.Length != dstStamp.Item1 || existing.LastWriteTimeUtc != dstStamp.Item2)
                    {
                        row.Kind = RowKind.ExistingConflict;
                        row.Explanation = "Файлы изменились во время проверки; повторите сканирование.";
                        return;
                    }
                    if (srcDigest.HeadSha256 != destDigest.HeadSha256 || srcDigest.TailSha256 != destDigest.TailSha256)
                    {
                        row.Kind = RowKind.AlternativeRepresentation;
                        row.Explanation = "Файл присутствует в destination, контрольные блоки различаются. Возможно, ранее переархивирован вручную. " +
                            "Соответствие исходнику не подтверждено; автоматическая запись запрещена.";
                        return;
                    }
                    // Never schedule repacking automatically, but remember that
                    // this identical-looking legacy copy exists when determining
                    // the latest retained date of an independent full-backup series.
                    row.VerifiedLegacyCopy = true;
                    row.Kind = RowKind.AlternativeRepresentation;
                    row.Explanation = "Найдена прежняя обычная копия в destination; размер и краевые SHA-256 совпали, " +
                        "середина не проверена. Соответствие текущим правилам переархивирования/шифрования не подтверждено. " +
                        "Автоматическое повторное архивирование не выполняется.";
                    return;
                }
                if (!hasJournal)
                {
                    row.Kind = RowKind.AlternativeRepresentation;
                    row.Explanation = "Найдена другая форма архива: " + actualDest +
                        ". Содержимое не подтверждено, автоматический повторный архив запрещён.";
                    return;
                }
                // A journal-backed alternate name is verified against its actual path below.
            }
            if (row.Task.Mode == WorkMode.Copy)
            {
                if (destination.Length != source.Length)
                {
                    row.Kind = RowKind.ExistingConflict;
                    row.Explanation = "Размер destination изменился после первичной описи.";
                    return;
                }
                var sourceStamp = (source.Length, source.LastWriteTimeUtc);
                var destStamp = (destination.Length, destination.LastWriteTimeUtc);
                FileStamp.Capture(source.FullName, sourceStamp.Item1, sourceStamp.Item2);
                FileStamp.Capture(destination.FullName, destStamp.Item1, destStamp.Item2);
                reporter.Activity(row.Task, "SHA-256 начала/конца source", source.FullName, true);
                EdgeDigest a = EdgeHash.Calculate(source.FullName, g.TailCheckBytes, ct, sourceStamp.Item1);
                FileStamp.Capture(source.FullName, sourceStamp.Item1, sourceStamp.Item2);
                FileStamp.Capture(destination.FullName, destStamp.Item1, destStamp.Item2);
                reporter.Activity(row.Task, "SHA-256 начала/конца destination", destination.FullName, true);
                long start = Stopwatch.GetTimestamp();
                EdgeDigest b = EdgeHash.Calculate(destination.FullName, g.TailCheckBytes, ct, destStamp.Item1);
                reporter.AddDestinationRead(b.BytesRead, Stopwatch.GetTimestamp() - start);
                source.Refresh(); destination.Refresh();
                if (source.Length != sourceStamp.Item1 || source.LastWriteTimeUtc != sourceStamp.Item2 ||
                    destination.Length != destStamp.Item1 || destination.LastWriteTimeUtc != destStamp.Item2)
                {
                    row.Kind = RowKind.ExistingConflict;
                    row.Explanation = "Файл source/destination изменился при проверке контрольных блоков.";
                }
                else if (a.HeadSha256 == b.HeadSha256 && a.TailSha256 == b.TailSha256)
                {
                    row.Kind = RowKind.ExistsVerified;
                    row.Explanation = "Размер и SHA-256 первых/последних блоков совпали; середина не проверена.";
                }
                else
                {
                    row.Kind = RowKind.ExistingConflict;
                    row.Explanation = "SHA-256 первых или последних блоков не совпадает.";
                }
            }
            else
            {
                if (!history.TryGetValue(actualDest, out var saved))
                {
                    row.Kind = source.Extension.Equals(".dt", StringComparison.OrdinalIgnoreCase)
                        ? RowKind.AlternativeRepresentation : RowKind.ExistsUnverified;
                    row.Explanation = source.Extension.Equals(".dt", StringComparison.OrdinalIgnoreCase)
                        ? "В destination найден .7z с соответствующей основой имени (возможно, ручная упаковка .dt); без эталона содержимое не подтверждено."
                        : "Повторно упакованный архив существует, но эталонной записи FileVerified нет.";
                    return;
                }
                if (!saved.SourcePath.Equals(source.FullName, StringComparison.OrdinalIgnoreCase) ||
                    saved.SourceSize != source.Length || saved.TargetSize != destination.Length)
                {
                    row.Kind = RowKind.ExistingConflict;
                    row.Explanation = "Архив не соответствует эталонным размерам/исходному пути из журнала.";
                    return;
                }
                var sourceStamp = (source.Length, source.LastWriteTimeUtc);
                var destStamp = (destination.Length, destination.LastWriteTimeUtc);
                FileStamp.Capture(source.FullName, sourceStamp.Item1, sourceStamp.Item2);
                FileStamp.Capture(destination.FullName, destStamp.Item1, destStamp.Item2);
                reporter.Activity(row.Task, "Проверка блока source по эталону", source.FullName, true);
                EdgeDigest a = EdgeHash.Calculate(source.FullName, saved.HashBlockBytes, ct, sourceStamp.Item1);
                FileStamp.Capture(source.FullName, sourceStamp.Item1, sourceStamp.Item2);
                FileStamp.Capture(destination.FullName, destStamp.Item1, destStamp.Item2);
                reporter.Activity(row.Task, "Проверка блока destination по эталону", destination.FullName, true);
                long start = Stopwatch.GetTimestamp();
                EdgeDigest b = EdgeHash.Calculate(destination.FullName, saved.HashBlockBytes, ct, destStamp.Item1);
                reporter.AddDestinationRead(b.BytesRead, Stopwatch.GetTimestamp() - start);
                source.Refresh(); destination.Refresh();
                bool stable = source.Length == sourceStamp.Item1 && source.LastWriteTimeUtc == sourceStamp.Item2 &&
                    destination.Length == destStamp.Item1 && destination.LastWriteTimeUtc == destStamp.Item2;
                if (stable && a.HeadSha256.Equals(saved.SourceHeadSha256, StringComparison.OrdinalIgnoreCase) &&
                    a.TailSha256.Equals(saved.SourceTailSha256, StringComparison.OrdinalIgnoreCase) &&
                    b.HeadSha256.Equals(saved.TargetHeadSha256, StringComparison.OrdinalIgnoreCase) &&
                    b.TailSha256.Equals(saved.TargetTailSha256, StringComparison.OrdinalIgnoreCase))
                {
                    bool legacy = (saved.DirectObservation || (alternativeName && source.Name.Equals(destination.Name, StringComparison.OrdinalIgnoreCase))) &&
                        a.Size == b.Size && a.HeadSha256 == b.HeadSha256 && a.TailSha256 == b.TailSha256;
                    row.VerifiedLegacyCopy = legacy;
                    row.Kind = legacy ? RowKind.AlternativeRepresentation : RowKind.ExistsVerified;
                    row.Explanation = "Начало/конец source и destination совпали с эталоном журнала." +
                        (alternativeName ? " Имя отличается от текущего профиля; соответствие текущей политике шифрования не подтверждено." : "");
                }
                else
                {
                    row.Kind = RowKind.ExistingConflict;
                    row.Explanation = "Изменение файла или расхождение хешей с эталоном журнала.";
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            row.Kind = RowKind.SourceError;
            row.Explanation = "Ошибка проверки: " + ex.Message;
        }
    }

    private static IReadOnlyList<ScanRow> ReclassifyMissing(List<ScanRow> group,
        HashSet<string> chainKeys, GeneralOptions settings)
    {
        var changed = new List<ScanRow>();
        var chain = group.Where(r => chainKeys.Contains(r.RowKey))
            .OrderBy(r => r.Source.OrderDate).ToList();
        bool chainChecked = chain.Count > 0 && chain.All(r =>
            r.CheckState != ScanCheckState.Pending && r.Kind is not
            (RowKind.SourceBusy or RowKind.SourceZero or RowKind.SourceError or RowKind.SourceRecent or
             RowKind.DestinationUnavailable or RowKind.DestinationUncomparable));
        var present = chain.Where(r => r.DestinationFileExists == true).ToArray();
        bool hasAnchor = present.Any(r => r.Kind == RowKind.ExistsVerified);
        bool allPresentAssessed = present.All(r => r.Kind is RowKind.ExistsVerified or
            RowKind.ExistingConflict or RowKind.InterruptedTarget or RowKind.DestinationZero);
        bool canFillChain = chainChecked && hasAnchor && allPresentAssessed &&
            present.All(r => r.Kind == RowKind.ExistsVerified);
        int firstConfirmedIndex = chain.FindIndex(r => r.Kind == RowKind.ExistsVerified);
        int lastConfirmedIndex = chain.FindLastIndex(r => r.Kind == RowKind.ExistsVerified);
        foreach (var r in chain)
        {
            bool conflict = r.CheckState != ScanCheckState.Pending &&
                r.Kind is RowKind.ExistingConflict or RowKind.InterruptedTarget or RowKind.DestinationZero;
            if (r.IsChainConflict != conflict)
            {
                r.IsChainConflict = conflict;
                changed.Add(r);
            }
        }

        bool independentFull = chain.Count == 0 && group.Count(r => !r.IsDestinationRecord) >= 3 &&
            LooksLikeIndependentFulls(group);
        // A validated manually copied .dt or .7z is chronologically present in destination,
        // even though it does NOT satisfy Mode=archive/PasswordMode=required.
        // Preserve the historical .dt-only rule even if its sizes vary widely.
        // For .7z only use it for an independent-full series with similar sizes.
        // This NEVER makes it an increment-chain anchor or a completed archive.
        // For .7z, require the independent-full heuristic; never use plain copies as chain verification.
        bool legacyFullGroup = group.All(r => r.Source.File.Extension.Equals(".dt", StringComparison.OrdinalIgnoreCase)) ||
            (independentFull && group.All(r => r.Source.File.Extension.Equals(".7z", StringComparison.OrdinalIgnoreCase)));
        var anchors = group.Where(r => r.Kind == RowKind.ExistsVerified ||
                (legacyFullGroup && r.Kind == RowKind.AlternativeRepresentation && r.VerifiedLegacyCopy))
            .OrderBy(r => r.Source.OrderDate).ToArray();
        DateTime? oldestAnchor = anchors.Length > 0 ? anchors[0].Source.OrderDate : null;
        DateTime? newestAnchor = anchors.Length > 0 ? anchors[^1].Source.OrderDate : null;
        // A 14-day-old verified presence is evidence of retained history, not
        // proof of a deliberate retention policy; the boundary is a hypothesis.
        bool retentionEvidence = oldestAnchor.HasValue &&
            (DateTime.Today - oldestAnchor.Value.Date).TotalDays >= settings.HistoryAnchorMinDays;

        foreach (var row in group.Where(r => r.EligibleForPlan && r.CheckState == ScanCheckState.Completed))
        {
            RowKind kind;
            bool include;
            string reason;
            int ci = chain.FindIndex(r => ReferenceEquals(r, row));
            if (ci >= 0 && canFillChain && ci > firstConfirmedIndex && ci < lastConfirmedIndex)
            {
                kind = RowKind.ChainGap; include = true;
                reason = "Внутренний пробел предполагаемой цепочки: подтверждённые звенья есть до и после этого файла.";
            }
            else if (ci == 0 && canFillChain && lastConfirmedIndex > 0)
            {
                kind = RowKind.MissingBase; include = true;
                reason = "Отсутствует предполагаемый полный архив, хотя его последующие звенья подтверждены.";
            }
            else if (ci >= 0 && canFillChain && ci > lastConfirmedIndex)
            {
                kind = RowKind.New; include = true;
                reason = "Новый хвост предполагаемой цепочки: все подтверждённые звенья находятся раньше; это не пробел.";
            }
            else if (newestAnchor is null)
            {
                kind = RowKind.InitialSelection; include = false;
                reason = "Нет проверенной опорной копии в destination (включая сопоставленные старые обычные копии); требуется ручной выбор.";
            }
            else if (independentFull && retentionEvidence && oldestAnchor.HasValue &&
                row.Source.OrderDate < oldestAnchor.Value)
            {
                kind = RowKind.Historical; include = false;
                reason = $"Старее первой подтверждённой копии ({oldestAnchor:yyyy-MM-dd}). Граница хранения предположительная.";
            }
            else if (independentFull && retentionEvidence && oldestAnchor.HasValue &&
                row.Source.OrderDate >= oldestAnchor.Value && row.Source.OrderDate <= newestAnchor.Value)
            {
                kind = RowKind.HistoryGap; include = true;
                reason = "Пропуск среди независимых полных копий внутри наблюдаемого периода хранения; автоматически в плане (при необходимости снимите отметку).";
            }
            else if (row.Source.OrderDate > newestAnchor.Value)
            {
                kind = RowKind.New; include = true;
                reason = "Новее последней проверенной копии в destination; старая проверенная копия также учитывается как хронологическая опора, без требования её повторного архивирования.";
            }
            else if (ci >= 0)
            {
                kind = RowKind.InitialSelection; include = false;
                reason = "Возможный ранний пробел гипотетической цепочки; подтверждения для автоматического отбора недостаточно.";
            }
            else if (row.Source.OrderDate < oldestAnchor)
            {
                kind = RowKind.Historical; include = false;
                reason = "Старее первой подтверждённой копии; ручной выбор возможен. Политика хранения неизвестна.";
            }
            else
            {
                kind = independentFull ? RowKind.HistoryGap : RowKind.InitialSelection;
                include = false;
                reason = independentFull ? "Между подтверждёнными полными копиями; требуется подтверждение границы хранения."
                    : "Отсутствующий старый файл вне подтверждённой цепочки; требуется ручной выбор.";
            }
            // HistoryAnchorMinDays is ONLY evidence for a presumed retention boundary.
            // It is not a maximum age for automatic operations. Independently cap
            // automatic planning so an old missing full backup cannot unexpectedly
            // enqueue months of data simply because destination contains an old copy.
            // Do not cap verified dependent elements of the latest incremental chain:
            // an older full/base can be required to make that chain recoverable.
            int maxAutoDays = row.Task.AutoPlanMaxAgeDays ?? settings.AutoPlanMaxAgeDays;
            bool verifiedChainDependency = ci >= 0 && canFillChain;
            if (include && maxAutoDays > 0 && !verifiedChainDependency)
            {
                if (!row.Source.DateFromName)
                {
                    kind = RowKind.InitialSelection; include = false;
                    reason = $"Дата резервной копии не распознана в имени. AutoPlanMaxAgeDays={maxAutoDays}: " +
                        "для автоматического выбора недостаточно надёжной даты; доступен ручной выбор.";
                }
                else if (row.Source.OrderDate.Date > DateTime.Today)
                {
                    kind = RowKind.InitialSelection; include = false;
                    reason = "Дата резервной копии в имени позже сегодняшней. " +
                        "Автоматический перенос отключён до ручного подтверждения.";
                }
                else if (row.Source.OrderDate.Date < DateTime.Today.AddDays(-maxAutoDays))
                {
                    kind = RowKind.Historical; include = false;
                    reason = $"Дата резервной копии старше разрешённых {maxAutoDays} дней " +
                        $"(AutoPlanMaxAgeDays={maxAutoDays}); доступен только ручной выбор.";
                }
            }
            if (row.Kind != kind || row.Include != include || row.Explanation != reason)
            {
                row.Kind = kind; row.Include = include; row.Explanation = reason;
                changed.Add(row);
            }
        }
        return changed.DistinctBy(x => x.RowKey).ToArray();
    }

    private static bool LooksLikeIndependentFulls(List<ScanRow> group)
    {
        // Avoid mistaking size-varying incremental series for independent daily fulls.
        var candidates = group.Where(r => !r.IsDestinationRecord && r.SourceSizeAtInventory > 0)
            .OrderByDescending(r => r.Source.OrderDate).Take(20).ToArray();
        if (candidates.Length < 3) return false;
        long min = candidates.Min(r => r.SourceSizeAtInventory);
        long max = candidates.Max(r => r.SourceSizeAtInventory);
        return max / (double)min <= 2.5;
    }

    // Rebuild only from the metadata and verification decisions already in memory;
    // this does not access source/destination or alter the copy queue.
    public static void RefreshChainVisualizations(ScanSnapshot scan) => BuildChainVisualizations(scan);

    private static void BuildChainVisualizations(ScanSnapshot scan)
    {
        scan.ChainVisualizations.Clear();
        scan.CompletedChainObservations.Clear();
        foreach (var group in scan.Rows.Where(r => !r.IsDestinationRecord)
                     .GroupBy(r => (r.Task.Number, r.Source.Series.ToUpperInvariant())))
        {
            var ordered = group.OrderBy(r => r.Source.OrderDate).ThenBy(r => r.Source.File.Name).ToList();
            if (ordered.Count == 0) continue;
            // Drawing can start with one new full (or a full + one incremental),
            // without treating the grouping as proven for automatic backup decisions.
            var analysis = ChainStartOverrides.Analyze(ordered, x => x.Source.File.Name,
                x => x.Size, scan.ManualChainStarts, ordered[0].Task.Source, ordered[0].Source.Series);
            int head = analysis.LatestStart;
            // Make a conflicting series editable even if the automatic heuristic found no start.
            if (head < 0 && scan.ConflictingChainKeys.Contains(ChainStartOverrides.Key(ordered[0].Task.Source, ordered[0].Source.Series))) head = 0;
            if (head < 0) continue;
            bool manual = scan.ManualChainStarts.TryGetValue(ChainStartOverrides.Key(ordered[0].Task.Source, ordered[0].Source.Series), out var rules) &&
                ordered.Any(x => rules.ContainsKey(x.Source.File.Name));
            var chain = ordered.Skip(head).ToList();
            var first = chain[0].Source.OrderDate;
            var last = chain[^1].Source.OrderDate;
            var onlyDest = scan.Rows.Where(r => r.Task.Number == group.Key.Number &&
                    r.IsDestinationRecord &&
                    r.Source.Series.Equals(chain[0].Source.Series, StringComparison.OrdinalIgnoreCase) &&
                    r.Source.OrderDate >= first && r.Source.OrderDate <= last.AddDays(1))
                .ToList();
            var segments = chain.Select(r => new ChainSegment(r.Source.File.Name, r.Source.File.FullName,
                    r.Source.OrderDate, r.Size, true, r.DestinationFileExists, r.Status,
                    r.Kind == RowKind.AlternativeRepresentation,
                    r.Kind == RowKind.InterruptedTarget))
                .Concat(onlyDest.Select(r => new ChainSegment(r.Source.File.Name, r.TargetPath,
                    r.Source.OrderDate, r.Size, false, true, r.Status)))
                .OrderBy(r => r.Date).ThenBy(r => r.FileName, StringComparer.OrdinalIgnoreCase).ToArray();
            // Old chain lengths: use only groups bounded by two recognized full-file starts.
            List<int> starts = analysis.FullStarts.ToList();
            var previous = new List<List<ScanRow>>();
            for (int i = 0; i + 1 < starts.Count; i++)
            {
                var old = ordered.Skip(starts[i]).Take(starts[i + 1] - starts[i]).ToList();
                if (old.Count >= 3 && analysis.Confident) previous.Add(old);
            }
            foreach (var old in previous)
                scan.CompletedChainObservations.Add(new ChainHistoryObservation(chain[0].Task.Number,
                    chain[0].Source.Series, old[0].Source.OrderDate, old.Count,
                    ChainNaturalWidth(old.Select(r => r.Size).ToArray())));
            var historical = scan.CompletedChainObservations.Where(x =>
                    x.TaskNumber == chain[0].Task.Number &&
                    x.Series.Equals(chain[0].Source.Series, StringComparison.OrdinalIgnoreCase))
                .Concat(scan.PriorChainObservations.Where(x =>
                    x.TaskNumber == chain[0].Task.Number &&
                    x.Series.Equals(chain[0].Source.Series, StringComparison.OrdinalIgnoreCase) &&
                    x.Started < first))
                .DistinctBy(x => x.Started.Date).ToList();
            int? expectedCount = historical.Count == 0 ? null :
                historical.Select(x => x.Count).OrderBy(x => x).ElementAt(historical.Count / 2);
            double? typicalWidth = historical.Count == 0 ? null :
                historical.Select(x => x.NaturalWidth).OrderBy(x => x).ElementAt(historical.Count / 2);
            scan.ChainVisualizations.Add(new ChainVisualization(chain[0].Task.Number,
                chain[0].Task.DisplayName, chain[0].Source.Series, first, segments, expectedCount, typicalWidth, manual));
        }
        // Exactly ONE visual line per task: its most recent identifiable incremental chain.
        var latestPerTask = scan.ChainVisualizations.GroupBy(x => x.TaskNumber)
            .Select(g => g.OrderByDescending(x => scan.ConflictingChainKeys.Contains(ChainStartOverrides.Key(
                    scan.Rows.First(r => r.Task.Number == x.TaskNumber).Task.Source, x.Series)))
                .ThenByDescending(x => x.Started).First())
            .OrderBy(x => x.TaskNumber).ToArray();
        scan.ChainVisualizations.Clear();
        scan.ChainVisualizations.AddRange(latestPerTask);
    }

    public static double ChainNaturalWidth(IReadOnlyList<long> bytes)
    {
        if (bytes.Count == 0) return 0;
        double full = Math.Max(1, bytes[0]);
        return bytes.Sum(x => Math.Clamp(170 * Math.Pow(Math.Max(1, x) / full, 0.25), 16, 180)) +
            Math.Max(0, bytes.Count - 1) * 6;
    }

    private static bool CanOpenWithoutWriter(string path, out string? reason)
    {
        try
        {
            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            reason = null; return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { reason = ex.Message; return false; }
    }

    private static void CheckOutputCollisions(ScanSnapshot result)
    {
        foreach (var dup in result.Rows.Where(r => !r.IsDestinationRecord)
                     .GroupBy(r => r.TargetPath, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
        {
            foreach (var row in dup)
            {
                row.Kind = RowKind.ExistingConflict;
                row.Include = false;
                row.CheckState = ScanCheckState.MetadataOnly;
                row.Explanation = "Несколько файлов претендуют на один целевой путь.";
            }
            result.Diagnostics.Add(D("План", Importance.Error, "Коллизия целевого имени: " + dup.Key));
        }
        // This happens after TaskListed notifications; emit corrected state in the
        // inventory-complete notification so no stale conflict row is displayed.
    }

    public static void RecalculateCapacity(ScanSnapshot result)
    {
        result.Diagnostics.RemoveAll(d => d.Scope == "Свободное место");
        CheckCapacity(result);
    }
    private static void CheckCapacity(ScanSnapshot result)
    {
        var grouped = result.Rows.Where(r => r.Include && r.CheckState == ScanCheckState.Completed)
            .GroupBy(r => result.DestinationRootByTask.GetValueOrDefault(r.Task.Number, "#" + r.Task.Number),
                StringComparer.OrdinalIgnoreCase);
        foreach (var group in grouped)
        {
            long total = group.Sum(r => r.Size);
            long reserve = Math.Max(512L * 1024 * 1024, total / 20);
            long? free = group.Select(r => result.FreeBytesByTask.GetValueOrDefault(r.Task.Number))
                .FirstOrDefault(x => x.HasValue);
            if (!free.HasValue)
            {
                result.Diagnostics.Add(D("Свободное место", Importance.Warning,
                    $"{group.Key}: требуется минимум {FormatSize(total)} (+ резерв {FormatSize(reserve)}), доступное место неизвестно."));
                continue;
            }
            result.Diagnostics.Add(D("Свободное место",
                free.Value < total || free.Value - total < reserve ? Importance.Error : Importance.Info,
                 $"{group.Key}: требуется {FormatSize(total)} (+ резерв {FormatSize(reserve)}), свободно {FormatSize(free.Value)}, " +
                 $"останется {(free.Value >= total ? FormatSize(free.Value - total) : "-" + FormatSize(total - free.Value))}."));
        }
    }
    public static string FormatSize(long bytes)
    {
        double value = bytes;
        string[] units = ["Б", "КиБ", "МиБ", "ГиБ", "ТиБ"];
        int i = 0;
        while (value >= 1024 && i < units.Length - 1) { value /= 1024; i++; }
        return $"{value:N2} {units[i]}";
    }
    private static Diagnostic D(string scope, Importance importance, string detail) => new()
        { Scope = scope, Importance = importance, Detail = detail };

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string lpDirectoryName,
        out ulong lpFreeBytesAvailable, out ulong lpTotalNumberOfBytes, out ulong lpTotalNumberOfFreeBytes);
    private static bool TryFreeSpace(string dest, out ulong free)
    {
        try
        {
            string path = Path.EndsInDirectorySeparator(dest) ? dest : dest + Path.DirectorySeparatorChar;
            return GetDiskFreeSpaceEx(path, out free, out _, out _);
        }
        catch { free = 0; return false; }
    }
}
