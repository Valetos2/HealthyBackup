using System.Security.Cryptography;

namespace BackupArchiver;

// A fast fingerprint is a change detector, not proof against silent mid-file corruption.
internal sealed record DeepFingerprint(long Size, DateTime ModifiedUtc, int BlockBytes, string Head, string Tail)
{
    public static DeepFingerprint Capture(string path, long size, int block, CancellationToken token, DateTime? modified = null)
    {
        var stamp = FileStamp.Capture(path, size, modified);
        var edge = EdgeHash.Calculate(path, block, token, size);
        stamp.Check(path);
        return new(size, stamp.ModifiedUtc, block, edge.HeadSha256, edge.TailSha256);
    }
}
internal sealed record DeepCheckEvidence(DeepFingerprint Target, DeepFingerprint? Source, string Representation,
    string? SourceSha256, string? TargetSha256, DateTimeOffset CheckedAt, DateTimeOffset? SourceCheckedAt = null)
{
    public bool Fresh(int days, DateTimeOffset now) => CheckedAt <= now && (days == 0 || now - CheckedAt < TimeSpan.FromDays(days));
}

// A bounded, sequential output sink: no temporary file or whole-archive allocation.
internal sealed class HashOutputStream(long expected, CancellationToken token) : Stream
{
    private readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private long count;
    private bool finished;
    private bool disposed;
    private byte[]? completedDigest;
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => !finished && !disposed;
    public override long Length => count;
    public override long Position { get => count; set => throw new NotSupportedException(); }
    public override void Flush() => token.ThrowIfCancellationRequested();
    public override void Write(byte[] buffer, int offset, int length) => Write(buffer.AsSpan(offset, length));
    public override void Write(ReadOnlySpan<byte> buffer)
    {
        token.ThrowIfCancellationRequested();
        if (finished || disposed || buffer.Length > expected - count) throw new IOException("Размер распакованных данных превышает ожидаемый.");
        hash.AppendData(buffer); count += buffer.Length;
    }
    public byte[] Complete()
    {
        token.ThrowIfCancellationRequested();
        if (count != expected) throw new IOException("Распакованный поток неполон.");
        if (completedDigest is not null) return completedDigest.ToArray();
        if (disposed || finished) throw new IOException("Поток распаковки закрыт до завершения.");
        finished = true; completedDigest = hash.GetHashAndReset(); return completedDigest.ToArray();
    }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    protected override void Dispose(bool disposing)
    {
        if (disposing && !disposed)
        {
            // Some native callback wrappers close the supplied stream. Preserve a complete digest,
            // but the caller still accepts it only after successful native return and error checks.
            if (!finished && count == expected && !token.IsCancellationRequested)
            { completedDigest = hash.GetHashAndReset(); finished = true; }
            hash.Dispose(); disposed = true;
        }
        base.Dispose(disposing);
    }
}

// A source digest is an observation at a particular time, never an assertion
// that the entire file is still intact. Reusing it must not renew its age.
internal sealed record SourceHashObservation(DeepFingerprint Fingerprint, string Sha256, DateTimeOffset CheckedAt)
{
    public bool Fresh(int days, DateTimeOffset now) => CheckedAt <= now && CheckedAt != default &&
        (days == 0 || now - CheckedAt < TimeSpan.FromDays(days));
}
internal static class SharedSourceHashes
{
    private static readonly object Gate = new();
    private sealed record Key(string Path, DeepFingerprint Fingerprint);
    private static readonly Dictionary<Key, SourceHashObservation> Done = new();
    private static readonly HashSet<Key> Reading = new();
    private static int active;
    private sealed class Lease : IDisposable
    {
        public void Dispose() { lock (Gate) { if (--active == 0) Done.Clear(); } }
    }
    public static IDisposable Begin() { lock (Gate) { active++; return new Lease(); } }
    internal static string Canonical(string path) => Path.GetFullPath(path).ToUpperInvariant();
    public static (SourceHashObservation Observation, string Origin) Get(string path, DeepFingerprint fingerprint,
        CancellationToken token, Action waiting, Func<SourceHashObservation> compute, SourceHashObservation? historical = null, int recheckDays = 0)
    {
        var key = new Key(Canonical(path), fingerprint);
        bool announced = false;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            lock (Gate)
            {
                if (Done.TryGetValue(key, out var value))
                {
                    if (value.Fresh(recheckDays, DateTimeOffset.UtcNow)) return (value, "session");
                    Done.Remove(key);
                }
                if (!Reading.Contains(key) && historical is not null && historical.Fresh(recheckDays, DateTimeOffset.UtcNow)) return (historical, "history");
                if (Reading.Add(key)) break;
            }
            // Never call UI while holding the cache lock.
            if (!announced) { announced = true; waiting(); }
            lock (Gate) Monitor.Wait(Gate, 100);
        }
        try
        {
            var value = compute();
            token.ThrowIfCancellationRequested();
            lock (Gate)
            {
                if (Done.Count >= 4096) Done.Remove(Done.Keys.First());
                Done[key] = value;
            }
            return (value, "read");
        }
        finally { lock (Gate) { Reading.Remove(key); Monitor.PulseAll(Gate); } }
    }
}
