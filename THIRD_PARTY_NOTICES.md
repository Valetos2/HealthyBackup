# Third-party software

HealthyBackup's own code is MIT-licensed. SharpSevenZip 2.0.130 is licensed under LGPL-3.0-or-later: https://www.nuget.org/packages/SharpSevenZip/2.0.130. Upstream: https://github.com/JeremyAnsel/SharpSevenZip. GNU GPL v3 and LGPL v3 license texts are in `licenses/`.

The public binary package keeps `SharpSevenZip.dll` separate and includes the exact upstream source revision identified by NuGet metadata, with its source archive and provenance. Users may replace the library with an interface-compatible modified build, and may reverse engineer the combined work for debugging such modifications as permitted by the LGPL. No restrictions on these rights are intended. Application source and build instructions: https://github.com/Valetos2/HealthyBackup.

The public package requires the Microsoft .NET 10 Desktop Runtime (Windows x64), installed separately. The original x64 7z.dll is also installed separately via https://www.7-zip.org/ or supplied by the user. Neither the .NET runtime nor native 7z.dll is distributed in this package. The local self-contained build is intended for private use; do not redistribute it without satisfying all applicable license terms.
