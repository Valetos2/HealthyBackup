using System.Diagnostics;
using System.Runtime.InteropServices;

namespace BackupArchiver;

internal enum CopyOutcome { Success, Skipped, Conflict, Failed, Interrupted, NotStarted }

internal sealed record CopyFileResult(int Index, CopyOutcome Outcome, string Status, string Detail, bool CreatedDestination, bool ProvenIncomplete = false, Journal.InterruptedTargetSnapshot? InterruptedFingerprint = null);
internal enum BackupPhase { Write, Finalize, Verify, FinalCheck, WaitLibrary }
internal enum VerificationKind { None, Archive, SourceSha256, DestinationSha256 }

internal sealed record CopyProgress(int CompletedFiles, int TotalFiles, long CompletedBytes, long TotalBytes,
    long CurrentBytes, long CurrentTotalBytes, string CurrentPath,
    double SpeedKiBPerSecond, double AverageKiBPerSecond,
    TimeSpan? RemainingCurrent, TimeSpan? RemainingTotal, CopyFileResult? Result, int ActiveIndex = -1,
    BackupPhase Phase = BackupPhase.Write, int VerificationPercent = -1,
    VerificationKind Verification = VerificationKind.None, double ExpectedVerificationSeconds = 0,
    long VerificationStartTimestamp = 0, double VerificationElapsedSeconds = 0);
internal sealed record CopySummary(int Completed, int Succeeded, int Skipped, int Conflicts,
    int Failed, bool Cancelled, bool AnyTargetsCreated,
    bool StoppedAfterCurrent = false, int NotStarted = 0);

/// <summary>
/// Real streaming backup for Mode=copy or Mode=archive. Files use FileMode.CreateNew,
/// never overwritten, renamed, deleted, or resumed. Failed/aborted output stays put.
/// Journal writes are fail-closed: a journal error aborts the whole operation.
/// </summary>
internal static class CopyEngine
{
    private const long MinimumReserve = 512L * 1024 * 1024;

