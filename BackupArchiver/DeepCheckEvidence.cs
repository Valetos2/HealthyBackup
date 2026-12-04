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
    string? SourceSha256, string? TargetSha256, DateTimeOffset CheckedAt)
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
