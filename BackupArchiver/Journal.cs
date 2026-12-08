using System.Text;
using System.Text.Json;
using System.Security.Cryptography;

namespace BackupArchiver;

internal sealed class Journal
{
    private readonly string _path;
    private readonly object _lock = new();
    private readonly string _mutexName;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public Journal(string path)
    {
        _path = path;
        var canonical = Path.GetFullPath(path).ToUpperInvariant();
        _mutexName = @"Global\BackupArchiver.Journal." +
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    public void Write(string name, object details)
    {
        // Вызов синхронный. Строка попадает в JSONL и сбрасывается на диск сразу.
        // Пароли здесь не используются и никакие аргументы командной строки не пишутся.
        var line = JsonSerializer.Serialize(new
        {
            timestamp = DateTimeOffset.Now,
            @event = name,
            details
        }, JsonOptions) + "\n";
        lock (_lock)
        {
            // Несколько экземпляров с разными профилями пишут в один JSONL.
            // Синхронизация именно между процессами, а не только потоками.
            using var mutex = new Mutex(false, _mutexName);
            bool owned;
            try { owned = mutex.WaitOne(TimeSpan.FromSeconds(15)); }
            catch (AbandonedMutexException) { owned = true; }
            if (!owned) throw new IOException("Журнал занят другим процессом слишком долго.");
            try
            {
                using var stream = new FileStream(_path, FileMode.Append, FileAccess.Write,
                    FileShare.ReadWrite | FileShare.Delete, bufferSize: 4096, options: FileOptions.WriteThrough);
                byte[] bytes = new UTF8Encoding(false).GetBytes(line);
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            finally { mutex.ReleaseMutex(); }
        }
    }

    public string ReadRecent(int maxEntries = 100)
    {
        if (!File.Exists(_path)) return "Журнал пока пуст.";
        Queue<string> lines = new();
        foreach (string line in ReadLinesShared())
        {
            lines.Enqueue(line);
            if (lines.Count > maxEntries) lines.Dequeue();
        }
        return string.Join(Environment.NewLine, lines);
    }

    private IEnumerable<string> ReadLinesShared()
    {
        using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        string? line;
        while ((line = reader.ReadLine()) is not null) yield return line;
    }

    internal static string DeepKey(string? profile, string task, string kind, string? source, string target) =>
        string.Join("|", profile ?? "", task, kind, kind == "Archive" ? "" : source ?? "", target);

    internal Dictionary<string, DeepCheckEvidence> ReadDeepChecks(CancellationToken token)
    {
        var result = new Dictionary<string, DeepCheckEvidence>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(_path)) return result;
        // Track keys by target so later writes invalidate all observations of that path.
        var byTarget = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in ReadLinesShared())
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement; var d = root.GetProperty("details");
                string? ev = root.GetProperty("event").GetString();
                if (!d.TryGetProperty("targetPath", out var t) || t.ValueKind != JsonValueKind.String || t.GetString() is not string target) continue;
                if (ev is "CopyTargetCreated" or "ArchiveTargetCreated" or "BackupFileFailed" or "ArchiveFileFailed" or
                    "CopyFileInterrupted" or "ArchiveFileInterrupted" or "BackupFinalCheckFailed" or "CopyFileCompleted" or "ArchiveFileCompleted")
                {
                    if (byTarget.Remove(target, out var keys)) foreach (var k in keys) result.Remove(k);
                    continue;
                }
                if (ev is not ("ScanCheckStarted" or "ScanCheckCompleted" or "ScanCheckStopped")) continue;
                string? S(string k) => d.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                string? kind = S("check"), task = S("task");
                if (kind is not ("Hash" or "Archive") || task is null) continue;
                string key = DeepKey(S("ini"), task, kind, S("sourcePath"), target);
                result.Remove(key); // an unsuccessful later observation must be retried
                if (ev != "ScanCheckCompleted" || S("outcome") != "passed" || !d.TryGetProperty("evidence", out var e) || e.ValueKind != JsonValueKind.Object) continue;
                var evidence = e.Deserialize<DeepCheckEvidence>(JsonOptions);
                if (evidence is null || evidence.CheckedAt == default || !ValidFingerprint(evidence.Target) ||
                    (kind == "Hash" && (!ValidSha(evidence.TargetSha256) || evidence.Representation is not ("direct" or "wrapped" or "reference") ||
                        (evidence.Representation != "reference" && (!ValidFingerprint(evidence.Source) || !ValidSha(evidence.SourceSha256) ||
                            !string.Equals(evidence.SourceSha256, evidence.TargetSha256, StringComparison.OrdinalIgnoreCase)))))) continue;
                result[key] = evidence;
                if (!byTarget.TryGetValue(target, out var set)) byTarget[target] = set = new(StringComparer.OrdinalIgnoreCase);
                set.Add(key);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or ArgumentException) { }
        }
        return result;
    }

    // Only actual source reads can create new observations. v1.9.9 pair
    // evidence predates caching, so its successful source read is also usable.
    internal Dictionary<string, SourceHashObservation> ReadSourceHashes(CancellationToken token)
    {
        var result = new Dictionary<string, SourceHashObservation>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(_path)) return result;
        foreach (var line in ReadLinesShared())
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement; var d = root.GetProperty("details");
                string? ev = root.GetProperty("event").GetString();
                string? S(string k) => d.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                if (ev is "CopyTargetCreated" or "ArchiveTargetCreated" or "BackupFileFailed" or "ArchiveFileFailed" or "CopyFileInterrupted" or "ArchiveFileInterrupted" or "BackupFinalCheckFailed" or "CopyFileCompleted" or "ArchiveFileCompleted")
                { if (S("targetPath") is string t) result.Remove(SharedSourceHashes.Canonical(t)); continue; }
                if (S("sourcePath") is not string path) continue;
                if (ev == "SourceHashReadStarted") { result.Remove(SharedSourceHashes.Canonical(path)); continue; }
                SourceHashObservation? observation = null;
                if (ev == "SourceHashObserved" && d.TryGetProperty("observation", out var o))
                    observation = o.Deserialize<SourceHashObservation>(JsonOptions);
                else if (ev == "ScanCheckCompleted" && ReadContentEvidence(d) is { } e && e.SourceCheckedAt is null)
                    observation = new(e.Source!, e.SourceSha256!, e.CheckedAt);
                if (observation is null || !ValidFingerprint(observation.Fingerprint) || !ValidSha(observation.Sha256) || observation.CheckedAt == default) continue;
                string key = SharedSourceHashes.Canonical(path);
                if (!result.TryGetValue(key, out var old) || observation.CheckedAt >= old.CheckedAt) result[key] = observation;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or ArgumentException or NotSupportedException) { }
        }
        return result;
    }

    private static bool ValidFingerprint(DeepFingerprint? f) => f is not null && f.Size > 0 &&
        f.BlockBytes is >= 1024 and <= 1048576 && ValidSha(f.Head) && ValidSha(f.Tail);
    private static bool ValidSha(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static DeepCheckEvidence? ReadContentEvidence(JsonElement d)
    {
        if (!d.TryGetProperty("check", out var check) || check.GetString() != "Hash" ||
            !d.TryGetProperty("outcome", out var outcome) || outcome.GetString() != "passed" ||
            !d.TryGetProperty("evidence", out var e) || e.ValueKind != JsonValueKind.Object) return null;
        var v = e.Deserialize<DeepCheckEvidence>(JsonOptions);
        return v is not null && ValidFingerprint(v.Source) && ValidFingerprint(v.Target) &&
            v.Representation is ("direct" or "wrapped") && ValidSha(v.SourceSha256) &&
            string.Equals(v.SourceSha256, v.TargetSha256, StringComparison.OrdinalIgnoreCase) ? v : null;
    }

    // v1.9.4: read successful archive timings only. Older journal records and
    // malformed/incomplete lines contribute nothing. A timing read failure merely
    // disables the estimate history; the mandatory journal writes remain fail-closed.
    internal VerificationTimingHistory ReadVerificationTiming(string iniPath, CancellationToken token)
    {
        var history = new VerificationTimingHistory();
        if (!File.Exists(_path)) return history;
        try
        {
            foreach (string line in ReadLinesShared())
            {
                token.ThrowIfCancellationRequested();
                // Avoid parsing the many unrelated scanning events.
                if (!line.Contains("ArchiveFileCompleted", StringComparison.Ordinal)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    if (root.GetProperty("event").GetString() != "ArchiveFileCompleted") continue;
                    var d = root.GetProperty("details");
                    if (!string.Equals(d.GetProperty("ini").GetString(), iniPath, StringComparison.OrdinalIgnoreCase) ||
                        d.GetProperty("verified").GetString() != "7z-test-and-edge-sha256" ||
                        !d.TryGetProperty("archiveWriteSeconds", out var w) || !w.TryGetDouble(out double write) ||
                        !d.TryGetProperty("archiveVerifySeconds", out var v) || v.ValueKind != JsonValueKind.Number ||
                        !v.TryGetDouble(out double verify) || !d.TryGetProperty("encrypted", out var encrypted) ||
                        encrypted.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) continue;
                    string? task = d.GetProperty("task").GetString();
                    string? source = d.GetProperty("sourcePath").GetString();
                    string? target = d.GetProperty("targetPath").GetString();
                    if (string.IsNullOrEmpty(task) || string.IsNullOrEmpty(source) || string.IsNullOrEmpty(target)) continue;
                    history.Observe(VerificationTimingHistory.Key(task, source, target, encrypted.GetBoolean()), write, verify);
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or
                                           FormatException or ArgumentException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return history;
    }

    // A reference identifies the original byte stream, not a claim that the
    // destination was fully read back. Old journals have no such reference.
    internal sealed record FullCopyReference(string SourcePath, long Size, string Sha256, bool TargetFullyVerified);

    internal Dictionary<string, FullCopyReference> ReadFullCopyReferences(CancellationToken token)
    {
        var result = new Dictionary<string, FullCopyReference>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(_path)) return result;
        foreach (string line in ReadLinesShared())
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                string? ev = root.GetProperty("event").GetString();
                var d = root.GetProperty("details");
                if (!d.TryGetProperty("targetPath", out var path) || path.ValueKind != JsonValueKind.String ||
                    path.GetString() is not string target || string.IsNullOrWhiteSpace(target)) continue;
                if (ev is "CopyTargetCreated" or "ArchiveTargetCreated" or "BackupFileFailed" or
                    "ArchiveFileFailed" or "CopyFileInterrupted" or "ArchiveFileInterrupted" or
                    "BackupFinalCheckFailed" or "ArchiveFileCompleted")
                { result.Remove(target); continue; }
                if (ev == "ScanCheckCompleted")
                {
                    var observed = ReadContentEvidence(d);
                    if (observed?.Representation == "direct" && observed.Source!.Size == observed.Target.Size &&
                        d.TryGetProperty("sourcePath", out var observedSrc) && observedSrc.ValueKind == JsonValueKind.String &&
                        observedSrc.GetString() is string origin)
                        result.TryAdd(target, new FullCopyReference(origin, observed.Target.Size, observed.SourceSha256!, true));
                    continue;
                }
                if (ev != "CopyFileCompleted") continue;
                // A later old-version completion without a hash supersedes an earlier reference.
                result.Remove(target);
                if (!d.TryGetProperty("sourceFullSha256", out var digest) || digest.ValueKind != JsonValueKind.String ||
                    digest.GetString() is not string hex || hex.Length != 64 || !hex.All(Uri.IsHexDigit) ||
                    !d.TryGetProperty("bytes", out var bytes) || !bytes.TryGetInt64(out long size) || size <= 0 ||
                    !d.TryGetProperty("sourcePath", out var src) || src.ValueKind != JsonValueKind.String ||
                    src.GetString() is not string source || string.IsNullOrWhiteSpace(source) ||
                    !d.TryGetProperty("verified", out var verification) || verification.ValueKind != JsonValueKind.String ||
                    verification.GetString() is not ("full-sha256-and-edge" or "edge-sha256")) continue;
                bool full = verification.GetString() == "full-sha256-and-edge" &&
                    d.TryGetProperty("targetFullSha256Verified", out var verified) && verified.ValueKind == JsonValueKind.True;
                result[target] = new FullCopyReference(source, size, hex, full);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
            { /* a malformed record cannot establish a reference */ }
        }
        return result;
    }

    /// <summary>De-duplicated historical estimates; never used to authorize copies.</summary>
    public IReadOnlyList<ChainHistoryObservation> ReadChainHistory(string profilePath)
    {
        var entries = new Dictionary<string, ChainHistoryObservation>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(_path)) return [];
        foreach (string line in ReadLinesShared())
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (!root.TryGetProperty("event", out var name) || name.GetString() != "ChainObservation" ||
                    !root.TryGetProperty("details", out var d)) continue;
                // v1.6 used a neighbor-only heuristic which misidentified the
                // latest full archives. Do not mix those widths/counts into v1.7.
                if (!d.TryGetProperty("analyzerVersion", out var analyzerVersion) ||
                    analyzerVersion.ValueKind != JsonValueKind.Number ||
                    analyzerVersion.GetInt32() != 2) continue;
                if (!string.Equals(d.GetProperty("profilePath").GetString(), profilePath,
                    StringComparison.OrdinalIgnoreCase)) continue;
                int task = d.GetProperty("taskNumber").GetInt32();
                string series = d.GetProperty("series").GetString() ?? "";
                DateTime start = d.GetProperty("started").GetDateTime();
                int count = d.GetProperty("count").GetInt32();
                double width = d.GetProperty("naturalWidth").GetDouble();
                if (task is < 1 or > 20 || count is < 3 or > 10000 ||
                    width is < 5 or > 100000 || series.Length == 0) continue;
                entries[$"{task}|{series}|{start:yyyy-MM-dd}"] = new ChainHistoryObservation(task, series, start, count, width);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or
                                       KeyNotFoundException or FormatException or ArgumentOutOfRangeException)
            { /* an incomplete record is not a trusted observation */ }
        }
        return entries.Values.ToArray();
    }

    // Persist a fingerprint for an intentionally interrupted output. The file is
    // never modified or removed by this operation. If the SMB resource becomes
    // unavailable, the journal still records the stop without a fingerprint.
    internal sealed record InterruptedTargetSnapshot(long Size, DateTime ModifiedUtc,
        string? HeadSha256, string? TailSha256, int HashBlockBytes);

    internal static InterruptedTargetSnapshot? CaptureInterruptedTarget(string path, int blockBytes)
    {
        try
        {
            var file = new FileInfo(path);
            file.Refresh();
            if (!file.Exists) return null;
            long size = file.Length;
            DateTime stamp = file.LastWriteTimeUtc;
            try
            {
                var digest = EdgeHash.Calculate(path, blockBytes, CancellationToken.None, size);
                file.Refresh();
                // A changing file isn't a fingerprint we can trust later.
                if (!file.Exists || file.Length != size || file.LastWriteTimeUtc != stamp || digest.Size != size)
                    return new InterruptedTargetSnapshot(size, stamp, null, null, blockBytes);
                return new InterruptedTargetSnapshot(size, stamp,
                    digest.HeadSha256, digest.TailSha256, blockBytes);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new InterruptedTargetSnapshot(size, stamp, null, null, blockBytes);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal sealed record InterruptedTarget(string SourcePath, string TargetPath,
        long ExpectedBytes, bool IsArchive, long? TargetSize, DateTime? TargetModifiedUtc,
        string? TargetHeadSha256, string? TargetTailSha256, int? HashBlockBytes,
        string? Phase = null, string? Diagnosis = null);

    /// <summary>
    /// A later successful verification or new creation supersedes a prior stop.
    /// The scan ALSO checks the on-disk fingerprint: journal history alone must
    /// never label a manually replaced or repaired file as the same bad output.
    /// </summary>
    public Dictionary<string, InterruptedTarget> InterruptedTargetIndex()
    {
        var stopped = new Dictionary<string, InterruptedTarget>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(_path)) return stopped;
        foreach (var line in ReadLinesShared())
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (!root.TryGetProperty("event", out var ev) ||
                    !root.TryGetProperty("details", out var d)) continue;
                string? name = ev.GetString();
                if (!d.TryGetProperty("targetPath", out var targetElement) ||
                    targetElement.ValueKind != JsonValueKind.String) continue;
                string? target = targetElement.GetString();
                if (string.IsNullOrWhiteSpace(target)) continue;
                if (name is "CopyTargetCreated" or "ArchiveTargetCreated" or
                    "FileVerified" or "CopyFileCompleted" or "ArchiveFileCompleted" or
                    "BackupFinalCheckPassed")
                {
                    stopped.Remove(target);
                    continue;
                }
                if (name is not ("CopyFileInterrupted" or "ArchiveFileInterrupted")) continue;
                if (!d.TryGetProperty("created", out var created) || created.ValueKind != JsonValueKind.True)
                    continue;
                static string? S(JsonElement e, string key) =>
                    e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String
                        ? v.GetString() : null;
                static long? L(JsonElement e, string key) =>
                    e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number
                        ? v.GetInt64() : null;
                string? source = S(d, "sourcePath");
                if (string.IsNullOrWhiteSpace(source)) continue;
                DateTime? stamp = null;
                if (S(d, "targetModifiedUtc") is string date &&
                    DateTime.TryParse(date, System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.RoundtripKind, out var parsed))
                    stamp = parsed.ToUniversalTime();
                stopped[target] = new InterruptedTarget(source, target,
                    L(d, "expectedBytes") ?? 0, name == "ArchiveFileInterrupted",
                    L(d, "targetSize"), stamp,
                    S(d, "targetHeadSha256"), S(d, "targetTailSha256"),
                    (int?)L(d, "hashBlockBytes"), S(d, "phase"), S(d, "diagnosis"));
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or
                                       FormatException or ArgumentOutOfRangeException)
            { /* an incomplete record doesn't identify a target */ }
        }
        return stopped;
    }

    internal static bool MatchesInterruptedTarget(InterruptedTarget mark, string source,
        string target, CancellationToken ct)
    {
        if (!string.Equals(source, mark.SourcePath, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(target, mark.TargetPath, StringComparison.OrdinalIgnoreCase) ||
            mark.TargetSize is not long expectedSize ||
            mark.TargetModifiedUtc is not DateTime expectedStamp) return false;
        try
        {
            var file = new FileInfo(target);
            file.Refresh();
            if (!file.Exists || file.Length != expectedSize ||
                file.LastWriteTimeUtc != expectedStamp) return false;
            if (mark.TargetHeadSha256 is not string head ||
                mark.TargetTailSha256 is not string tail ||
                mark.HashBlockBytes is not int blockSize || blockSize is < 1024 or > 1048576)
            {
                // A file that is shorter than its expected source is provably
                // incomplete; otherwise metadata alone cannot identify it safely.
                return !mark.IsArchive && mark.ExpectedBytes > 0 &&
                    expectedSize < mark.ExpectedBytes;
            }
            var fingerprint = EdgeHash.Calculate(target, blockSize, ct, expectedSize);
            file.Refresh();
            return file.Exists && file.Length == expectedSize &&
                file.LastWriteTimeUtc == expectedStamp && fingerprint.Size == expectedSize &&
                string.Equals(fingerprint.HeadSha256, head, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(fingerprint.TailSha256, tail, StringComparison.OrdinalIgnoreCase);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return false; }
    }

    internal sealed record VerifiedArchive(
        string SourcePath, string TargetPath, long SourceSize, long TargetSize, int HashBlockBytes,
        string SourceHeadSha256, string SourceTailSha256,
        string TargetHeadSha256, string TargetTailSha256, bool DirectObservation = false);

    // Only completed verifications with all required hashes are trusted.
    // Later failures revoke earlier successful records for the same target path.
    public Dictionary<string, VerifiedArchive> VerifiedArchiveIndex()
    {
        var done = new Dictionary<string, VerifiedArchive>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(_path)) return done;
        foreach (string line in ReadLinesShared())
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (!root.TryGetProperty("event", out var ev) || !root.TryGetProperty("details", out var details)) continue;
                string? eventName = ev.GetString();
                // A previously successful first pass must never survive a later
                // final-check failure (or any failed attempt to write this path).
                if (eventName is "BackupFinalCheckFailed" or "BackupFileFailed" or
                    "ArchiveFileFailed" or "CopyFileInterrupted" or "ArchiveFileInterrupted" or
                    "CopyTargetCreated" or "ArchiveTargetCreated")
                {
                    if (details.TryGetProperty("targetPath", out var failedPath) &&
                        failedPath.ValueKind == JsonValueKind.String &&
                        failedPath.GetString() is string target)
                        done.Remove(target);
                    continue;
                }
                if (eventName == "ScanCheckCompleted")
                {
                    var observed = ReadContentEvidence(details);
                    if (observed is not null && observed.Source!.BlockBytes == observed.Target.BlockBytes &&
                        details.TryGetProperty("sourcePath", out var op) && op.ValueKind == JsonValueKind.String &&
                        op.GetString() is string src && details.TryGetProperty("targetPath", out var tp) &&
                        tp.ValueKind == JsonValueKind.String && tp.GetString() is string dst)
                        done.TryAdd(dst, new VerifiedArchive(src, dst, observed.Source.Size, observed.Target.Size,
                            observed.Source.BlockBytes, observed.Source.Head, observed.Source.Tail,
                            observed.Target.Head, observed.Target.Tail, observed.Representation == "direct"));
                    continue;
                }
                if (eventName != "FileVerified") continue;
                static string S(JsonElement e, string key) => e.GetProperty(key).GetString()!;
                var verified = new VerifiedArchive(
                    S(details, "sourcePath"), S(details, "targetPath"),
                    details.GetProperty("sourceSize").GetInt64(), details.GetProperty("targetSize").GetInt64(),
                    details.GetProperty("hashBlockBytes").GetInt32(),
                    S(details, "sourceHeadSha256"), S(details, "sourceTailSha256"),
                    S(details, "targetHeadSha256"), S(details, "targetTailSha256"));
                if (verified.TargetPath.Length > 0 && verified.SourcePath.Length > 0 &&
                    verified.HashBlockBytes is >= 1024 and <= 1048576 &&
                    verified.SourceHeadSha256.Length == 64 && verified.SourceTailSha256.Length == 64 &&
                    verified.TargetHeadSha256.Length == 64 && verified.TargetTailSha256.Length == 64)
                    done[verified.TargetPath] = verified;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
            { /* повреждённая/неполная запись не является доказательством */ }
        }
        return done;
    }
}
