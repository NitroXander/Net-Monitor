# Builds a release: publishes the native service and the UI into one folder, then makes the zip and the installer.
# Run from the repository root:  powershell -File tools\build-release.ps1
# Output: publish\release\NetMonitor-<version>-win-x64.zip and NetMonitor-<version>-Setup.exe
#
# -Stage publish  only builds publish\release\NetMonitor (CI signs the exes in it next)
# -Stage package  only makes the zip and installer from that folder
param(
    [ValidateSet('all', 'publish', 'package')][string]$Stage = 'all',
    [string]$Iscc
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
Set-Location $root

$version = ([xml](Get-Content Directory.Build.props)).Project.PropertyGroup.Version
$release = Join-Path $root 'publish\release'
$app = Join-Path $release 'NetMonitor'

if ($Stage -in 'all', 'publish') {
    if (Test-Path $release) { Remove-Item -Recurse -Force $release }
    dotnet publish src\NetMonitor.Service -c Release -r win-x64 -o $app
    if ($LASTEXITCODE) { throw 'Service publish failed (NativeAOT needs the C++ build tools and Windows SDK; see README step 5).' }
    dotnet publish src\NetMonitor.App -c Release -r win-x64 --self-contained false -o $app
    if ($LASTEXITCODE) { throw 'UI publish failed.' }
    Remove-Item "$app\*.pdb"
    Copy-Item LICENSE "$app\LICENSE.txt"
    Copy-Item third_party\WinDivert\WinDivert.dll, third_party\WinDivert\WinDivert64.sys $app
    Copy-Item third_party\WinDivert\LICENSE "$app\WinDivert-LICENSE.txt"
}

if ($Stage -in 'all', 'package') {
    if (-not (Test-Path "$app\NetMonitor.exe")) { throw "Nothing to package in $app; run with -Stage publish first." }
    foreach ($file in 'WinDivert.dll', 'WinDivert64.sys', 'WinDivert-LICENSE.txt') {
        if (-not (Test-Path "$app\$file")) { throw "Missing $file in $app; run with -Stage publish first." }
    }
    Get-ChildItem $release -File | Remove-Item
    Compress-Archive -Path $app -DestinationPath (Join-Path $release "NetMonitor-$version-win-x64.zip")

    if (-not $Iscc) {
        $Iscc = @("${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
            "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
    }
    if (-not $Iscc) { throw 'Inno Setup 6 not found. Install it (winget install JRSoftware.InnoSetup) or pass -Iscc <path to ISCC.exe>.' }
    & $Iscc /Q "/DAppVersion=$version" "/DSourceDir=$app" installer\NetMonitor.iss
    if ($LASTEXITCODE) { throw 'Installer build failed.' }

    Get-ChildItem $release -File | ForEach-Object {
        '{0}  {1:N1} MB  SHA-256 {2}' -f $_.Name, ($_.Length / 1MB), (Get-FileHash $_.FullName).Hash
    }
}
