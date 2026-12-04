using System.Security.Cryptography;

namespace BackupArchiver;

internal static class FullFileHash
{
    // Hash only the bytes actually sent to output, in the same pass as copying.
    // The caller must flush/close output and finish all checks before journaling the digest.
    internal static byte[] CopyAndSha256(Stream input, Stream output, byte[] buffer,
        CancellationToken token, Action<int> written)
    {
        if (buffer.Length == 0) throw new ArgumentException("Empty copy buffer.", nameof(buffer));
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int n = input.Read(buffer, 0, buffer.Length);
            if (n == 0) break;
            output.Write(buffer, 0, n);
            written(n);
            hash.AppendData(buffer, 0, n);
        }
        token.ThrowIfCancellationRequested();
        return hash.GetHashAndReset();
    }

    public static byte[] Sha256(string path, CancellationToken token, Action<int>? progress = null, long? expectedSize = null, Action<long>? bytesRead = null)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            1024 * 1024, FileOptions.SequentialScan);
        token.ThrowIfCancellationRequested();
        long size = stream.Length;
        if (expectedSize is long expected && size != expected)
            throw new IOException("Размер изменился при открытии для полного SHA-256: " + path);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[1024 * 1024];
        long done = 0;
        int last = -1;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int n = stream.Read(buffer, 0, buffer.Length);
            if (n == 0) break;
            hash.AppendData(buffer, 0, n);
            done += n;
            bytesRead?.Invoke(done);
            token.ThrowIfCancellationRequested();
            int percent = stream.Length <= 0 ? 99 :
                (int)Math.Clamp(done * 100.0 / stream.Length, 0, 99);
            if (percent > last)
            {
                last = percent;
                progress?.Invoke(percent);
            }
        }
        token.ThrowIfCancellationRequested();
        if (done != size || stream.Length != size) throw new IOException("Размер изменился во время полного чтения: " + path);
        progress?.Invoke(100);
        return hash.GetHashAndReset();
    }
}
