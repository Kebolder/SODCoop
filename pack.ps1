# Builds the ready zip for players: BepInEx 6 (IL2CPP) + the mod. It is unpacked into the game folder (Steam or GOG) over
# a clean install, after that the game can be started.
#
#   powershell -ExecutionPolicy Bypass -File pack.ps1
#   powershell -ExecutionPolicy Bypass -File pack.ps1 -Cheats        # with cheats on (for tests)
#   powershell -ExecutionPolicy Bypass -File pack.ps1 -R2            # only the mod, for "Import local mod" in r2modman
#
# BepInEx is taken from a game copy that already has it ("Shadows of Doubt 3" by default): only the files of BepInEx itself, without
# generated interop, cache, logs and personal settings. The script does not touch the main game install and copies nothing into the game.
param(
    [string]$BepInExFrom = "C:\SODMP\Shadows of Doubt 3",
    [string]$OutDir = (Join-Path $PSScriptRoot "dist"),
    [switch]$Cheats,
    [switch]$R2
)
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.IO.Compression.FileSystem

$src = Join-Path $PSScriptRoot "SODCoop\Plugin.cs"
$m = Select-String -Path $src -Pattern 'ModVersion = "([^"]+)"' | Select-Object -First 1
if ($m -eq $null) { throw "ModVersion not found in $src" }
$version = $m.Matches[0].Groups[1].Value
Write-Host "SodCoop $version"

# Release build without PostBuild (that one copies the dll into the game folders, the main install included)
$noCopy = Join-Path $env:TEMP "sodcoop_nocopy.targets"
Set-Content -Path $noCopy -Value '<Project><Target Name="PostBuild" /></Project>' -Encoding ASCII
& dotnet build (Join-Path $PSScriptRoot "SODCoop\SODCoop.csproj") -c Release -nologo -v:m "-p:CustomAfterMicrosoftCommonTargets=$noCopy" "-p:GameDir=$($BepInExFrom.TrimEnd('\'))"
if ($LASTEXITCODE -ne 0) { throw "build failed" }
$bin = Join-Path $PSScriptRoot "SODCoop\bin\Release\net6.0"

if ($R2) {
    $stage = Join-Path $OutDir "stage"
    if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $stage | Out-Null
    Copy-Item (Join-Path $bin "SODCoop.dll"), (Join-Path $bin "LiteNetLib.dll") $stage # no folder: Compress-Archive writes "\" into the zip, r2modman sorts loose dlls into plugins itself
    Copy-Item (Join-Path $PSScriptRoot "README.md"), (Join-Path $PSScriptRoot "LICENSE.txt") $stage
    $manifest = [ordered]@{
        name = "SodCoop"; version_number = $version; website_url = "https://github.com/Kebolder/SODCoop"
        description = "Co-op for 2-4 players. Everybody needs the same version. Fork of SODCoop by GhostW1ng."; dependencies = @("BepInEx-BepInExPack_IL2CPP-6.0.788")
    } | ConvertTo-Json
    [System.IO.File]::WriteAllText((Join-Path $stage "manifest.json"), $manifest) # no BOM: r2modman could not read it
    Add-Type -AssemblyName System.Drawing
    $bmp = New-Object System.Drawing.Bitmap 256, 256
    $g = [System.Drawing.Graphics]::FromImage($bmp); $g.Clear([System.Drawing.Color]::FromArgb(24, 26, 38)); $g.TextRenderingHint = "AntiAlias"
    $mid = New-Object System.Drawing.StringFormat; $mid.Alignment = "Center"; $mid.LineAlignment = "Center"
    $g.DrawString("SoD`nCO-OP", (New-Object System.Drawing.Font "Arial", 44, ([System.Drawing.FontStyle]::Bold)), [System.Drawing.Brushes]::Gold, (New-Object System.Drawing.RectangleF 0, 0, 256, 256), $mid)
    $bmp.Save((Join-Path $stage "icon.png"), [System.Drawing.Imaging.ImageFormat]::Png); $g.Dispose(); $bmp.Dispose()
    $zip = Join-Path $OutDir "Kebolder-SodCoop-$version.zip" # r2modman takes the author from the file name: Author-Name-Version
    Compress-Archive -Path (Join-Path $stage "*") -DestinationPath $zip -Force
    Remove-Item $stage -Recurse -Force
    Write-Host "Done: $zip"
    return
}

