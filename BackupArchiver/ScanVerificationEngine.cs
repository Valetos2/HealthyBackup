using System.Diagnostics;
using System.Security.Cryptography;

namespace BackupArchiver;

// Immutable worker-to-UI messages. BytesRead is actual managed stream reads, not disk I/O.
internal sealed record DeepScanUpdate(int Task, string Stage, string Path, int Done, int Total,
    long PlannedBytes, double WorkBytes, long BytesRead, int Percent, bool Estimated,
    double CurrentKiB, double AverageKiB, double ElapsedSeconds, double? EtaSeconds,
    DateTimeOffset? LastRead, int Passed, int Failed, int TaskDone, int TaskTotal,
    IReadOnlyList<ScanRowView>? Rows = null, IReadOnlyList<Diagnostic>? Diagnostics = null,
    int Skipped = 0, int FilesDone = 0, int FilesTotal = 0, int FileIndex = 0,
    double? FileEtaSeconds = null, IReadOnlyDictionary<int, int>? TaskTotals = null);

internal static class ScanVerificationEngine
{
    private enum CheckKind { Archive, Structure, Hash }
    private sealed record Work(ScanRow Row, CheckKind Kind, long Size, long Budget, string? CandidatePath = null)
    {
        public string Path => CandidatePath ?? Row.DisplayDestinationPath;
    }

