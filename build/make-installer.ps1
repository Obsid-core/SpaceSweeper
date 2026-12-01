# Сборка установщика SpaceSweeper.
# Требуется Inno Setup 6 (https://jrsoftware.org/isdl.php).
# -SkipPublish использует готовый EXE из artifacts\Portable.

param(
    [string]$Configuration = "Release",
    [switch]$SkipPublish
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
Set-Location $root

$dotnet = "dotnet"
if (Test-Path "C:\Program Files\dotnet\dotnet.exe") {
    $dotnet = "C:\Program Files\dotnet\dotnet.exe"
}

$publishDir = Join-Path $root "artifacts\Portable"
$installerDir = Join-Path $publishDir "Installer"

if (-not $SkipPublish) {
    Write-Host "Публикация приложения ($Configuration, win-x64, одним файлом)…"
    & $dotnet publish "src\SpaceSweeper.App\SpaceSweeper.App.csproj" `
        -c $Configuration -r win-x64 --self-contained true `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true `
        -p:DebugType=none `
        -o $publishDir

    if ($LASTEXITCODE -ne 0) { throw "Публикация завершилась с ошибкой" }
}

$exe = Join-Path $publishDir "SpaceSweeper.exe"
if (-not (Test-Path $exe)) { throw "Не найден $exe — сначала выполните публикацию" }

$isccCandidates = @(
    "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
    "C:\Program Files\Inno Setup 6\ISCC.exe",
    (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe")
)

$iscc = $isccCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) {
    throw "Не найден ISCC.exe (Inno Setup 6). Установите: winget install JRSoftware.InnoSetup"
}

Write-Host "Сборка установщика…"
& $iscc "build\installer.iss"
if ($LASTEXITCODE -ne 0) { throw "Inno Setup завершился с ошибкой" }

$setup = Get-ChildItem $installerDir -Filter "SpaceSweeper-Setup-*.exe" |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1

if ($setup) {
    $sizeMb = [math]::Round($setup.Length / 1MB, 1)
    Write-Host ""
    Write-Host "Готово:"
    Write-Host ("  Portable : {0} ({1} МБ)" -f $exe, [math]::Round((Get-Item $exe).Length / 1MB, 1))
    Write-Host ("  Установщик: {0} ({1} МБ)" -f $setup.FullName, $sizeMb)
}