# BepInEx: check that it is the right version
$bepLog = Join-Path $BepInExFrom "BepInEx\LogOutput.log"
if (Test-Path $bepLog) {
    $first = Get-Content $bepLog -TotalCount 1
    if ($first -notmatch "6\.0\.0-be\.788") { Write-Warning "BepInEx in $BepInExFrom is not be.788: $first" }
}
foreach ($f in "winhttp.dll", "doorstop_config.ini", ".doorstop_version", "dotnet", "BepInEx\core") {
    if (-not (Test-Path (Join-Path $BepInExFrom $f))) { throw "missing $f in $BepInExFrom" }
}

$stage = Join-Path $OutDir "stage"
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force -Path $stage | Out-Null

foreach ($f in "winhttp.dll", "doorstop_config.ini", ".doorstop_version") { Copy-Item (Join-Path $BepInExFrom $f) $stage }
Copy-Item (Join-Path $BepInExFrom "dotnet") (Join-Path $stage "dotnet") -Recurse
New-Item -ItemType Directory -Force -Path (Join-Path $stage "BepInEx\plugins"), (Join-Path $stage "BepInEx\config") | Out-Null
Copy-Item (Join-Path $BepInExFrom "BepInEx\core") (Join-Path $stage "BepInEx\core") -Recurse
# Unity base libraries, already unpacked: without them BepInEx downloads them at the first start, and for some players that
# download crashes the game. The zip with the same libraries is left out: an archive inside the archive sends the file to quarantine on Nexus,
# and with an empty UnityBaseLibrariesSource (see BepInEx.cfg below) BepInEx takes the unpacked dlls and downloads nothing.
$unityLibs = Join-Path $BepInExFrom "BepInEx\unity-libs"
if (Test-Path $unityLibs) {
    Copy-Item $unityLibs (Join-Path $stage "BepInEx\unity-libs") -Recurse
    Get-ChildItem (Join-Path $stage "BepInEx\unity-libs") -Filter *.zip | Remove-Item -Force
}
if (-not (Test-Path (Join-Path $stage "BepInEx\unity-libs\UnityEngine.CoreModule.dll"))) { throw "missing unpacked Unity base libraries in $unityLibs" }

Copy-Item (Join-Path $bin "SODCoop.dll"), (Join-Path $bin "LiteNetLib.dll") (Join-Path $stage "BepInEx\plugins")

# BepInEx settings: no console window, the log goes to disk at once (so the last lines are there after a crash)
@"
[Logging.Console]
Enabled = false

[Logging.Disk]
InstantFlushing = true

[IL2CPP]
UnityBaseLibrariesSource =
"@ | Set-Content -Path (Join-Path $stage "BepInEx\config\BepInEx.cfg") -Encoding UTF8

# mod settings: cheats are off in the mod by default; for testers (-Cheats) they are turned on (the mod adds the rest itself)
if ($Cheats) {
@"
[Cheats]
Hotkeys = true
MenuKey = F2
"@ | Set-Content -Path (Join-Path $stage "BepInEx\config\com.flyingfrogs.sodcoop.cfg") -Encoding UTF8
}

@"
SodCoop $version - co-op for Shadows of Doubt

1. Open the game folder. Steam: right-click the game -> Manage -> Browse local files.
2. Extract EVERYTHING from this archive into that folder (next to "Shadows of Doubt.exe").
3. Start the game. The first start takes longer (1-3 minutes): BepInEx prepares files for your game version.
4. The main menu now has "Multiplayer" and "Character" buttons.
All players need the same mod version ($version).
Uninstall: delete the BepInEx and dotnet folders and the winhttp.dll, doorstop_config.ini, .doorstop_version files.

Logs for bug reports: BepInEx\LogOutput.log, BepInEx\UnityErrors.log
"@ | Set-Content -Path (Join-Path $stage "SodCoop_README.txt") -Encoding UTF8

@"
Third-party components:
- BepInEx 6.0.0-be.788 (IL2CPP): LGPL-2.1, https://github.com/BepInEx/BepInEx (BepInEx\core, winhttp.dll, doorstop_config.ini, dotnet)
- LiteNetLib: MIT, https://github.com/RevenantX/LiteNetLib (BepInEx\plugins\LiteNetLib.dll)
"@ | Set-Content -Path (Join-Path $stage "SodCoop_THIRD_PARTY.txt") -Encoding UTF8

$zip = Join-Path $OutDir ("SodCoop-" + $version + $(if ($Cheats) { "-cheats" } else { "" }) + ".zip")
if (Test-Path $zip) { Remove-Item $zip -Force }
[System.IO.Compression.ZipFile]::CreateFromDirectory($stage, $zip, [System.IO.Compression.CompressionLevel]::Optimal, $false)
Remove-Item $stage -Recurse -Force
$size = [math]::Round((Get-Item $zip).Length / 1MB, 1)
Write-Host "Done: $zip ($size MB)"
