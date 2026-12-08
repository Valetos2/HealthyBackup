# Public framework-dependent distribution. Run in a clean checkout of PUBLIC sources only.
$ErrorActionPreference = 'Stop'
if (Test-Path (Join-Path $PSScriptRoot 'PROJECT_CONTEXT.json')) { throw 'Use the sanitized public checkout, not the private development archive.' }
$project = Join-Path $PSScriptRoot 'BackupArchiver\HealthyBackup.csproj'
[xml]$csproj = Get-Content -Raw -LiteralPath $project
$version = [string]$csproj.Project.PropertyGroup.Version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Invalid version.' }
if ($env:GITHUB_REF_TYPE -eq 'tag' -and $env:GITHUB_REF_NAME -ne "v$version") { throw 'Tag does not match project version.' }
$nuget = Join-Path ([System.IO.Path]::GetTempPath()) ('hb-nuget-' + [guid]::NewGuid().ToString('N'))
$staging = Join-Path ([System.IO.Path]::GetTempPath()) ('hb-public-' + [guid]::NewGuid().ToString('N'))
$upstream = Join-Path $staging 'upstream'
$app = Join-Path $staging 'app'
try {
    & dotnet restore $project -r win-x64 -p:SelfContained=false -p:PublishSingleFile=false --packages $nuget
    if ($LASTEXITCODE -ne 0) { throw 'Restore failed.' }
    & dotnet publish $project -c Release -r win-x64 --self-contained false --no-restore -p:PublishSingleFile=false -p:DebugType=None -p:DebugSymbols=false -o $app
    if ($LASTEXITCODE -ne 0) { throw 'Public publish failed.' }
    if (!(Test-Path (Join-Path $app 'HealthyBackup.exe')) -or !(Test-Path (Join-Path $app 'SharpSevenZip.dll'))) { throw 'Expected separately replaceable application/library files missing.' }
    if (Get-ChildItem -LiteralPath $app -Recurse -File -Filter '7z.dll') { throw 'Unexpected native 7z.dll in public distribution.' }
    if (Test-Path (Join-Path $app 'coreclr.dll')) { throw 'Unexpected bundled .NET runtime.' }
    $dep = @($csproj.Project.ItemGroup.PackageReference) | Where-Object { $_.Include -eq 'SharpSevenZip' }
    $depVersion = [string]$dep.Version
    if ($depVersion -ne '2.0.130') { throw 'Review third-party licensing for the changed dependency.' }
    [xml]$metadata = Get-Content -Raw -LiteralPath (Join-Path $nuget "sharpsevenzip\$depVersion\sharpsevenzip.nuspec")
    $repo = $metadata.SelectSingleNode("//*[local-name()='repository']")
    if ($null -eq $repo -or $repo.GetAttribute('commit') -notmatch '^[0-9a-fA-F]{40}$') { throw 'Cannot establish exact corresponding LGPL source; publication stopped.' }
    $commit = $repo.GetAttribute('commit')
    $url = $repo.GetAttribute('url').TrimEnd('/')
    if ($url -notmatch '^https://github\.com/JeremyAnsel/SharpSevenZip(?:\.git)?$') { throw 'Unexpected upstream repository.' }
    New-Item -ItemType Directory -Path $upstream | Out-Null
    & git -C $upstream init --quiet
    if ($LASTEXITCODE -ne 0) { throw 'Git init failed.' }
    & git -C $upstream fetch --quiet --depth 1 $url $commit
    if ($LASTEXITCODE -ne 0) { throw 'Cannot retrieve the exact LGPL source revision.' }
    $actual = (& git -C $upstream rev-parse FETCH_HEAD).Trim()
    if ($LASTEXITCODE -ne 0 -or $actual -ne $commit) { throw 'LGPL source revision mismatch.' }
    $tree = & git -C $upstream ls-tree -r FETCH_HEAD
    if ($LASTEXITCODE -ne 0 -or ($tree | Where-Object { $_ -match '^160000 ' })) { throw 'LGPL source has uncollected submodules or cannot be inspected.' }
    & git -C $upstream archive --format=zip "--output=$(Join-Path $app 'SharpSevenZip-source.zip')" FETCH_HEAD
    if ($LASTEXITCODE -ne 0) { throw 'Corresponding source archive failed.' }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'BackupArchiver.ini.template') -Destination (Join-Path $app 'BackupArchiver.ini')
    foreach ($name in @('LICENSE', 'THIRD_PARTY_NOTICES.md')) { Copy-Item -LiteralPath (Join-Path $PSScriptRoot $name) -Destination $app }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'licenses') -Destination $app -Recurse
    @("SharpSevenZip version: $depVersion", "Source repository: $url", "Exact source commit: $commit", "Source archive: SharpSevenZip-source.zip", "Application version: $version", "Application commit: $env:GITHUB_SHA") | Set-Content -Encoding utf8 -LiteralPath (Join-Path $app 'SOURCE_PROVENANCE.txt')
    $out = Join-Path $PSScriptRoot 'dist-public'
    New-Item -ItemType Directory -Force -Path $out | Out-Null
    $zip = Join-Path $out "HealthyBackup_v${version}_win-x64.zip"
    Compress-Archive -Path (Join-Path $app '*') -DestinationPath $zip -Force
    if ($env:GITHUB_OUTPUT) { "archive=$zip" >> $env:GITHUB_OUTPUT }
    Write-Host $zip
} finally {
    # Only unique, newly created temporary build directories are removed.
    foreach ($tmp in @($staging, $nuget)) { if (Test-Path -LiteralPath $tmp) { Remove-Item -LiteralPath $tmp -Recurse -Force } }
}
