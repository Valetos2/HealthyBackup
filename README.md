# HealthyBackup

[Latest release](https://github.com/Valetos2/HealthyBackup/releases/latest) · [Windows build workflow](https://github.com/Valetos2/HealthyBackup/actions/workflows/build.yml)

Windows utility for transferring and verifying existing backup files. Supports local or SMB profiles, copy mode, optional 7-Zip wrapping and encryption, backup-chain planning, and integrity checks.

## v1.9.10

- Temporary General settings can override the next scan without saving the INI. Scan-only overrides reset after the scan; plan-age changes require a new plan. Full and structural archive checks have separate controls.
- Share full source SHA-256 observations across tasks and profiles. Historical fingerprints and age checks are not a guarantee against undetected mid-file changes; disable resume for an actual fresh source read.
- Global source-based manual chain classification: mark individual files as full or incremental. New files are evaluated by the heuristic. Legacy overrides are migrated conservatively; conflicts require correction.
- New blue icon, `HealthyBackup.exe`, existing INI and history compatibility.

## Build and installation

For private local builds, install Windows x64 .NET 10 SDK and the original x64 7-Zip library separately, then run:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\build-win-x64.ps1
```

This produces `dist/HealthyBackup.exe` and a blank `dist/BackupArchiver.ini` if none exists. The historical configuration filename is retained for compatibility. All tasks in the template are disabled. The local self-contained build is intended for private use.

The public binary workflow uses `build-public-release.ps1` to build a framework-dependent package with a separately replaceable SharpSevenZip.dll, corresponding source and license notices. Install the .NET 10 **Desktop Runtime** (x64) and original x64 7-Zip library separately. Keep the public package files together. GitHub Actions builds on main; tagged releases require a successful build, exact dependency source and matching version tag. A published binary is not guaranteed until a run succeeds. See [third-party notices](THIRD_PARTY_NOTICES.md).

## Integrity and limitations

- Fast scans compare metadata and edge hashes; optional deep checks use full SHA-256 and 7-Zip testing.
- Previously completed deep checks and source observations can be reused with fingerprint and age checks. This is not a guarantee against undetected changes between full reads.
- Incremental chain identification is heuristic. Review the plan before starting a transfer.
- Existing destination files are not automatically overwritten or deleted. Cancellation is cooperative; a blocked network or native-library call may delay it.
- Development software: validate on non-production data before relying on it.

## Repository hygiene

Only allowlisted application source, build files, license notices, this documentation and a blank template belong here. Never commit actual profiles, logs, credentials, runtime state, backup files, tests or private development notes. Do not bypass `.gitignore` with `git add -f`.

## License and contributions

HealthyBackup's own code is available under the [MIT License](LICENSE). Third-party components retain their own licenses. External contributions, pull requests, feature requests and bug reports are not accepted. You are welcome to use, modify and fork the project. No technical support or future updates are promised. See [CONTRIBUTING.md](CONTRIBUTING.md).
