namespace BackupArchiver;

/// <summary>Display-only diagnostics. Never logs, transmits or stores input text.</summary>
internal static class PasswordInputDiagnostics
{
    public static bool ContainsCyrillic(string text) => text.Any(c =>
        c is >= '\u0400' and <= '\u052f' || c is >= '\u1c80' and <= '\u1c8f');

    public static string Status(string password, string confirmation)
    {
        string lang;
        try { lang = InputLanguage.CurrentInputLanguage.Culture.TwoLetterISOLanguageName.ToUpperInvariant(); }
        catch { lang = "??"; }
        bool caps;
        try { caps = Control.IsKeyLocked(Keys.CapsLock); }
        catch { caps = false; }
        string status = lang;
        if (caps) status += " ⇪ CAPS";
        if (ContainsCyrillic(password) || ContainsCyrillic(confirmation)) status += " Кир!";
        return status;
    }
}