    public static CopySummary Run(IReadOnlyList<ScanRow> queue, GeneralOptions options,
        Journal journal, string iniPath, CancellationToken ct, IProgress<CopyProgress>? progress,
        SevenZipCandidate? sevenZip = null, string? sessionPassword = null, bool optionalEncryption = false,
        BackupStopController? stopControl = null)
    {
        if (queue.Any(r => !r.Include || !r.CanInclude || r.IsDestinationRecord))
            throw new InvalidOperationException("В очередь реального копирования попал недопустимый файл.");

        var targetPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sourcePaths = new HashSet<string>(queue.Select(r => Path.GetFullPath(r.Source.File.FullName)),
            StringComparer.OrdinalIgnoreCase);
        foreach (var row in queue)
        {
            string target = Path.GetFullPath(row.TargetPath);
            if (!targetPaths.Add(target))
                throw new IOException("Несколько заданий создают одно и то же имя: " + target);
            if (sourcePaths.Contains(target))
                throw new IOException("Путь назначения совпадает с исходным файлом: " + target);
            if (!Path.GetFullPath(Path.GetDirectoryName(target) ?? "").TrimEnd('\\').Equals(
                Path.GetFullPath(row.Task.Destination).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                throw new IOException("Целевой файл должен находиться непосредственно в Destination: " + target);
        }

        long totalBytes = queue.Sum(r => r.Size);
        var totalByRoot = queue.GroupBy(r => Path.GetPathRoot(r.Task.Destination) ?? r.Task.Destination,
            StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Sum(r => r.Size),
            StringComparer.OrdinalIgnoreCase);
        journal.Write("CopyBatchStarted", new { ini = iniPath, files = queue.Count, bytes = totalBytes,
            policy = "create-new-never-delete-never-overwrite", mode = "copy-and-archive" });
        // Bad destination volumes do not block healthy, independent volumes.
        var rootErrors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rootGroup in totalByRoot)
        {
            // The whole preflight is outside the execution try/catch. Do not
            // throw here on a user stop: the loop below records a clean batch stop.
            if (ct.IsCancellationRequested || stopControl?.CommitIfRequested() == true) break;
            string? error = null;
            if (!Directory.Exists(rootGroup.Key))
                error = "Недоступен корень destination: " + rootGroup.Key;
            else if (!TryFreeBytes(rootGroup.Key, out long available))
                error = "Не удаётся определить свободное место: " + rootGroup.Key;
            else
            {
                long reserve = Math.Max(MinimumReserve, rootGroup.Value / 20);
                if (available < rootGroup.Value || available - rootGroup.Value < reserve)
                    error = $"Недостаточно места в {rootGroup.Key}: нужно {ScanEngine.FormatSize(rootGroup.Value)} " +
                        $"и резерв {ScanEngine.FormatSize(reserve)}, свободно {ScanEngine.FormatSize(available)}.";
            }
            if (error is not null)
            {
                rootErrors[rootGroup.Key] = error;
                journal.Write("CopyDestinationBlocked", new { ini = iniPath, root = rootGroup.Key,
                    expectedBytes = rootGroup.Value, error });
            }
        }
        int completed = 0, succeeded = 0, skipped = 0, conflicts = 0, failed = 0;
        int notStarted = 0;
        bool stoppedAfterCurrent = false;
        long doneBytes = 0; // source size of finished/skipped queue items
        long writtenBytes = 0; // actual bytes written: used only to calculate average speed
        bool anyCreated = false, cancelled = false;
        var totalClock = Stopwatch.StartNew();
        var successful = new List<(int Index, ScanRow Row)>();
        var createdDigests = new Dictionary<int, (EdgeDigest Source, EdgeDigest Destination)>();
        try
        {
            var timing = options.VerifyNewArchive && queue.Any(r => r.Task.Mode == WorkMode.Archive)
                ? journal.ReadVerificationTiming(iniPath, ct) : new VerificationTimingHistory();
            for (int i = 0; i < queue.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var item = queue[i];
                string src = item.Source.File.FullName;
                string dest = item.TargetPath;
                // No next file may start until the UI has handled pending input
                // and displayed the new current file. This is before all writes.
                var next = new CopyProgress(completed, queue.Count, doneBytes, totalBytes, 0,
                    item.Size, src, 0, 0, null, null, null, i);
                if (stopControl is not null)
                {
                    bool granted = stopControl.TryBeginNextStage(next, ct, progress);
                    ct.ThrowIfCancellationRequested();
                    if (!granted) { stoppedAfterCurrent = true; break; }
                }
                else progress?.Report(next);
                bool created = false;
                string failurePhase = "preflight";
                long copiedBytes = 0;
                long lastProgressTicks = 0;
                var fileClock = Stopwatch.StartNew();
                string root = Path.GetPathRoot(item.Task.Destination) ?? item.Task.Destination;
                if (rootErrors.TryGetValue(root, out string? rootError))
                {
                    skipped++;
                    completed++;
                    doneBytes += item.Size;
                    journal.Write("CopyFileSkipped", new { ini = iniPath, task = item.Task.DisplayId,
                        sourcePath = src, targetPath = dest, error = rootError });
                    ReportProgress(progress, completed, queue.Count, doneBytes, writtenBytes, totalBytes, 0, 0,
                        src, fileClock.Elapsed, totalClock.Elapsed,
                        new CopyFileResult(i, CopyOutcome.Skipped, "Ресурс недоступен", rootError, false));
                    continue;
                }
                journal.Write(item.Task.Mode == WorkMode.Copy ? "CopyFileStarted" : "ArchiveFileStarted", new { ini = iniPath, task = item.Task.DisplayId,
                    sourcePath = src, targetPath = dest, expectedBytes = item.Size });
                CopyFileResult result;
                try
                {
                    if (File.Exists(dest) || Directory.Exists(dest))
                        throw new IOException("Конечное имя уже существует; перезапись запрещена.");
                    if (!Directory.Exists(item.Task.Destination))
                        throw new IOException("Папка назначения недоступна.");
                    var metadata = new FileInfo(src);
                    metadata.Refresh();
                    if (!metadata.Exists || metadata.Length == 0 || metadata.Length != item.Size ||
                        metadata.LastWriteTimeUtc != item.SourceModifiedAtInventory)
                        throw new IOException("Исходный файл отсутствует или изменился после сканирования.");
                    if ((DateTime.UtcNow - metadata.LastWriteTimeUtc).TotalMinutes < options.MinFileAgeMinutes)
                        throw new IOException("Исходный файл ещё слишком новый или формируется.");
                    ct.ThrowIfCancellationRequested();

                    if (item.Task.Mode == WorkMode.Copy)
                    {
                    byte[] sourceHash;
                    DateTimeOffset sourceHashReadAt;
                    // FileShare.Read denies write handles while this stream is open, including on
                    // Windows SMB servers honoring share modes. Metadata checked once more below.
                    using (var input = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.Read,
                        bufferSize: 1024 * 1024, options: FileOptions.SequentialScan))
                    {
                        if (input.Length != item.Size)
                            throw new IOException("Размер исходного файла изменился при открытии.");
                        if (!TryFreeBytes(item.Task.Destination, out long free))
                            throw new IOException("Недоступны сведения о свободном месте перед копированием.");
                        long reserve = Math.Max(MinimumReserve,
                            totalByRoot.GetValueOrDefault(Path.GetPathRoot(item.Task.Destination) ?? item.Task.Destination) / 20);
                        if (free < item.Size || free - item.Size < reserve)
                            throw new IOException("На целевом ресурсе недостаточно места с учётом резерва.");
                        ct.ThrowIfCancellationRequested();
                        // This CREATE_NEW is the actual no-overwrite guarantee, not File.Exists.
                        failurePhase = "copy-write";
                        using (var output = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                            bufferSize: 1024 * 1024, options: FileOptions.SequentialScan))
                        {
                            created = anyCreated = true;
                            journal.Write("CopyTargetCreated", new { ini = iniPath, task = item.Task.DisplayId,
                                sourcePath = src, targetPath = dest });
                            byte[] buffer = new byte[checked(options.CopyBufferMiB * 1024 * 1024)];
                            sourceHash = FullFileHash.CopyAndSha256(input, output, buffer, ct, n =>
                            {
                                copiedBytes += n;
                                long elapsed = fileClock.ElapsedTicks;
                                if (elapsed - lastProgressTicks >= Stopwatch.Frequency / 4)
                                {
                                    lastProgressTicks = elapsed;
                                    ReportProgress(progress, completed, queue.Count, doneBytes, writtenBytes,
                                        totalBytes, copiedBytes, item.Size, src, fileClock.Elapsed, totalClock.Elapsed, null);
                                }
                            });
                            output.Flush(flushToDisk: true);
                        }
                        if (copiedBytes != item.Size)
                            throw new IOException($"Прочитано {copiedBytes} байт вместо ожидаемых {item.Size}.");
                        input.RefreshMetadataCheck(src, item.SourceModifiedAtInventory, item.Size);
                        sourceHashReadAt = DateTimeOffset.UtcNow;
                    }
                    failurePhase = "copy-verify";
                    ct.ThrowIfCancellationRequested();
                    // Metadata is best effort. Preserve LastWriteTime as expected by backup workflows.
                    File.SetLastWriteTimeUtc(dest, item.SourceModifiedAtInventory);
                    // The validation is deliberately fast: matching size + first/last 10 KiB SHA-256.
                    var (srcDigest, dstDigest) = FileStamp.ReadEdges(src, dest, item.Size, item.Size,
                        options.TailCheckBytes, ct, item.SourceModifiedAtInventory);
                    if (srcDigest.Size != item.Size || dstDigest.Size != item.Size ||
                        srcDigest.HeadSha256 != dstDigest.HeadSha256 || srcDigest.TailSha256 != dstDigest.TailSha256)
                        throw new IOException("Размер или контрольные суммы первых/последних блоков не совпадают.");
                    if (options.FullCopySha256)
                    {
                        failurePhase = "copy-full-sha256";
                        void ReportHash(VerificationKind kind, int percent)
                        {
                            progress?.Report(new CopyProgress(completed, queue.Count, doneBytes,
                                totalBytes, item.Size, item.Size,
                                kind == VerificationKind.SourceSha256 ? src : dest, 0, 0,
                                null, null, null, i, BackupPhase.Verify, percent, kind));
                        }
                        var sourceStamp = FileStamp.Capture(src, item.Size, item.SourceModifiedAtInventory);
                        var targetStamp = FileStamp.Capture(dest, item.Size);
                        // Source was hashed in the write loop; only read destination again.
                        ReportHash(VerificationKind.DestinationSha256, 0);
                        var targetReporter = ThrottleVerificationProgress(percent => ReportHash(VerificationKind.DestinationSha256, percent));
                        var destinationHash = FullFileHash.Sha256(dest, ct, targetReporter, item.Size);
                        sourceStamp.Check(src); targetStamp.Check(dest);
                        if (!System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(sourceHash, destinationHash))
                            throw new IOException("Полные SHA-256 исходника и скопированного файла различаются.");
                    }
                    ct.ThrowIfCancellationRequested();
                    journal.Write("FileVerified", new {
                        ini = iniPath, task = item.Task.DisplayId,
                        sourcePath = src, targetPath = dest, sourceSize = srcDigest.Size,
                        targetSize = dstDigest.Size, hashBlockBytes = options.TailCheckBytes,
                        sourceHeadSha256 = srcDigest.HeadSha256, sourceTailSha256 = srcDigest.TailSha256,
                        targetHeadSha256 = dstDigest.HeadSha256, targetTailSha256 = dstDigest.TailSha256
                    });
                    var sourceObservation = new SourceHashObservation(new DeepFingerprint(item.Size, item.SourceModifiedAtInventory,
                        options.TailCheckBytes, srcDigest.HeadSha256, srcDigest.TailSha256), Convert.ToHexString(sourceHash), sourceHashReadAt);
                    journal.Write("SourceHashObserved", new { sourcePath = src, observation = sourceObservation });
                    journal.Write("CopyFileCompleted", new { ini = iniPath, task = item.Task.DisplayId,
                        sourcePath = src, targetPath = dest, bytes = copiedBytes,
                        verified = options.FullCopySha256 ? "full-sha256-and-edge" : "edge-sha256",
                        sourceFullSha256 = Convert.ToHexString(sourceHash),
                        targetFullSha256Verified = options.FullCopySha256 });
                    succeeded++;
                    successful.Add((i, item));
                    createdDigests[i] = (srcDigest, dstDigest);
                    result = new CopyFileResult(i, CopyOutcome.Success,
                        options.FullCopySha256 ? "SHA-256 совпал" : "Скопирован (?)",
                        options.FullCopySha256
                            ? "Полные SHA-256 исходного и целевого файлов совпали."
                            : "Размер и первые/последние блоки совпадают; середина destination не проверялась. Эталон SHA-256 исходника сохранён.", true);
                    }
                    else
                    {
                        if (sevenZip is null)
                            throw new IOException("7z.dll не найдена: архивирование запрещено.");
                        string? passwordForThisFile = NameLogic.ShouldEncrypt(item.Task, optionalEncryption)
                            ? sessionPassword : null;
                        if (NameLogic.ShouldEncrypt(item.Task, optionalEncryption) &&
                            string.IsNullOrEmpty(passwordForThisFile))
                            throw new IOException("Для архива требуется пароль, но он не был передан.");
                        double archiveWriteSeconds = 0;
                        double? archiveVerifySeconds = null;
                        string timingKey = VerificationTimingHistory.Key(item.Task.DisplayId, src, dest,
                            !string.IsNullOrEmpty(passwordForThisFile));
                        foreach (string alternative in NameLogic.AlternativeNames(item.Source.File, item.Task))
                        {
                            string altPath = Path.Combine(item.Task.Destination, alternative);
                            if (!altPath.Equals(dest, StringComparison.OrdinalIgnoreCase) && File.Exists(altPath))
                                throw new IOException("Обнаружена альтернативная форма архива: " + altPath);
                        }
                        void Waiting() => progress?.Report(new CopyProgress(completed, queue.Count,
                            doneBytes, totalBytes, 0, item.Size, src,
                            0, 0, null, null, null, i, BackupPhase.WaitLibrary));
                        using var libraryLease = ArchiveEngine.Acquire(sevenZip, ct, Waiting);
                        using (var input = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.Read,
                            bufferSize: 1024 * 1024, options: FileOptions.SequentialScan))
                        {
                            if (input.Length != item.Size || File.GetLastWriteTimeUtc(src) != item.SourceModifiedAtInventory)
                                throw new IOException("Исходник изменился при ожидании библиотеки/открытии.");
                            if (!TryFreeBytes(item.Task.Destination, out long free))
                                throw new IOException("Нельзя определить свободное место перед архивированием.");
                            long reserve = Math.Max(MinimumReserve,
                                totalByRoot.GetValueOrDefault(root) / 20);
                            if (free < item.Size + reserve)
                                throw new IOException("Недостаточно места для архивирования и резерва.");
                            // A different process may have created an alternate while we waited.
                            foreach (string alternative in NameLogic.AlternativeNames(item.Source.File, item.Task))
                            {
                                string altPath = Path.Combine(item.Task.Destination, alternative);
                                if (!altPath.Equals(dest, StringComparison.OrdinalIgnoreCase) && File.Exists(altPath))
                                    throw new IOException("Обнаружена альтернативная форма архива: " + altPath);
                            }
                            ct.ThrowIfCancellationRequested();
                            fileClock.Restart();
                            failurePhase = "archive-write";
                            var archiveWriteClock = new Stopwatch();
                            using (var output = new FileStream(dest, FileMode.CreateNew, FileAccess.ReadWrite,
                                FileShare.None, bufferSize: 1024 * 1024, options: FileOptions.SequentialScan))
                            {
                                created = anyCreated = true;
                                journal.Write("ArchiveTargetCreated", new { ini = iniPath, task = item.Task.DisplayId,
                                    sourcePath = src, targetPath = dest });
                                bool finalizingReported = false;
                                archiveWriteClock.Start();
                                copiedBytes = ArchiveEngine.Create(input, output, item, sevenZip, passwordForThisFile,
                                    ct, readBytes =>
                                    {
                                        if (!finalizingReported && readBytes >= item.Size)
                                        {
                                            finalizingReported = true;
                                            progress?.Report(new CopyProgress(completed, queue.Count, doneBytes,
                                                totalBytes, item.Size, item.Size, src, 0, 0, null, null,
                                                null, i, BackupPhase.Finalize));
                                        }
                                        long elapsed = fileClock.ElapsedTicks;
                                        if (!finalizingReported && elapsed - lastProgressTicks >= Stopwatch.Frequency / 4)
                                        {
                                            lastProgressTicks = elapsed;
                                            ReportProgress(progress, completed, queue.Count, doneBytes, writtenBytes,
                                                totalBytes, readBytes, item.Size, src, fileClock.Elapsed,
                                                totalClock.Elapsed, null);
                                        }
                                    });
                            }
                            archiveWriteSeconds = archiveWriteClock.Elapsed.TotalSeconds;
                            input.RefreshMetadataCheck(src, item.SourceModifiedAtInventory, item.Size);
                        }
                        failurePhase = "archive-verify";
                        ct.ThrowIfCancellationRequested();
                        // Compare each file to its own expected size, never source size to compressed size.
                        var archiveSourceStamp = FileStamp.Capture(src, item.Size, item.SourceModifiedAtInventory);
                        if (copiedBytes <= 0) throw new IOException("Новый архив пуст.");
                        var archiveTargetStamp = FileStamp.Capture(dest, copiedBytes);
                        if (options.VerifyNewArchive)
                        {
                            failurePhase = "archive-verify";
                            archiveSourceStamp.Check(src); archiveTargetStamp.Check(dest);
                            double expected = archiveWriteSeconds * timing.Ratio(timingKey);
                            long verifyStarted = Stopwatch.GetTimestamp();
                            void ReportArchive(int percent) => progress?.Report(new CopyProgress(completed, queue.Count,
                                doneBytes, totalBytes, item.Size, item.Size, dest, 0, 0, null, null, null, i,
                                BackupPhase.Verify, percent, VerificationKind.Archive, expected, verifyStarted,
                                Stopwatch.GetElapsedTime(verifyStarted).TotalSeconds));
                            ReportArchive(-1);
                            try
                            {
                                ArchiveEngine.Verify(dest, passwordForThisFile, item.Source.File.Name, item.Size, ct,
                                    ThrottleVerificationProgress(ReportArchive));
                                archiveVerifySeconds = Stopwatch.GetElapsedTime(verifyStarted).TotalSeconds;
                            }
                            catch (Exception ex) when (ct.IsCancellationRequested && ex is not OutOfMemoryException)
                            { throw new OperationCanceledException("Проверка 7z прервана.", ex, ct); }
                        }
                        libraryLease.Dispose(); // give the next FIFO request a turn before ordinary edge I/O
                        archiveSourceStamp.Check(src); archiveTargetStamp.Check(dest);
                        var (srcDigest, dstDigest) = FileStamp.ReadEdges(src, dest, item.Size, copiedBytes,
                            options.TailCheckBytes, ct, item.SourceModifiedAtInventory);
                        archiveSourceStamp.Check(src); archiveTargetStamp.Check(dest);
                        if (srcDigest.Size != item.Size || dstDigest.Size != copiedBytes || copiedBytes <= 0)
                            throw new IOException("Некорректный размер исходника или нового архива.");
                        journal.Write("FileVerified", new {
                            ini = iniPath, task = item.Task.DisplayId,
                            sourcePath = src, targetPath = dest, sourceSize = srcDigest.Size,
                            targetSize = dstDigest.Size, hashBlockBytes = options.TailCheckBytes,
                            sourceHeadSha256 = srcDigest.HeadSha256, sourceTailSha256 = srcDigest.TailSha256,
                            targetHeadSha256 = dstDigest.HeadSha256, targetTailSha256 = dstDigest.TailSha256
                        });
                        journal.Write("ArchiveFileCompleted", new { ini = iniPath, task = item.Task.DisplayId,
                            sourcePath = src, targetPath = dest, archiveBytes = copiedBytes, verified = options.VerifyNewArchive ? "7z-test-and-edge-sha256" : "edge-sha256-no-7z-test",
                            encrypted = !string.IsNullOrEmpty(passwordForThisFile), archiveWriteSeconds, archiveVerifySeconds });
                        if (archiveVerifySeconds is double verifiedSeconds)
                            timing.Observe(timingKey, archiveWriteSeconds, verifiedSeconds);
                        createdDigests[i] = (srcDigest, dstDigest);
                        succeeded++;
                        successful.Add((i, item));
                        result = new CopyFileResult(i, CopyOutcome.Success,
                            options.VerifyNewArchive ? "Архив проверен" : "Архив создан (без теста)",
                            options.VerifyNewArchive
                                ? "7-Zip проверила распаковку, размеры и контрольные блоки."
                                : "Запись завершена, размеры и контрольные блоки зафиксированы. Полная распаковка НЕ проверялась.", true);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // A cancelled file is NOT a successful copy. Record what was
                    // actually left on disk, after the output FileStream was closed.
                    // This is a separate, durable error distinct from a normal
                    // source/destination format mismatch.
                    var fingerprint = created
                        ? Journal.CaptureInterruptedTarget(dest, options.TailCheckBytes)
                        : null;
                    var diagnosis = InterruptedFileDiagnosis.Check(item, src, dest, created, failurePhase,
                        fingerprint, options.TailCheckBytes);
                    if (created) failed++;
                    else notStarted++;
                    completed++;
                    doneBytes += item.Size;
                    writtenBytes += copiedBytes;
                    journal.Write(created
                        ? item.Task.Mode == WorkMode.Copy ? "CopyFileInterrupted" : "ArchiveFileInterrupted"
                        : "BackupFileCancelledBeforeCreation", new
                    {
                        ini = iniPath, task = item.Task.DisplayId,
                        sourcePath = src, targetPath = dest, created,
                        operation = item.Task.Mode == WorkMode.Copy ? "copy" : "archive",
                        expectedBytes = item.Size, bytesWritten = copiedBytes,
                        targetSize = fingerprint?.Size,
                        targetModifiedUtc = fingerprint?.ModifiedUtc,
                        targetHeadSha256 = fingerprint?.HeadSha256,
                        targetTailSha256 = fingerprint?.TailSha256,
                        hashBlockBytes = fingerprint?.HashBlockBytes,
                        reason = "user-immediate-stop", phase = failurePhase,
                        provenIncomplete = diagnosis.ProvenIncomplete, diagnosis = diagnosis.Detail,
                        warning = "target-left-untouched-no-retry"
                    });
                    ReportProgress(progress, completed, queue.Count, doneBytes, writtenBytes, totalBytes,
                        copiedBytes, item.Size, src, fileClock.Elapsed, totalClock.Elapsed,
                        new CopyFileResult(i, created ? CopyOutcome.Interrupted : CopyOutcome.NotStarted,
                            diagnosis.Status, diagnosis.Detail, created, diagnosis.ProvenIncomplete, fingerprint));
                    throw;
                }
                catch (IOException ex)
                {
                    if (created)
                    {
                        failed++;
                        if (IsConfirmedResourceFailure(ex))
                            rootErrors[root] = "Windows сообщила о потере доступа к destination: " + ex.Message;
                    }
                    else conflicts++;
                    journal.Write(created ? "BackupFileFailed" : "BackupFileSkipped", new {
                        ini = iniPath, task = item.Task.DisplayId, sourcePath = src, targetPath = dest,
                        created, bytesWritten = copiedBytes, error = ex.Message,
                        phase = failurePhase,
                        errorCategory = ex is IOException io && IsConfirmedResourceFailure(io) ? "destination-io" :
                            item.Task.Mode == WorkMode.Archive ? "archive-or-verification" : "file-io" });
                    result = new CopyFileResult(i, created ? CopyOutcome.Failed : CopyOutcome.Conflict,
                        created ? failurePhase.StartsWith("archive", StringComparison.Ordinal) ?
                            "Ошибка архива" : "Ошибка после создания" : "Пропущен", ex.Message, created);
                }
                catch (UnauthorizedAccessException ex)
                {
                    if (created)
                    {
                        failed++;
                        // This may also be a source permission failure after the
                        // target was created. Quarantine the root only if its
                        // destination directory is demonstrably unreachable.
                        if (!Directory.Exists(item.Task.Destination))
                            rootErrors[root] = "Destination теперь недоступен: " + ex.Message;
                    }
                    else skipped++;
                    journal.Write(created ? "BackupFileFailed" : "BackupFileSkipped", new {
                        ini = iniPath, task = item.Task.DisplayId, sourcePath = src, targetPath = dest,
                        created, bytesWritten = copiedBytes, error = ex.Message,
                        phase = failurePhase,
                        errorCategory = "access-denied" });
                    result = new CopyFileResult(i, created ? CopyOutcome.Failed : CopyOutcome.Skipped,
                        "Нет доступа", ex.Message, created);
                }
                catch (Exception ex) when (item.Task.Mode == WorkMode.Archive &&
                    ex is not OutOfMemoryException && ex is not OperationCanceledException)
                {
                    if (created)
                    {
                        failed++;
                        // A codec/crypto error does not imply the entire SMB resource is offline.
                        // Preserve the failed output and continue independent files. 
                    }
                    else skipped++;
                    journal.Write(created ? "ArchiveFileFailed" : "ArchiveFileSkipped", new {
                        ini = iniPath, task = item.Task.DisplayId, sourcePath = src, targetPath = dest,
                        created, bytesWritten = copiedBytes, error = ex.Message,
                        phase = failurePhase,
                        errorCategory = ex is IOException io && IsConfirmedResourceFailure(io) ? "destination-io" :
                            item.Task.Mode == WorkMode.Archive ? "archive-or-verification" : "file-io" });
                    result = new CopyFileResult(i, created ? CopyOutcome.Failed : CopyOutcome.Skipped,
                        created ? "Ошибка архива" : "Не архивирован", ex.Message, created);
                }
                completed++;
                doneBytes += item.Size;
                writtenBytes += copiedBytes;
                ReportProgress(progress, completed, queue.Count, doneBytes, writtenBytes, totalBytes, 0, 0,
                    src, fileClock.Elapsed, totalClock.Elapsed, result);
            }
            ct.ThrowIfCancellationRequested();
            if (stopControl?.CommitIfRequested() == true) stoppedAfterCurrent = true;
            // Finish-after-current means finish exactly that file including its
            // mandatory first verification; do not start an expensive second pass.
            // An ordinarily completed batch performs ONLY a lightweight final
            // size/head/tail SHA-256 comparison, never a second full 7z test.
            int finalChecksCompleted = 0;
            foreach (var (index, row) in stoppedAfterCurrent
                ? Enumerable.Empty<(int Index, ScanRow Row)>() : successful)
            {
                ct.ThrowIfCancellationRequested();
                string src = row.Source.File.FullName;
                string dest = row.TargetPath;
                var next = new CopyProgress(completed, queue.Count, doneBytes, totalBytes,
                    0, row.Size, src, 0, 0, null, null, null, index, BackupPhase.FinalCheck);
                if (stopControl is not null)
                {
                    bool granted = stopControl.TryBeginNextStage(next, ct, progress);
                    ct.ThrowIfCancellationRequested();
                    if (!granted) { stoppedAfterCurrent = true; break; }
                }
                else progress?.Report(next);
                string? failure = null;
                try
                {
                    var expected = createdDigests[index];
                    var (first, second) = FileStamp.ReadEdges(src, dest, expected.Source.Size,
                        expected.Destination.Size, options.TailCheckBytes, ct, row.SourceModifiedAtInventory);
                    if (row.Task.Mode == WorkMode.Copy)
                    {
                        if (first.Size != row.Size || second.Size != row.Size ||
                            first.HeadSha256 != second.HeadSha256 || first.TailSha256 != second.TailSha256 ||
                            first.HeadSha256 != expected.Source.HeadSha256 || first.TailSha256 != expected.Source.TailSha256)
                            failure = "При итоговой проверке изменились размер или контрольные блоки.";
                    }
                    else
                    {
                        var original = createdDigests[index];
                        if (first.Size != original.Source.Size ||
                            first.HeadSha256 != original.Source.HeadSha256 ||
                            first.TailSha256 != original.Source.TailSha256 ||
                            second.Size != original.Destination.Size ||
                            second.HeadSha256 != original.Destination.HeadSha256 ||
                            second.TailSha256 != original.Destination.TailSha256)
                            failure = "Архив/source изменились после первой проверки.";
                        // If VerifyNewArchive=1, the initial full 7z test has passed.
                        // Otherwise this is ONLY an edge-digest comparison; never
                        // claim the archive has been decompressed for verification.
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // The mandatory per-file verification already passed.
                    // Cancellation during the lightweight final check is not
                    // evidence that the previously verified file is corrupted.
                    journal.Write("BackupFinalCheckInterrupted", new {
                        ini = iniPath, task = row.Task.DisplayId,
                        sourcePath = src, targetPath = dest,
                        reason = "user-immediate-stop", alreadyPassedInitialCheck =
                            row.Task.Mode == WorkMode.Archive ? options.VerifyNewArchive : true });
                    succeeded--;
                    failed++;
                    ReportProgress(progress, completed, queue.Count, doneBytes, writtenBytes,
                        totalBytes, row.Size, row.Size, src, TimeSpan.Zero, totalClock.Elapsed,
                        new CopyFileResult(index, CopyOutcome.Interrupted,
                            "Итоговая сверка прервана",
                            "Первичная проверка файла прошла, но последующая проверка его " +
                            "неизменности была прервана. Это не доказывает повреждение.", true));
                    throw;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failure = ex.Message;
                }
                if (failure is null)
                    journal.Write("BackupFinalCheckPassed", new { ini = iniPath, task = row.Task.DisplayId,
                        sourcePath = src, targetPath = dest, method = "edge-sha256" });
                else
                {
                    succeeded--;
                    failed++;
                    journal.Write("BackupFinalCheckFailed", new { ini = iniPath, task = row.Task.DisplayId,
                        sourcePath = src, targetPath = dest, error = failure });
                    ReportProgress(progress, completed, queue.Count, doneBytes, writtenBytes, totalBytes, 0, 0,
                        src, TimeSpan.Zero, totalClock.Elapsed,
                        new CopyFileResult(index, CopyOutcome.Failed, "Итоговая проверка: ошибка", failure, true));
                }
                finalChecksCompleted++;
            }
            ct.ThrowIfCancellationRequested();
            if (stopControl?.Close() == true) stoppedAfterCurrent = true;
            if (stoppedAfterCurrent && finalChecksCompleted == 0)
                journal.Write("BackupFinalPassSkippedAfterCurrent", new { ini = iniPath,
                    reason = "user-finish-after-current", alreadyVerified = successful.Count });
            else if (stoppedAfterCurrent && finalChecksCompleted < successful.Count)
                journal.Write("BackupFinalPassStoppedAfterCurrent", new { ini = iniPath,
                    completed = finalChecksCompleted, total = successful.Count });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            cancelled = true;
        }
        finally
        {
            // Fail closed on journal errors; the caller will warn the user.
            // The remaining queue was deliberately never started. It must not be
            // misreported as corrupted files or silently left as "pending".
            stopControl?.Close();
            notStarted += queue.Count - completed;
            journal.Write(cancelled ? "CopyBatchStopped" :
                stoppedAfterCurrent ? "CopyBatchStoppedAfterCurrent" : "CopyBatchEnded", new {
                ini = iniPath, completed, succeeded, skipped, conflicts, failed,
                notStarted, anyTargetsCreated = anyCreated, cancelled, stoppedAfterCurrent });
        }
        return new CopySummary(completed, succeeded, skipped, conflicts, failed, cancelled,
            anyCreated, stoppedAfterCurrent, notStarted);
    }

