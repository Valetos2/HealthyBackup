using System.Runtime.InteropServices;
using SharpSevenZip;

namespace BackupArchiver;

/// <summary>
/// One archive contains exactly one original file. The caller owns the CREATE_NEW
/// FileStream: the library never receives an output pathname or a subprocess.
/// The 7z.dll module manager has process-wide state; serialize native archive
/// operations while ordinary Mode=copy jobs remain independent.
/// </summary>
internal static class ArchiveEngine
{
    private static readonly FifoLibraryGate LibraryGate = new();
    private static volatile string? _selectedLibrary;
    internal static string? SelectedLibraryPath => _selectedLibrary;

    // A caller holds one FIFO lease for an entire file (create + optional test),
    // or one existing archive test. All native calls below require that lease.
    internal static IDisposable Acquire(SevenZipCandidate candidate, CancellationToken token, Action? waiting = null)
    {
        var lease = LibraryGate.Acquire(token, waiting);
        try { EnsureReady(candidate, token); return lease; }
        catch { lease.Dispose(); throw; }
    }
    internal static void ValidateNative(string path)
    {
        nint handle = NativeLibrary.Load(path);
        try
        {
            if (!NativeLibrary.TryGetExport(handle, "CreateObject", out _))
                throw new IOException("В 7z.dll отсутствует экспорт CreateObject.");
        }
        finally { NativeLibrary.Free(handle); }
    }

    private static void EnsureReady(SevenZipCandidate candidate, CancellationToken token)
    {
        LibraryGate.RequireHeld();
        token.ThrowIfCancellationRequested();
        if (_selectedLibrary is not null &&
            !string.Equals(_selectedLibrary, candidate.Path, StringComparison.OrdinalIgnoreCase))
            throw new IOException("7z.dll изменилась в ходе работы. Перезапустите программу.");
        if (_selectedLibrary is null)
        {
            ValidateNative(candidate.Path);
            SharpSevenZipBase.SetLibraryPath(candidate.Path);
            _selectedLibrary = candidate.Path;
        }
    }

    public static long Create(FileStream input, FileStream output, ScanRow row,
        SevenZipCandidate candidate, string? password, CancellationToken token,
        Action<long>? bytesRead)
    {
        if (row.Task.Mode != WorkMode.Archive) throw new InvalidOperationException("Не архивное задание.");
        token.ThrowIfCancellationRequested();
        LibraryGate.RequireHeld();
        {
            token.ThrowIfCancellationRequested();
            EnsureReady(candidate, token);
            var compressor = new SharpSevenZipCompressor
            {
                ArchiveFormat = OutArchiveFormat.SevenZip,
                CompressionLevel = CompressionLevel.Fast,
                EncryptHeaders = !string.IsNullOrEmpty(password),
                DefaultItemName = row.Source.File.Name,
                DirectoryStructure = false
            };
            using var monitored = new CancellableReadStream(input, token, bytesRead);
            try
            {
                if (string.IsNullOrEmpty(password)) compressor.CompressStream(monitored, output);
                else compressor.CompressStream(monitored, output, password);
            }
            catch (Exception ex) when (token.IsCancellationRequested && ex is not OutOfMemoryException)
            { throw new OperationCanceledException("Архивирование прервано.", ex, token); }
            output.Flush(flushToDisk: true);
            if (input.Length != row.Size || input.Position != row.Size)
                throw new IOException("7-Zip не прочитала исходный файл полностью.");
            token.ThrowIfCancellationRequested();
            return output.Length;
        }
    }

