# HealthyBackup

Windows utility for transferring and verifying existing backup files. It supports multiple local or SMB profiles, copy mode, optional 7-Zip wrapping and encryption, backup-chain planning, and integrity checks.

## Build

Windows x64, .NET 10 SDK. For archive operations install the original 64-bit 7-Zip library (`7z.dll`) or place it next to the executable. SharpSevenZip is restored from NuGet.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\build-win-x64.ps1
```

The v1.9.9 build produces `dist/BackupArchiver.exe` (historical executable name). The blank `BackupArchiver.ini.template` is embedded and copied to `dist/BackupArchiver.ini` if the latter does not already exist. All tasks in the template are disabled. Configure local profiles outside the source tree, or in the ignored build output directory.

## Integrity and limitations

- Fast scans compare metadata and edge hashes; optional deep checks use full SHA-256 and 7-Zip testing.
- Previously completed deep checks can be reused with fingerprint and age checks. This is not a guarantee against undetected changes between full reads.
- Incremental chain identification is heuristic and supports manual corrections.
- Existing destination files are not automatically overwritten or deleted. Review the plan before starting a transfer.
- Cancellation is cooperative; a blocked network or native-library call may delay it.
- This is a development version. Validate it on non-production data before relying on it.

## Repository hygiene

Only application source, build files, this documentation and a blank template belong here. Do not commit real profiles, logs, credentials, runtime state, backup files, test fixtures or private development notes. The root `.gitignore` is an allowlist; do not bypass it with `git add -f`.