    private static bool IsConfirmedResourceFailure(IOException ex)
    {
        // Only error codes explicitly indicating lost network/storage access
        // quarantine the whole destination. A generic IOException from 7-Zip,
        // CRC test, password or source file is NOT evidence of a dead SMB share.
        int hr = ex.HResult;
        if ((hr & unchecked((int)0xFFFF0000)) != unchecked((int)0x80070000)) return false;
        int code = hr & 0xFFFF;
        return code is 39 or 53 or 59 or 64 or 67 or 112 or 121 or 1231 or 1232 or 2250;
    }

    private static void RefreshMetadataCheck(this FileStream input, string sourcePath,
        DateTime expectedModified, long expectedSize)
    {
        if (input.Length != expectedSize) throw new IOException("Исходный файл изменил длину во время копирования.");
        var fi = new FileInfo(sourcePath);
        fi.Refresh();
        if (!fi.Exists || fi.Length != expectedSize || fi.LastWriteTimeUtc != expectedModified)
            throw new IOException("Исходный файл изменился во время копирования.");
    }

    // Native 7z may emit many Extracting events with the same percentage.
    // Never flood the WinForms synchronization context with those callbacks.
    private static Action<int> ThrottleVerificationProgress(Action<int> report)
    {
        var gate = new object();
        int lastPercent = -1;
        long lastTicks = 0;
        return percent =>
        {
            lock (gate)
            {
                int current = Math.Clamp(percent, 0, 100);
                long now = Stopwatch.GetTimestamp();
                if (current <= lastPercent ||
                    (lastPercent >= 0 && current < 100 && now - lastTicks < Stopwatch.Frequency / 4)) return;
                lastPercent = current;
                lastTicks = now;
                report(current);
            }
        };
    }