    public static void Verify(string path, string? password, string expectedName, long expectedSize, CancellationToken token, Action<int>? verifyProgress = null)
    {
        token.ThrowIfCancellationRequested();
        LibraryGate.RequireHeld();
        {
            token.ThrowIfCancellationRequested();
            // Wrap every managed file read with a cancellation check. Check() has no
            // CancellationToken parameter, so a stop is cooperative (next 7z read),
            // not an unsafe Thread.Abort or disposal of a live native COM object.
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 1024 * 1024, options: FileOptions.SequentialScan);
            using var monitored = new CancellableReadStream(input, token, null);
            using var extractor = string.IsNullOrEmpty(password)
                ? new SharpSevenZipExtractor(monitored, true)
                : new SharpSevenZipExtractor(monitored, password, true);
            extractor.Extracting += (_, e) =>
            {
                // SharpSevenZip.Check() uses an extract callback in test mode.
                // Events are real percentages when emitted; some codecs may be quiet.
                if (!token.IsCancellationRequested) verifyProgress?.Invoke(Math.Clamp((int)e.PercentDone, 0, 99));
            };
            if (extractor.ArchiveFileData.Count != 1)
                throw new IOException("Архив содержит не один файл. Результат не подтверждён.");
            var entry = extractor.ArchiveFileData[0];
            if (entry.IsDirectory || !string.Equals(entry.FileName, expectedName,
                    StringComparison.OrdinalIgnoreCase) || entry.Size != checked((ulong)expectedSize))
                throw new IOException("Имя или исходный размер файла внутри архива не совпадает с заданием.");
            bool valid = extractor.Check();
            token.ThrowIfCancellationRequested(); // Check() may turn native callback exceptions into false.
            if (!valid || extractor.ErrorFlags != ArchiveErrorFlags.None)
                throw new IOException("Проверка 7z завершилась ошибкой; архив не подтверждён.");
        }
        token.ThrowIfCancellationRequested();
        verifyProgress?.Invoke(100);
    }

    /// <summary>Read-only full test of an existing 7z archive. A wrong/missing
    /// password is NOT proof of corruption; caller reports an inconclusive check.</summary>
    public static void VerifyExisting(string path, string? password, CancellationToken token,
        Action<long>? bytesRead = null, Action<int>? verifyProgress = null,
        Action? inputReleased = null, Action? cancellationObserved = null)
    {
        token.ThrowIfCancellationRequested();
        LibraryGate.RequireHeld();
        var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 1024 * 1024, options: FileOptions.SequentialScan);
        try
        {
            using var monitored = new CancellableReadStream(input, token, bytesRead, cancellationObserved);
            using var extractor = string.IsNullOrEmpty(password)
                ? new SharpSevenZipExtractor(monitored, true)
                : new SharpSevenZipExtractor(monitored, password, true);
            extractor.Extracting += (_, e) =>
            {
                if (!token.IsCancellationRequested) verifyProgress?.Invoke(Math.Clamp((int)e.PercentDone, 0, 99));
            };
            if (!extractor.Check())
            {
                token.ThrowIfCancellationRequested();
                throw new IOException("7-Zip не смогла завершить тест архива (ошибка данных, пароль или формат).");
            }
            token.ThrowIfCancellationRequested();
            if (extractor.ErrorFlags != ArchiveErrorFlags.None)
                throw new IOException("7-Zip сообщила ошибку при проверке архива: " + extractor.ErrorFlags);
        }
        finally
        {
            input.Dispose();
            inputReleased?.Invoke();
        }
        token.ThrowIfCancellationRequested();
    }

    // Caller holds FIFO lease. Only an unambiguous single-file wrapper qualifies.
    public static byte[] HashWrappedFile(string path, string? password, string expectedName, long expectedSize,
        CancellationToken token, Action<long>? bytesRead = null, Action? inputReleased = null, Action? cancellationObserved = null)
    {
        LibraryGate.RequireHeld(); token.ThrowIfCancellationRequested();
        var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan);
        try
        {
            using var monitored = new CancellableReadStream(input, token, bytesRead, cancellationObserved);
            Span<byte> signature = stackalloc byte[6];
            monitored.ReadExactly(signature);
            if (!signature.SequenceEqual(new byte[] { 0x37, 0x7a, 0xbc, 0xaf, 0x27, 0x1c }))
                throw new IOException("Не обнаружена сигнатура внешнего 7z.");
            monitored.Position = 0;
            using var extractor = string.IsNullOrEmpty(password) ? new SharpSevenZipExtractor(monitored, true) :
                new SharpSevenZipExtractor(monitored, password, true);
            if (extractor.ArchiveFileData.Count != 1) throw new IOException("Это не однозначная внешняя упаковка одного файла.");
            var entry = extractor.ArchiveFileData[0];
            if (entry.IsDirectory || !string.Equals(entry.FileName, expectedName, StringComparison.OrdinalIgnoreCase) ||
                entry.Size != checked((ulong)expectedSize)) throw new IOException("Имя или размер вложенного файла не совпадает.");
            using var sink = new HashOutputStream(expectedSize, token);
            extractor.ExtractFile(0, sink);
            token.ThrowIfCancellationRequested();
            if (extractor.ErrorFlags != ArchiveErrorFlags.None) throw new IOException("Распаковка не подтверждена.");
            return sink.Complete();
        }
        finally { input.Dispose(); inputReleased?.Invoke(); }
    }

    private sealed class CancellableReadStream : Stream
    {
        private readonly Stream _inner;
        private readonly CancellationToken _token;
        private readonly Action<long>? _progress;
        public long BytesRead { get; private set; }
        private readonly Action? _cancellationObserved;
        private int _reportedCancellation;
        public CancellableReadStream(Stream inner, CancellationToken token, Action<long>? progress, Action? cancellationObserved = null)
        { _inner = inner; _token = token; _progress = progress; _cancellationObserved = cancellationObserved; }
        private void CheckCancellation()
        {
            if (_token.IsCancellationRequested && Interlocked.Exchange(ref _reportedCancellation, 1) == 0)
                _cancellationObserved?.Invoke();
            _token.ThrowIfCancellationRequested();
        }
        private void Report(int count)
        {
            if (count > 0) { BytesRead += count; _progress?.Invoke(BytesRead); }
            CheckCancellation();
        }
        public override int Read(byte[] buffer, int offset, int count)
        { CheckCancellation(); int n = _inner.Read(buffer, offset, count); Report(n); return n; }
        public override int Read(Span<byte> buffer)
        { CheckCancellation(); int n = _inner.Read(buffer); Report(n); return n; }
        public override int ReadByte()
        { CheckCancellation(); int n = _inner.ReadByte(); Report(n < 0 ? 0 : 1); return n; }
        public override bool CanRead => true;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => _inner.Length;
        public override long Position { get => _inner.Position; set { CheckCancellation(); _inner.Position = value; } }
        public override long Seek(long offset, SeekOrigin origin)
        { CheckCancellation(); return _inner.Seek(offset, origin); }
        public override void Flush() => _inner.Flush();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        // Ownership stays with the calling engine; don't dispose its FileStream.
        protected override void Dispose(bool disposing) { base.Dispose(disposing); }
    }
}
