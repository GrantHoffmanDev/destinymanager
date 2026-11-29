# Builds the portable Destiny Manager package:
#   Release\DestinyManager\      <- copy this folder to any Windows 10/11 PC and run DestinyManager.exe
#   Release\DestinyManager.zip   <- the same folder, zipped for moving between PCs
#
# Usage (from the project folder):  powershell -ExecutionPolicy Bypass -File .\package.ps1
# Add -IncludeMyData to copy your saved builds, settings, tab order and meta list into the package.

param([switch]$IncludeMyData)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$out = Join-Path $root 'Release\DestinyManager'
$zip = Join-Path $root 'Release\DestinyManager.zip'

# dotnet may not be on PATH in a fresh shell
$env:Path = [Environment]::GetEnvironmentVariable('Path', 'Machine') + ';' + [Environment]::GetEnvironmentVariable('Path', 'User')
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'

# Keep the existing package's Data folder (sign-in, settings, saved builds) across rebuilds.
$dataBackup = $null
if (Test-Path (Join-Path $out 'Data')) {
    $dataBackup = Join-Path ([IO.Path]::GetTempPath()) ("dm-data-" + [guid]::NewGuid())
    Move-Item (Join-Path $out 'Data') $dataBackup
}
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
dotnet publish (Join-Path $root 'src\DestinyManager.App') -c Release -o $out -nologo -v q
if ($LASTEXITCODE -ne 0) {
    if ($dataBackup) { Write-Warning "Publish failed. Your package data was kept at $dataBackup" }
    throw 'Publish failed.'
}
if ($dataBackup) { Move-Item $dataBackup (Join-Path $out 'Data') }

# Developer-only files the app doesn't need
Get-ChildItem $out -File | Where-Object { $_.Extension -in '.pdb', '.xml' } | Remove-Item -Force

if (-not (Test-Path (Join-Path $out '.env'))) {
    Write-Warning 'No .env next to the exe: copy your .env (Bungie API key and OAuth details) into the folder before using it.'
}

# Portable mode: settings and saved builds live in .\Data next to the exe
Set-Content -Path (Join-Path $out 'portable.txt') -Encoding utf8 -Value @'
This file turns on portable mode: Destiny Manager keeps its settings, saved builds and
downloaded game data in the "Data" folder next to DestinyManager.exe, so the whole folder
can be copied to another PC. Delete this file to store data in %LOCALAPPDATA%\DestinyManager instead.
'@

Set-Content -Path (Join-Path $out 'READ ME FIRST.txt') -Encoding utf8 -Value @'
DESTINY MANAGER (portable)

1. Double-click DestinyManager.exe. Nothing needs to be installed.
2. Click "Sign in with Bungie" and sign in with your Destiny account.
   (Your sign-in is encrypted for this Windows user on this PC, so on a new PC you sign in once.)
3. Start on the "Start here" tab.

Moving to another PC: copy this whole folder (or DestinyManager.zip) and run DestinyManager.exe.
Your saved builds and settings come with it (they're in the Data folder).

Needs: Windows 10 or 11 (64-bit). The sign-in window uses Microsoft Edge WebView2, which is
already part of Windows 11 and up-to-date Windows 10. If it's missing, use
"Sign in with my browser instead".

Keep this folder private: the .env file holds the app's Bungie API key and client secret.
'@

if ($IncludeMyData) {
    $src = Join-Path $env:LOCALAPPDATA 'DestinyManager'
    $dst = Join-Path $out 'Data'
    New-Item -ItemType Directory -Force $dst | Out-Null
    foreach ($f in 'builds.json', 'settings.json', 'meta-weapons.txt') {
        $p = Join-Path $src $f
        # Only fill in what the package doesn't have yet, so changes made in the portable app aren't overwritten.
        if ((Test-Path $p) -and -not (Test-Path (Join-Path $dst $f))) { Copy-Item $p $dst }
    }
    # Sign-in tokens are deliberately not copied: they only decrypt for this Windows user on this PC.
}

# The zip is for sharing/moving: never include sign-in tokens, the sign-in browser's cookies,
# or caches the app re-downloads by itself. Only saved builds, settings and the meta list go in.
if (Test-Path $zip) { Remove-Item $zip -Force }
$stage = Join-Path ([IO.Path]::GetTempPath()) ("dm-zip-" + [guid]::NewGuid())
$stageApp = Join-Path $stage 'DestinyManager'
New-Item -ItemType Directory -Force $stageApp | Out-Null
Get-ChildItem $out -File | Copy-Item -Destination $stageApp
if (Test-Path (Join-Path $out 'Data')) {
    New-Item -ItemType Directory -Force (Join-Path $stageApp 'Data') | Out-Null
    foreach ($f in 'builds.json', 'settings.json', 'meta-weapons.txt') {
        $p = Join-Path $out "Data\$f"
        if (Test-Path $p) { Copy-Item $p (Join-Path $stageApp 'Data') }
    }
}
Compress-Archive -Path $stageApp -DestinationPath $zip

# A clean copy to give friends (or attach to a GitHub Release): the app only. No .env, so it uses
# the built-in Public Bungie registration (no secret), and none of your saved builds or settings.
$friendsZip = Join-Path $root 'Release\DestinyManager-for-friends.zip'
if (Test-Path $friendsZip) { Remove-Item $friendsZip -Force }
Remove-Item (Join-Path $stageApp 'Data') -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item (Join-Path $stageApp '.env') -Force -ErrorAction SilentlyContinue
Set-Content -Path (Join-Path $stageApp 'READ ME FIRST.txt') -Encoding utf8 -Value @'
DESTINY MANAGER (portable)

1. Double-click DestinyManager.exe. Nothing needs to be installed.
2. Click "Sign in with Bungie" and sign in with your own Destiny account.
   The app only sees and changes YOUR characters and vault.
3. Start on the "Start here" tab.

Bungie sign-ins for this app last about an hour. When yours runs out, the Bungie window
pops up again; it usually closes by itself or needs one click.

Your settings and saved builds stay in the "Data" folder next to the exe.

Needs: Windows 10 or 11 (64-bit). The sign-in window uses Microsoft Edge WebView2, which is
already part of Windows 11 and up-to-date Windows 10. If it's missing, use
"Sign in with my browser instead".
'@
Compress-Archive -Path $stageApp -DestinationPath $friendsZip
Remove-Item $stage -Recurse -Force

Write-Host "Package ready: $out"
Write-Host "Zip (no sign-in or cookies inside):"
Add-Type -AssemblyName System.IO.Compression.FileSystem
$z = [IO.Compression.ZipFile]::OpenRead($zip)
$z.Entries | ForEach-Object { '  {0,-40} {1,8:N1} MB' -f $_.FullName, ($_.Length / 1MB) }
$z.Dispose()
'  {0,-40} {1,8:N1} MB (compressed)' -f 'DestinyManager.zip', ((Get-Item $zip).Length / 1MB)
Write-Host "Friends zip (app only, none of your data):"
$z = [IO.Compression.ZipFile]::OpenRead($friendsZip)
$z.Entries | ForEach-Object { '  {0,-40} {1,8:N1} MB' -f $_.FullName, ($_.Length / 1MB) }
$z.Dispose()
'  {0,-40} {1,8:N1} MB (compressed)' -f 'DestinyManager-for-friends.zip', ((Get-Item $friendsZip).Length / 1MB)
