# Сборка на Windows x64 с установленным .NET 10 SDK.
# Запуск в PowerShell из любой директории:
#   powershell -NoProfile -ExecutionPolicy Bypass -File "C:\путь с пробелами\build-win-x64.ps1"
$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'BackupArchiver\BackupArchiver.csproj'
$output = Join-Path $PSScriptRoot 'dist'
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw 'Не найден dotnet. Установите официальный .NET 10 SDK (x64).'
}
& dotnet publish $project -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $output
if ($LASTEXITCODE -ne 0) { throw "dotnet publish завершился с кодом $LASTEXITCODE" }
$iniPath = Join-Path $output 'BackupArchiver.ini'
if (-not (Test-Path -LiteralPath $iniPath)) {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'BackupArchiver.ini.template') -Destination $iniPath
} else {
    Write-Host 'Существующий INI в dist сохранён, не перезаписан.' -ForegroundColor Yellow
}
Write-Host ''
Write-Host 'Сборка завершена:' -ForegroundColor Green
Write-Host (Join-Path $output 'BackupArchiver.exe')
Write-Host (Join-Path $output 'BackupArchiver.ini')
Write-Host 'history.jsonl появится рядом с EXE после первого сканирования.'
Write-Host 'ui-settings.json появится после изменения столбцов или окна.'