    public static void Run(ScanSnapshot snapshot, SevenZipCandidate? library, string? password,
        CancellationToken token, Action<int, string, string>? activity = null, Journal? journal = null,
        Action<DeepScanUpdate>? progress = null, string? profile = null, string? scanId = null)
    {
        var settings = snapshot.General;
        if ((!settings.ScanVerifyArchives && !settings.CheckArchiveStructure) && !settings.ScanCompareCopies) return;
        if (settings.ScanVerifyArchives && library is null)
            snapshot.Diagnostics.Add(new Diagnostic { Scope = "Полная проверка архивов", Importance = Importance.Warning,
                Detail = "Тест существующих 7z пропущен: подходящая 7z.dll не обнаружена." });
        var references = new Dictionary<string, Journal.FullCopyReference>(StringComparer.OrdinalIgnoreCase);
        if (settings.ScanCompareCopies && journal is not null)
        {
            try { references = journal.ReadFullCopyReferences(token); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                snapshot.Diagnostics.Add(new Diagnostic { Scope = "Эталон SHA-256", Importance = Importance.Warning,
                    Detail = "Не удалось прочитать эталоны из журнала: " + ex.Message });
            }
        }
        var history = new Dictionary<string, DeepCheckEvidence>(StringComparer.OrdinalIgnoreCase);
        if (settings.ScanResumeChecks && journal is not null)
        {
            try { history = journal.ReadDeepChecks(token); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { snapshot.Diagnostics.Add(new Diagnostic { Scope = "История проверок", Importance = Importance.Warning, Detail = "История недоступна; проверки выполняются заново." }); }
        }
        using var sharedHashes = SharedSourceHashes.Begin();
        var sourceHistory = new Dictionary<string, SourceHashObservation>(StringComparer.OrdinalIgnoreCase);
        if (settings.ScanCompareCopies && settings.ScanResumeChecks && journal is not null)
        {
            try { sourceHistory = journal.ReadSourceHashes(token); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { snapshot.Diagnostics.Add(new Diagnostic { Scope = "Кэш SHA-256", Importance = Importance.Warning, Detail = "История исходников недоступна; будет выполнено чтение." }); }
        }
        int resumed = 0;
        string? SourcePath(ScanRow row) => row.IsDestinationRecord ? null : row.Source.File.FullName;
        bool TryResume(Work w)
        {
            if (w.Kind == CheckKind.Structure || !history.TryGetValue(Journal.DeepKey(profile, w.Row.Task.DisplayId,
                w.Kind.ToString(), SourcePath(w.Row), w.Path), out var old) || !old.Fresh(settings.ScanRecheckDays, DateTimeOffset.UtcNow)) return false;
            if (w.Row.Kind == RowKind.SourceError || (string.Equals(w.Path, w.Row.DisplayDestinationPath, StringComparison.OrdinalIgnoreCase) &&
                (w.Row.Kind is RowKind.ExistingConflict or RowKind.InterruptedTarget or RowKind.DestinationZero || w.Row.FullReferenceMismatchAtScan))) return false;
            try
            {
                var target = DeepFingerprint.Capture(w.Path, w.Size, settings.TailCheckBytes, token);
                if (old.Target != target) return false;
                if (w.Kind == CheckKind.Hash)
                {
                    if (w.Row.IsDestinationRecord)
                    {
                        if (!references.TryGetValue(w.Path, out var reference) || reference.Size != target.Size ||
                            !string.Equals(old.TargetSha256, reference.Sha256, StringComparison.OrdinalIgnoreCase)) return false;
                    }
                    else
                    {
                        if (old.Representation is not ("direct" or "wrapped") || !string.Equals(old.SourceSha256, old.TargetSha256, StringComparison.OrdinalIgnoreCase)) return false;
                        var source = DeepFingerprint.Capture(w.Row.Source.File.FullName, w.Row.Size, settings.TailCheckBytes, token, w.Row.SourceModifiedAtInventory);
                        if (!sourceHistory.TryGetValue(SharedSourceHashes.Canonical(w.Row.Source.File.FullName), out var newestSource) ||
                            newestSource.Fingerprint != source || !string.Equals(newestSource.Sha256, old.SourceSha256, StringComparison.OrdinalIgnoreCase)) return false;
                        if (old.Source != source || (old.SourceCheckedAt is DateTimeOffset checkedAt &&
                            (checkedAt > DateTimeOffset.UtcNow || (settings.ScanRecheckDays > 0 && DateTimeOffset.UtcNow - checkedAt >= TimeSpan.FromDays(settings.ScanRecheckDays))))) return false;
                        if (references.TryGetValue(w.Path, out var reference) && (!string.Equals(old.SourceSha256, reference.Sha256, StringComparison.OrdinalIgnoreCase) || reference.Size != w.Row.Size || !string.Equals(reference.SourcePath, SourcePath(w.Row), StringComparison.OrdinalIgnoreCase))) return false;
                        MarkConfirmed(w.Row, w.Path, old.Representation, earlier: true);
                    }
                    w.Row.HashScanResult = "проверен ранее";
                }
                else w.Row.ArchiveScanResult = "проверен ранее";
                w.Row.Explanation += $" | {w.Kind}: проверен ранее {old.CheckedAt.LocalDateTime:dd.MM.yyyy HH:mm}: {w.Path}; размер, время и края совпали. Полное чтение в этом сеансе не выполнялось.";
                resumed++;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }
        var plan = new List<Work>();
        const long GiB = 1024L * 1024 * 1024;
        foreach (var task in snapshot.CheckedTaskList.OrderBy(t => t.Number))
        {
            token.ThrowIfCancellationRequested();
            var candidates = snapshot.Rows.Where(r => r.Task.Number == task.Number && r.DestinationFileExists == true)
                .OrderByDescending(r => r.Source.OrderDate)
                .ThenByDescending(r => r.Source.File.Name, StringComparer.OrdinalIgnoreCase).ToArray();
            if ((settings.ScanVerifyArchives && library is not null) || (settings.CheckArchiveStructure && !settings.ScanVerifyArchives))
            {
                int examined = 0, skipped = 0;
                foreach (var row in candidates.Where(r => Path.GetExtension(r.DisplayDestinationPath).Equals(".7z", StringComparison.OrdinalIgnoreCase))
                             .DistinctBy(r => r.DisplayDestinationPath, StringComparer.OrdinalIgnoreCase))
                {
                    token.ThrowIfCancellationRequested();
                    
                    try
                    {
                        var file = new FileInfo(row.DisplayDestinationPath);
                        long size = file.Length;
                        if (settings.ScanVerifyArchivesMaxGiB > 0 && size > settings.ScanVerifyArchivesMaxGiB * GiB) { skipped++; continue; }
                        var work = new Work(row, settings.ScanVerifyArchives ? CheckKind.Archive : CheckKind.Structure,
                            size, Math.Max(1, settings.ScanVerifyArchives ? size : Math.Min(size, 16L * 1024 * 1024 + 32)));
                        if (TryResume(work)) continue;
                        if (settings.ScanVerifyArchivesPerTask > 0 && examined >= settings.ScanVerifyArchivesPerTask) continue;
                        plan.Add(work); examined++;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        snapshot.Diagnostics.Add(new Diagnostic { Scope = "Проверка 7z", Importance = Importance.Warning,
                            Detail = $"{task.DisplayId}: невозможно определить размер {row.DisplayDestinationPath}: {ex.Message}" });
                    }
                }
                if (skipped > 0) snapshot.Diagnostics.Add(new Diagnostic { Scope = "Лимит проверки 7z", Detail = $"{task.DisplayId}: пропущено из-за размера {skipped}." });
            }
            if (settings.ScanCompareCopies)
            {
                int examined = 0, skipped = 0;
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var row in candidates.Where(r => (!r.IsDestinationRecord &&
                    (task.Mode == WorkMode.Archive ? r.Kind is not (RowKind.SourceBusy or RowKind.SourceZero or RowKind.SourceRecent or RowKind.SourceError) : r.Kind == RowKind.ExistsVerified)) ||
                    ((r.Kind is RowKind.DestinationOnly or RowKind.DestinationUncomparable) && references.ContainsKey(r.DisplayDestinationPath))))
                {
                    token.ThrowIfCancellationRequested();
                    var paths = new[] { row.DisplayDestinationPath }.Concat(row.DeepAlternativePaths).Distinct(StringComparer.OrdinalIgnoreCase);
                    foreach (string path in paths)
                    {
                        token.ThrowIfCancellationRequested();
                        if (!seen.Add((SourcePath(row) ?? "") + "|" + path)) continue;
                        try
                        {
                            long size = new FileInfo(path).Length;
                            if (size <= 0) continue;
                            if (settings.ScanCompareCopiesMaxGiB > 0 && Math.Max(row.Size, size) > settings.ScanCompareCopiesMaxGiB * GiB) { skipped++; continue; }
                            var work = new Work(row, CheckKind.Hash, size, Math.Max(1, row.IsDestinationRecord ? size : row.Size + size), path);
                            if (TryResume(work)) continue;
                            if (settings.ScanCompareCopiesPerTask > 0 && examined >= settings.ScanCompareCopiesPerTask) continue;
                            plan.Add(work); examined++;
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        { snapshot.Diagnostics.Add(new Diagnostic { Scope = "Полный SHA-256", Importance = Importance.Warning, Detail = $"{task.DisplayId}: {path}: метаданные недоступны." }); }
                    }
                }
                if (skipped > 0) snapshot.Diagnostics.Add(new Diagnostic { Scope = "Лимит проверки копий", Detail = $"{task.DisplayId}: пропущено из-за размера {skipped}." });
            }
        }
        if (resumed > 0) snapshot.Diagnostics.Add(new Diagnostic { Scope = "История проверок", Detail = $"Пропущено ранее успешных проверок: {resumed}. Лимиты расходуются только на новые проверки." });
        // Per-task limits are selected first. Then interleave tasks by global date;
        // group both tests of the same physical file so they run consecutively.
        plan = plan.GroupBy(w => (w.Row.Task.Number, w.Path.ToUpperInvariant()))
            .OrderByDescending(g => g.Max(w => w.Row.Source.OrderDate))
            .ThenBy(g => g.Key.Item1).ThenBy(g => g.Key.Item2, StringComparer.OrdinalIgnoreCase)
            .SelectMany(g => g.OrderBy(w => w.Kind)).ToList();
        foreach (var w in plan)
        {
            if (w.Kind == CheckKind.Hash) w.Row.HashScanResult = "ожидает";
            else w.Row.ArchiveScanResult = "ожидает";
        }
        var taskTotals = plan.GroupBy(w => w.Row.Task.Number).ToDictionary(g => g.Key, g => g.Count());
        var taskDone = new Dictionary<int, int>();
        long planned = plan.Sum(w => w.Budget), processed = 0, readTotal = 0;
        int done = 0, passed = 0, failed = 0, filesDone = 0;
        int filesTotal = plan.Select(w => (w.Row.Task.Number, w.Path.ToUpperInvariant())).Distinct().Count();
        var clock = Stopwatch.StartNew();
        DateTimeOffset? lastRead = null;
        progress?.Invoke(new DeepScanUpdate(0, "План дополнительных проверок", "", 0, plan.Count, planned, 0, 0, 0,
            false, 0, 0, 0, null, null, 0, 0, 0, 0,
            snapshot.Rows.Select(ScanRowView.From).ToArray(), snapshot.Diagnostics.ToArray(), FilesTotal: filesTotal, TaskTotals: taskTotals));
        for (int index = 0; index < plan.Count; index++)
        {
            var work = plan[index];
            token.ThrowIfCancellationRequested();
            var row = work.Row;
            int task = row.Task.Number;
            string path = work.Path;
            string kind = work.Kind.ToString();
            string stage = work.Kind switch { CheckKind.Archive => "Полный тест 7z", CheckKind.Hash => "SHA-256", _ => "Структура 7z" };
            var phase = Stopwatch.StartNew();
            long currentRead = 0, lastSampleRead = 0, lastReportTicks = 0;
            double currentSpeed = 0, fraction = 0, lastSampleSeconds = 0;
            bool estimated = work.Kind != CheckKind.Hash;
            var metricGate = new object();
            int? nativePercent = null;
            long nativePercentTicks = 0;
            string outcome = "passed", detail = "";
            string? sourceDigest = null, targetDigest = null;
            DateTimeOffset? sourceCheckedAt = null;
            string? sourceHashOrigin = null;
            DeepFingerprint? sourceFingerprint = null, targetFingerprint = null;
            string representation = "archive";
            DeepCheckEvidence? evidence = null;
            DateTime? targetModifiedUtc = null;
            bool finished = false;
            bool libraryLeaseReleased = false, inputClosed = false;
            DateTimeOffset? cancellationObservedAt = null, inputClosedAt = null, leaseReleasedAt = null;
            void Publish(bool force = false, bool result = false)
            {
                if (progress is null) return;
                if (!force && Stopwatch.GetTimestamp() - lastReportTicks < Stopwatch.Frequency / 4) return;
                lastReportTicks = Stopwatch.GetTimestamp();
                double seconds = phase.Elapsed.TotalSeconds;
                if (seconds - lastSampleSeconds >= 0.25)
                {
                    currentSpeed = (currentRead - lastSampleRead) / (seconds - lastSampleSeconds) / 1024;
                    lastSampleRead = currentRead; lastSampleSeconds = seconds;
                }
                double effective = processed + (finished ? 0 : work.Budget * fraction);
                double elapsed = clock.Elapsed.TotalSeconds;
                double? eta = effective > 0 && planned > effective && elapsed >= 2 ? elapsed * (planned - effective) / effective : null;
                progress(new DeepScanUpdate(task, stage, path, done, plan.Count, planned, effective,
                    readTotal + (finished ? 0 : currentRead), finished ? (outcome == "passed" ? 100 : 0) : (int)Math.Clamp(fraction * 100, 0, 99), estimated,
                    currentSpeed, currentRead / Math.Max(0.001, seconds) / 1024, elapsed, eta, lastRead,
                    passed, failed, taskDone.GetValueOrDefault(task), taskTotals[task],
                    result ? new[] { ScanRowView.From(row) } : null, result ? snapshot.Diagnostics.ToArray() : null,
                    0, filesDone, filesTotal, index + 1,
                    !finished && fraction > 0.005 && seconds >= 2 ? seconds * (1-fraction)/fraction : null));
            }
            void Stage(string text)
            {
                stage = text; activity?.Invoke(task, stage, path); Publish(true);
            }
            void Read(long n, long offset = 0)
            {
                lock (metricGate)
                {
                    currentRead = Math.Max(currentRead, offset + n); lastRead = DateTimeOffset.Now;
                    if (work.Kind == CheckKind.Archive && nativePercent is int pct && Stopwatch.GetTimestamp() - nativePercentTicks < 3 * Stopwatch.Frequency)
                    { fraction = Math.Clamp(pct / 100.0, 0, .99); estimated = false; }
                    else { fraction = Math.Clamp(currentRead / (double)work.Budget, 0, .99); estimated = work.Kind != CheckKind.Hash || representation == "wrapped"; }
                    Publish();
                }
            }
            if (work.Kind == CheckKind.Hash) row.HashScanResult = "проверяется";
            else row.ArchiveScanResult = "проверяется";
            Publish(true, true);
            journal?.Write("ScanCheckStarted", new { ini = profile, scanId, task = row.Task.DisplayId,
                sourcePath = row.IsDestinationRecord ? null : row.Source.File.FullName, targetPath = path,
                check = kind, size = work.Size });
            try
            {
                token.ThrowIfCancellationRequested();
                if (work.Kind == CheckKind.Archive)
                {
                    var lease = ArchiveEngine.Acquire(library!, token, () => Stage("Ожидает 7z.dll"));
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        phase.Restart(); lastSampleSeconds = 0; lastSampleRead = 0;
                        Stage("Полный тест 7z");
                        var stamp = FileStamp.Capture(path, work.Size);
                        targetFingerprint = DeepFingerprint.Capture(path, work.Size, settings.TailCheckBytes, token, stamp.ModifiedUtc);
                        targetModifiedUtc = stamp.ModifiedUtc;
                        ArchiveEngine.VerifyExisting(path, password, token, n => Read(n), pct =>
                        {
                            // Some versions emit only zero; retain the read estimate in that case.
                            lock (metricGate)
                            {
                                if (pct > 0 && pct != nativePercent) { nativePercent = pct; nativePercentTicks = Stopwatch.GetTimestamp(); fraction = pct / 100.0; estimated = false; Publish(); }
                            }
                        }, inputReleased: () => { inputClosed = true; inputClosedAt = DateTimeOffset.Now; }, cancellationObserved: () => cancellationObservedAt = DateTimeOffset.Now);
                        stamp.Check(path);
                    }
                    finally { lease.Dispose(); libraryLeaseReleased = true; leaseReleasedAt = DateTimeOffset.Now; }
                    row.ArchiveTestPassedAtScan = true;
                    row.ArchiveScanResult = "проверен";
                    detail = "Полный тест распаковки существующего 7z выполнен успешно.";
                }
                else if (work.Kind == CheckKind.Structure)
                {
                    var header = ArchiveStructureProbe.Check(path, token, n => Read(n));
                    token.ThrowIfCancellationRequested();
                    outcome = header.Verdict == ArchiveHeaderVerdict.StructureReadable ? "passed" :
                        header.Verdict == ArchiveHeaderVerdict.Broken ? "mismatch" : "unconfirmed";
                    detail = header.Detail;
                    row.ArchiveScanResult = outcome == "passed" ? "структура ОК" : header.Verdict == ArchiveHeaderVerdict.Broken ? "структура повреждена" : "структура не подтверждена";
                    if (outcome != "passed") snapshot.Diagnostics.Add(new Diagnostic { Scope = "Структура 7z", Importance = header.Verdict == ArchiveHeaderVerdict.Broken ? Importance.Error : Importance.Warning,
                        Detail = $"{row.Task.DisplayId}: {path}: {detail}" });
                }
                else
                {
                    references.TryGetValue(path, out var reference);
                    string src = row.Source.File.FullName;
                    var stamp = FileStamp.Capture(path, work.Size);
                    targetModifiedUtc = stamp.ModifiedUtc;
                    if (reference is not null && (reference.Size != stamp.Size || (!row.IsDestinationRecord && !string.Equals(reference.SourcePath, src, StringComparison.OrdinalIgnoreCase))))
                    {
                        ReportReferenceMismatch(row, snapshot, path, "Размер или исходный путь не совпадает с эталоном из журнала; полное чтение пропущено.");
                        outcome = "mismatch"; detail = "Размер не по эталону";
                    }
                    else if (!row.IsDestinationRecord && row.Task.Mode == WorkMode.Copy && row.Size != work.Size)
                    {
                        outcome = "mismatch"; detail = "Размеры source и destination различаются; чтение содержимого пропущено.";
                    }
                    else if (row.IsDestinationRecord)
                    {
                        targetFingerprint = DeepFingerprint.Capture(path, work.Size, settings.TailCheckBytes, token, stamp.ModifiedUtc);
                        representation = "reference";
                        if (reference is null) throw new IOException("Нет эталона исходного потока.");
                        Stage("SHA-256 destination по эталону");
                        var targetHash = FullFileHash.Sha256(path, token, expectedSize: work.Size, bytesRead: n => Read(n));
                        targetDigest = Convert.ToHexString(targetHash);
                        if (!string.Equals(reference.Sha256, targetDigest, StringComparison.OrdinalIgnoreCase))
                        { ReportReferenceMismatch(row, snapshot, path, "Полный SHA-256 не по эталону."); outcome = "mismatch"; detail = "SHA-256 не по эталону."; }
                        else { row.FullReferenceMatchedAtScan = true; detail = "SHA-256 destination совпал с эталоном журнала."; }
                    }
                    else
                    {
                        targetFingerprint = DeepFingerprint.Capture(path, work.Size, settings.TailCheckBytes, token, stamp.ModifiedUtc);
                        sourceFingerprint = DeepFingerprint.Capture(src, row.Size, settings.TailCheckBytes, token, row.SourceModifiedAtInventory);
                        bool direct = row.Size == work.Size && sourceFingerprint.Head == targetFingerprint.Head && sourceFingerprint.Tail == targetFingerprint.Tail;
                        bool mayWrap = row.Task.Mode == WorkMode.Archive && Path.GetExtension(path).Equals(".7z", StringComparison.OrdinalIgnoreCase);
                        if (!direct && !mayWrap)
                        {
                            outcome = row.Task.Mode == WorkMode.Copy ? "mismatch" : "unconfirmed";
                            detail = "Прямое совпадение не подтверждено; размеры или края различаются.";
                        }
                        else
                        {
                            Stage("SHA-256 source");
                            SourceHashObservation? prior = null;
                            if (settings.ScanResumeChecks && sourceHistory.TryGetValue(SharedSourceHashes.Canonical(src), out var historical) &&
                                historical.Fingerprint == sourceFingerprint && historical.Fresh(settings.ScanRecheckDays, DateTimeOffset.UtcNow)) prior = historical;
                            var (observed, origin) = SharedSourceHashes.Get(src, sourceFingerprint, token,
                                () => Stage("Ожидает SHA-256 общего source"), () =>
                                {
                                    Stage("SHA-256 source");
                                    journal?.Write("SourceHashReadStarted", new { sourcePath = src });
                                    var hash = FullFileHash.Sha256(src, token, expectedSize: row.Size, bytesRead: n => Read(n));
                                    if (DeepFingerprint.Capture(src, row.Size, settings.TailCheckBytes, token) != sourceFingerprint)
                                        throw new IOException("Source изменился во время вычисления SHA-256.");
                                    var value = new SourceHashObservation(sourceFingerprint, Convert.ToHexString(hash), DateTimeOffset.UtcNow);
                                    journal?.Write("SourceHashObserved", new { sourcePath = src, observation = value });
                                    return value;
                                }, prior, settings.ScanRecheckDays);
                            sourceHashOrigin = origin;
                            bool reused = origin != "read";
                            if (DeepFingerprint.Capture(src, row.Size, settings.TailCheckBytes, token) != sourceFingerprint)
                                throw new IOException("Source изменился после получения SHA-256.");
                            sourceCheckedAt = observed.CheckedAt;
                            sourceDigest = observed.Sha256;
                            var sourceHash = Convert.FromHexString(sourceDigest);
                            if (reused)
                            {
                                // No imaginary bytes in throughput counters. Rebase the remaining estimate.
                                long saved = Math.Min(row.Size, work.Budget - 1);
                                planned -= saved; work = work with { Budget = work.Budget - saved };
                                fraction = 0;
                                Stage(sourceHashOrigin == "history" ? "SHA-256 source из истории" : "SHA-256 source из кэша сеанса");
                            }
                            long offset = currentRead;
                            bool matched = false;
                            if (direct)
                            {
                                representation = "direct";
                                Stage("SHA-256 destination");
                                var targetHash = FullFileHash.Sha256(path, token, expectedSize: work.Size, bytesRead: n => Read(n, offset));
                                targetDigest = Convert.ToHexString(targetHash);
                                matched = CryptographicOperations.FixedTimeEquals(sourceHash, targetHash);
                            }
                            if (!matched && mayWrap && library is not null && reference is null)
                            {
                                representation = "wrapped"; estimated = true;
                                var lease = ArchiveEngine.Acquire(library, token, () => Stage("Ожидает 7z.dll"));
                                try
                                {
                                    Stage("SHA-256 вложенного файла 7z");
                                    offset = currentRead;
                                    var inner = ArchiveEngine.HashWrappedFile(path, password, row.Source.File.Name, row.Size, token,
                                        n => Read(n, offset), () => { inputClosed = true; inputClosedAt = DateTimeOffset.Now; }, () => cancellationObservedAt = DateTimeOffset.Now);
                                    targetDigest = Convert.ToHexString(inner);
                                    matched = CryptographicOperations.FixedTimeEquals(sourceHash, inner);
                                }
                                finally { lease.Dispose(); libraryLeaseReleased = true; leaseReleasedAt = DateTimeOffset.Now; }
                            }
                            if (!matched)
                            {
                                outcome = sourceHashOrigin == "history" ? "unconfirmed" : row.Task.Mode == WorkMode.Copy || representation == "wrapped" || reference is not null ? "mismatch" : "unconfirmed";
                                detail = sourceHashOrigin == "history" ? "Не совпадает с историческим SHA-256 source; требуется принудительное чтение source для определения причины." : "Полное совпадение содержимого не подтверждено.";
                            }
                            else if (reference is not null && (!string.Equals(reference.Sha256, targetDigest, StringComparison.OrdinalIgnoreCase) || reference.Size != row.Size))
                            { ReportReferenceMismatch(row, snapshot, path, "SHA-256 не совпадает с историческим эталоном."); outcome = "mismatch"; detail = "SHA-256 не по эталону."; }
                            else
                            {
                                if (reference is not null) row.FullReferenceMatchedAtScan = true;
                                detail = representation == "wrapped" ? "SHA-256 вложенного исходного файла совпал; политика шифрования отдельно не подтверждена." : "Полные SHA-256 файлов совпали.";
                            }
                        }
                    }
                    if (outcome == "unconfirmed" && sourceHashOrigin == "history")
                        snapshot.Diagnostics.Add(new Diagnostic { Scope = "Исторический SHA-256", Importance = Importance.Warning,
                            Detail = $"{row.Task.DisplayId}: {path}: {detail}" });
                    if (outcome == "mismatch")
                    {
                        if (!row.IsDestinationRecord && string.Equals(path, row.DisplayDestinationPath, StringComparison.OrdinalIgnoreCase))
                        { row.Kind = RowKind.ExistingConflict; row.Include = false; row.FullScanMismatch = true; }
                        snapshot.Diagnostics.Add(new Diagnostic { Scope = "Полный SHA-256", Importance = Importance.Error, Detail = $"{row.Task.DisplayId}: {path}: {detail}" });
                    }
                    row.HashScanResult = outcome == "passed" ? "совпадает" : outcome == "mismatch" ? "НЕ совпадает" : "не подтверждён";
                }
                // Fingerprints must describe the same file versions before and after the full check.
                if (outcome == "passed" && work.Kind != CheckKind.Structure && targetFingerprint is not null)
                {
                    token.ThrowIfCancellationRequested();
                    if (DeepFingerprint.Capture(path, work.Size, settings.TailCheckBytes, token) != targetFingerprint ||
                        (sourceFingerprint is not null && DeepFingerprint.Capture(row.Source.File.FullName, row.Size, settings.TailCheckBytes, token) != sourceFingerprint))
                        throw new IOException("Файл изменился во время проверки.");
                    if (sourceHashOrigin == "history") detail += " Source не перечитывался: эталон от " + sourceCheckedAt?.LocalDateTime.ToString("dd.MM.yyyy HH:mm") + ".";
                    else if (sourceHashOrigin == "session") detail += " SHA-256 source получен в общем сеансе проверки.";
                    evidence = new DeepCheckEvidence(targetFingerprint, sourceFingerprint, representation, sourceDigest, targetDigest, DateTimeOffset.UtcNow, sourceCheckedAt);
                    if (work.Kind == CheckKind.Hash && !row.IsDestinationRecord)
                    {
                        MarkConfirmed(row, path, representation, earlier: sourceHashOrigin == "history");
                        if (sourceHashOrigin == "history") row.HashScanResult = "по эталону source";
                    }
                }
            }
            catch (Exception ex) when (token.IsCancellationRequested && ex is not OutOfMemoryException)
            {
                if (work.Kind == CheckKind.Hash) row.HashScanResult = "прерван";
                else row.ArchiveScanResult = "прерван";
                row.Explanation += " | Дополнительная проверка прервана пользователем; это не доказывает повреждение.";
                // The native extractor, stream and FIFO lease have unwound before this catch.
                journal?.Write("ScanCheckStopped", new { ini = profile, scanId, task = row.Task.DisplayId, targetPath = path, sourcePath = SourcePath(row),
                    check = kind, durationMilliseconds = phase.ElapsedMilliseconds, bytesRead = currentRead,
                    lastRead, cancellationObservedAt, inputClosed, inputClosedAt, libraryLeaseReleased, leaseReleasedAt });
                stage = "Проверка прервана; рабочий поток вернул управление";
                Publish(true, true);
                throw new OperationCanceledException("Дополнительная проверка остановлена.", ex, token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ex is not OutOfMemoryException)
            {
                outcome = "unconfirmed";
                detail = work.Kind == CheckKind.Archive ? "Тест не подтверждён: возможны ошибка данных, пароль или доступ (" + ex.GetType().Name + ")." : ex.Message;
                if (work.Kind == CheckKind.Hash) row.HashScanResult = "не подтверждён";
                else { row.ArchiveScanResult = "не подтверждён"; row.ArchiveTestPassedAtScan = false; }
                if (work.Kind == CheckKind.Hash) row.FullReferenceMatchedAtScan = false;
                evidence = null;
                snapshot.Diagnostics.Add(new Diagnostic { Scope = stage, Importance = Importance.Warning,
                    Detail = $"{row.Task.DisplayId}: {path}: {detail}" });
            }
            row.Explanation += " | " + path + ": " + detail;
            if (work.Kind == CheckKind.Hash && !string.Equals(path, row.DisplayDestinationPath, StringComparison.OrdinalIgnoreCase))
                row.HashScanResult += " — " + Path.GetFileName(path);
            if (work.Kind == CheckKind.Hash && row.DeepConfirmedPath is not null && outcome != "passed")
                row.HashScanResult += "; копия подтверждена: " + Path.GetFileName(row.DeepConfirmedPath);
            // Durable observation, distinct from a creation event. Only verified content evidence may establish a read-only reference.
            journal?.Write("ScanCheckCompleted", new { ini = profile, scanId, task = row.Task.DisplayId,
                sourcePath = row.IsDestinationRecord ? null : row.Source.File.FullName, targetPath = path,
                check = kind, outcome, detail, size = work.Size, targetModifiedUtc,
                durationMilliseconds = phase.ElapsedMilliseconds, bytesRead = currentRead,
                inputClosed, inputClosedAt, libraryLeaseReleased, leaseReleasedAt, sourceFullSha256 = sourceDigest, targetFullSha256 = targetDigest, sourceHashOrigin, sourceCheckedAt, evidence });
            done++; if (outcome == "passed") passed++; else failed++;
            taskDone[task] = taskDone.GetValueOrDefault(task) + 1;
            if (index + 1 == plan.Count || plan[index+1].Row.Task.Number != task || !string.Equals(plan[index+1].Path, path, StringComparison.OrdinalIgnoreCase)) filesDone++;
            processed += work.Budget; readTotal += currentRead; finished = true;
            Publish(true, true);
        }
    }

    private static void MarkConfirmed(ScanRow row, string path, string representation, bool earlier = false)
    {
        // Never erase a proven conflict on the planned/primary path merely because another copy is good.
        if (row.DeepConfirmedPath is null || string.Equals(path, row.DisplayDestinationPath, StringComparison.OrdinalIgnoreCase))
        { row.DeepConfirmedPath = path; row.DeepRepresentation = representation; row.DeepConfirmedEarlier = earlier; }
        row.Include = false;
        if (!earlier && representation == "direct" && string.Equals(path, row.DisplayDestinationPath, StringComparison.OrdinalIgnoreCase))
            row.FullCopyMatchedAtScan = true;
        row.Explanation += " | Содержимое подтверждено: " + path + "; соответствие политике шифрования не утверждается.";
    }

    private static void ReportReferenceMismatch(ScanRow row, ScanSnapshot snapshot, string path, string reason)
    {
        row.FullReferenceMismatchAtScan = true; row.Include = false;
        row.Explanation += " | " + reason + " Файл не изменён.";
        snapshot.Diagnostics.Add(new Diagnostic { Scope = "Эталон SHA-256", Importance = Importance.Error,
            Detail = $"{row.Task.DisplayId}: {path}: {reason}" });
    }
}
