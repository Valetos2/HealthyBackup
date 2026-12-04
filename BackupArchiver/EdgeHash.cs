using System.Security.Cryptography;

namespace BackupArchiver;

internal sealed record EdgeDigest(long Size, string HeadSha256, string TailSha256, long BytesRead);

internal static class EdgeHash
{
    public static EdgeDigest Calculate(string path, int blockSize, CancellationToken ct, long? expectedSize = null)
    {
        // FileShare.ReadWrite разрешён намеренно: существующие сетевые файлы могут быть
        // уже открыты, но по метаданным до/после чтения определяем изменение.
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, bufferSize: 65536, options: FileOptions.RandomAccess);
        ct.ThrowIfCancellationRequested();
        long size = fs.Length;
        if (expectedSize is long expected && size != expected)
            throw new IOException("Размер изменился при открытии для SHA-256 краёв: " + path);
        int count = (int)Math.Min((long)blockSize, size);
        var head = new byte[count];
        fs.ReadExactly(head);
        ct.ThrowIfCancellationRequested();
        if (size <= 2L * blockSize)
        {
            // Для короткого файла считаем хеш всего файла, не только пересекающихся участков.
            fs.Position = 0;
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[65536];
            int n;
            while ((n = fs.Read(buffer, 0, buffer.Length)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                sha.AppendData(buffer, 0, n);
            }
            if (fs.Length != size) throw new IOException("Размер изменился при чтении: " + path);
            string hash = Convert.ToHexString(sha.GetHashAndReset());
            return new EdgeDigest(size, hash, hash, count + size);
        }
        fs.Seek(-count, SeekOrigin.End);
        var tail = new byte[count];
        fs.ReadExactly(tail);
        ct.ThrowIfCancellationRequested();
        if (fs.Length != size) throw new IOException("Размер изменился при чтении: " + path);
        return new EdgeDigest(size,
            Convert.ToHexString(SHA256.HashData(head)),
            Convert.ToHexString(SHA256.HashData(tail)), count * 2L);
    }
}