    private static void ReportProgress(IProgress<CopyProgress>? progress, int completed, int total,
        long bytesDone, long bytesWritten, long bytesTotal, long fileCopied, long fileSize, string path,
        TimeSpan fileElapsed, TimeSpan totalElapsed, CopyFileResult? result)
    {
        double fileRate = fileElapsed.TotalSeconds > 0.001 ? fileCopied / fileElapsed.TotalSeconds : 0;
        double overallRate = totalElapsed.TotalSeconds > 0.001 ? (bytesWritten + fileCopied) / totalElapsed.TotalSeconds : 0;
        TimeSpan? fileEta = fileRate > 0 ? TimeSpan.FromSeconds(Math.Max(0, fileSize - fileCopied) / fileRate) : null;
        TimeSpan? totalEta = overallRate > 0 ? TimeSpan.FromSeconds(Math.Max(0, bytesTotal - bytesDone - fileCopied) / overallRate) : null;
        progress?.Report(new CopyProgress(completed, total, bytesDone, bytesTotal, fileCopied, fileSize,
            path, fileRate / 1024, overallRate / 1024, fileEta, totalEta, result));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string directory,
        out ulong freeAvailable, out ulong totalBytes, out ulong totalFreeBytes);

    private static bool TryFreeBytes(string directory, out long available)
    {
        available = 0;
        string name = Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar;
        if (!GetDiskFreeSpaceEx(name, out ulong raw, out _, out _)) return false;
        available = raw > long.MaxValue ? long.MaxValue : (long)raw;
        return true;
    }
}
