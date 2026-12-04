namespace BackupArchiver;

/// <summary>Validate lengths before reading content and detect observable changes during a comparison.</summary>
internal readonly record struct FileStamp(long Size, DateTime ModifiedUtc)
{
    public static FileStamp Capture(string path, long expectedSize, DateTime? expectedModified = null)
    {
        var info = new FileInfo(path);
        info.Refresh();
        if (!info.Exists || info.Length != expectedSize)
            throw new IOException("Файл отсутствует или не совпадает размер: " + path);
        if (expectedModified is DateTime stamp && info.LastWriteTimeUtc != stamp)
            throw new IOException("Изменилось время записи файла: " + path);
        return new FileStamp(info.Length, info.LastWriteTimeUtc);
    }
    public void Check(string path) => Capture(path, Size, ModifiedUtc);

    public static (EdgeDigest Source, EdgeDigest Destination) ReadEdges(string source, string destination,
        long sourceSize, long targetSize, int blockSize, CancellationToken token, DateTime? sourceModified = null)
    {
        token.ThrowIfCancellationRequested();
        var a = Capture(source, sourceSize, sourceModified);
        var b = Capture(destination, targetSize);
        var first = EdgeHash.Calculate(source, blockSize, token, a.Size);
        a.Check(source); b.Check(destination);
        var second = EdgeHash.Calculate(destination, blockSize, token, b.Size);
        a.Check(source); b.Check(destination);
        return (first, second);
    }
}
