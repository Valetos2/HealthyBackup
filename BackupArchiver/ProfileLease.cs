using System.Security.Cryptography;
using System.Text;

namespace BackupArchiver;

/// <summary>Исключительный межпроцессный доступ к конкретному INI-профилю.
/// Mutex удерживается на UI-потоке на всё время чтения/проверки source/destination.
/// Выбор профиля не захватывает mutex. Отдельные профили не мешают друг другу.</summary>
internal sealed class ProfileLease : IDisposable
{
    private readonly Mutex _mutex;
    private bool _owns;

    private ProfileLease(Mutex mutex, bool owns) { _mutex = mutex; _owns = owns; }

    private static string Key(string iniPath)
    {
        string normalized = Path.GetFullPath(iniPath).ToUpperInvariant();
        string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
        return @"Global\BackupArchiver.Profile." + digest;
    }

    public static bool TryAcquire(string iniPath, out ProfileLease? lease)
    {
        lease = null;
        Mutex mutex = new(false, Key(iniPath));
        try
        {
            bool obtained;
            try { obtained = mutex.WaitOne(0); }
            catch (AbandonedMutexException) { obtained = true; }
            if (!obtained) { mutex.Dispose(); return false; }
            lease = new ProfileLease(mutex, owns: true);
            return true;
        }
        catch { mutex.Dispose(); throw; }
    }

    public static bool IsBusy(string iniPath)
    {
        if (TryAcquire(iniPath, out var lease))
        {
            lease!.Dispose();
            return false;
        }
        return true;
    }

    public void Dispose()
    {
        if (_owns)
        {
            _owns = false;
            _mutex.ReleaseMutex();
        }
        _mutex.Dispose();
    }
}
