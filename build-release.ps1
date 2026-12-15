<#
.SYNOPSIS
    Builds and tests the entire AirBridge suite (Windows EXE + Android APK) and populates ./release/.
.PARAMETER SelfContained
    Publish Windows AirBridge.exe as a zero-dependency self-contained single-file EXE (larger ~150 MB).
#>
param(
    [switch]$SelfContained
)

$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
$releaseDir = Join-Path $root "release"
New-Item -ItemType Directory -Path $releaseDir -Force | Out-Null

Write-Host "=== 1. Running Windows Tests ===" -ForegroundColor Cyan
dotnet run --project (Join-Path $root "windows\AirBridge.Windows.Tests\AirBridge.Windows.Tests.csproj") -c Release
if ($LASTEXITCODE -ne 0) { throw "Windows tests failed." }

Write-Host "`n=== 2. Publishing Windows AirBridge.exe ===" -ForegroundColor Cyan
$pubDir = Join-Path $root "windows\publish"
Remove-Item (Join-Path $pubDir "*") -Force -ErrorAction SilentlyContinue
$scFlag = if ($SelfContained) { "true" } else { "false" }
dotnet publish (Join-Path $root "windows\AirBridge.Windows\AirBridge.Windows.csproj") `
    -c Release -r win-x64 --self-contained $scFlag `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -o $pubDir
if ($LASTEXITCODE -ne 0) { throw "Windows publish failed." }

Copy-Item (Join-Path $pubDir "AirBridge.exe") (Join-Path $releaseDir "AirBridge.exe") -Force
Copy-Item (Join-Path $root "windows\AirBridge.Windows\airbridge.ico") (Join-Path $releaseDir "airbridge.ico") -Force
Copy-Item (Join-Path $root "windows\scripts\Install-FirewallRule.ps1") (Join-Path $releaseDir "Install-FirewallRule.ps1") -Force

Write-Host "`n=== 3. Building Android APKs ===" -ForegroundColor Cyan
$androidDir = Join-Path $root "android"
Push-Location $androidDir
try {
    $gradleCmd = if (Test-Path ".\gradlew.bat") { ".\gradlew.bat" } else { "gradle" }
    & $gradleCmd assembleDebug assembleRelease
    if ($LASTEXITCODE -ne 0) { throw "Android build failed." }
}
finally {
    Pop-Location
}

$debugApk = Join-Path $androidDir "app\build\outputs\apk\debug\app-debug.apk"
$relUnsignedApk = Join-Path $androidDir "app\build\outputs\apk\release\app-release-unsigned.apk"
if (Test-Path $debugApk) {
    Copy-Item $debugApk (Join-Path $releaseDir "AirBridge-debug.apk") -Force
}
if (Test-Path $relUnsignedApk) {
    Copy-Item $relUnsignedApk (Join-Path $releaseDir "AirBridge-release-unsigned.apk") -Force
}

Write-Host "`nRelease artifacts ready in: $releaseDir" -ForegroundColor Green
Get-ChildItem $releaseDir | Format-Table Name, Length, LastWriteTime -AutoSize
