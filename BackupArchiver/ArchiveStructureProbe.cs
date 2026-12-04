using System.Buffers.Binary;

namespace BackupArchiver;

internal enum ArchiveHeaderVerdict { StructureReadable, Broken, Inconclusive }
internal sealed record ArchiveHeaderResult(ArchiveHeaderVerdict Verdict, string Detail);

/// <summary>
/// Read-only 7z signature/StartHeader/NextHeader CRC check, without password.
/// Does NOT decode an encrypted header, decompress files, or prove recoverability.
/// Unexpected I/O exceptions are "inconclusive", NEVER "corrupt".
/// </summary>
internal static class ArchiveStructureProbe
{
    private static readonly byte[] Signature = [0x37, 0x7a, 0xbc, 0xaf, 0x27, 0x1c];
    public static ArchiveHeaderResult Check(string path, CancellationToken token, Action<long>? bytesRead = null)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 64 * 1024, options: FileOptions.SequentialScan);
            if (stream.Length < 32)
                return new(ArchiveHeaderVerdict.Broken, "Файл короче минимального заголовка 7z (32 байта).");
            Span<byte> header = stackalloc byte[32];
            stream.ReadExactly(header);
            long read = 32;
            bytesRead?.Invoke(read);
            token.ThrowIfCancellationRequested();
            if (!header[..6].SequenceEqual(Signature))
                return new(ArchiveHeaderVerdict.Broken, "Неверная сигнатура 7z.");
            if (header[6] != 0)
                return new(ArchiveHeaderVerdict.Inconclusive, "Неизвестная основная версия формата 7z.");
            uint startCrc = BinaryPrimitives.ReadUInt32LittleEndian(header[8..12]);
            if (Crc(header[12..32]) != startCrc)
                return new(ArchiveHeaderVerdict.Broken, "CRC начального заголовка 7z не совпадает.");
            ulong offset = BinaryPrimitives.ReadUInt64LittleEndian(header[12..20]);
            ulong size = BinaryPrimitives.ReadUInt64LittleEndian(header[20..28]);
            uint expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(header[28..32]);
            if (offset > (ulong)(stream.Length - 32) || size > (ulong)(stream.Length - 32) - offset)
                return new(ArchiveHeaderVerdict.Broken, "Служебный заголовок 7z указывает за пределы файла.");
            if (size == 0)
                return new(ArchiveHeaderVerdict.Inconclusive, "Пустой следующий заголовок: целостность не подтверждена.");
            if (size > 16UL * 1024 * 1024)
                return new(ArchiveHeaderVerdict.Inconclusive, "Очень большой следующий заголовок; проверка ограничена 16 МиБ.");
            stream.Position = checked(32L + (long)offset);
            byte[] buffer = new byte[64 * 1024];
            uint running = 0xFFFFFFFFu;
            long left = (long)size;
            while (left > 0)
            {
                token.ThrowIfCancellationRequested();
                int count = stream.Read(buffer, 0, (int)Math.Min(left, buffer.Length));
                if (count <= 0) return new(ArchiveHeaderVerdict.Broken, "Не удалось прочитать полный следующий заголовок.");
                read += count;
                bytesRead?.Invoke(read);
                token.ThrowIfCancellationRequested();
                running = CrcUpdate(running, buffer.AsSpan(0, count));
                left -= count;
            }
            if (~running != expectedCrc)
                return new(ArchiveHeaderVerdict.Broken, "CRC следующего заголовка 7z не совпадает.");
            return new(ArchiveHeaderVerdict.StructureReadable,
                "Внешние заголовки и их CRC корректны. Шифрованное содержимое и распаковка не проверялись.");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or OverflowException)
        {
            return new(ArchiveHeaderVerdict.Inconclusive, "Не удалось проверить структуру: " + ex.Message);
        }
    }

    private static uint Crc(ReadOnlySpan<byte> data) => ~CrcUpdate(0xFFFFFFFFu, data);
    private static uint CrcUpdate(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (byte value in data)
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return crc;
    }
}
