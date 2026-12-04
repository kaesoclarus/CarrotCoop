<#
.SYNOPSIS
  Installs (or updates) CarrotCoop for Quadrillion Carrots. Normally started by double-clicking "Install CarrotCoop".

  First install: copies BepInEx into the game and generates the files it needs from your copy of the game (a few
  minutes). Later runs (a new CarrotCoop version) just copy the new mod in a few seconds, unless the game itself has
  updated, in which case those files are regenerated.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\Install.ps1
  powershell -ExecutionPolicy Bypass -File .\Install.ps1 -GameDir "E:\Steam\steamapps\common\Quadrillion Carrots"
#>
param([string] $GameDir, [switch] $NoPause)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$log = Join-Path $root 'install-log.txt'
try { Start-Transcript -Path $log -Force | Out-Null } catch { }

function Say([string] $msg, [string] $color = 'White') { Write-Host $msg -ForegroundColor $color }
function Pause-End { if (-not $NoPause) { Write-Host ''; Read-Host 'Press Enter to close this window' | Out-Null } }

function Find-Game {
    $steam = (Get-ItemProperty 'HKCU:\Software\Valve\Steam' -ErrorAction SilentlyContinue).SteamPath
    if (-not $steam) { return $null }
    $libs = @($steam)
    $vdf = Join-Path $steam 'steamapps\libraryfolders.vdf'
    if (Test-Path $vdf) {
        $libs += Select-String -Path $vdf -Pattern '"path"\s+"([^"]+)"' | ForEach-Object { $_.Matches[0].Groups[1].Value -replace '\\\\', '\' }
    }
    # Prefer the full game over the demo when both are installed.
    foreach ($name in 'Quadrillion Carrots', 'Quadrillion Carrots Demo') {
        foreach ($lib in $libs | Select-Object -Unique) {
            $p = Join-Path $lib "steamapps\common\$name"
            if (Test-Path (Join-Path $p 'GameAssembly.dll')) { return $p }
        }
    }
    return $null
}

function Ask-GameFolder {
    Add-Type -AssemblyName System.Windows.Forms
    $dlg = New-Object System.Windows.Forms.FolderBrowserDialog
    $dlg.Description = 'Pick the Quadrillion Carrots game folder (the one with GameAssembly.dll in it). In Steam: right-click the game > Manage > Browse local files shows it.'
    $dlg.ShowNewFolderButton = $false
    if ($dlg.ShowDialog() -ne [System.Windows.Forms.DialogResult]::OK) { return $null }
    return $dlg.SelectedPath
}

try {
    Say "CarrotCoop installer`n" 'Cyan'

    # Files downloaded from the internet are flagged by Windows; unflag ours so nothing gets blocked.
    Get-ChildItem $root -Recurse -File | Unblock-File -ErrorAction SilentlyContinue

    $plugin = Join-Path $root 'CarrotCoop.dll'
    if (-not (Test-Path $plugin) -or -not (Test-Path (Join-Path $root 'Setup-Interop.ps1'))) {
        throw "Some CarrotCoop files are missing. Make sure you extracted the whole zip (right-click it > Extract All) and run the installer from the extracted folder."
    }

    # Which game?
    if (-not $GameDir) { $GameDir = Find-Game }
    if (-not $GameDir) {
        Say "Couldn't find Quadrillion Carrots automatically. A window will ask for the game folder." 'Yellow'
        $GameDir = Ask-GameFolder
    }
    if (-not $GameDir) { throw "No game folder chosen." }
    if (-not (Test-Path (Join-Path $GameDir 'GameAssembly.dll'))) {
        throw "'$GameDir' doesn't look like the Quadrillion Carrots folder (no GameAssembly.dll in it)."
    }
    Say "Game: $GameDir"

    # The game must be closed (it locks the files we replace).
    while (Get-Process -Name 'Quadrillion_Carrots*' -ErrorAction SilentlyContinue) {
        Say "`nQuadrillion Carrots is running. Close the game, then press Enter here." 'Yellow'
        Read-Host | Out-Null
    }

    $bep = Join-Path $GameDir 'BepInEx'
    $interop = Join-Path $bep 'interop'
    $stamp = Join-Path $interop 'carrotcoop-gameassembly.sha256'
    $hash = (Get-FileHash (Join-Path $GameDir 'GameAssembly.dll') -Algorithm SHA256).Hash
    $upToDate = (Test-Path (Join-Path $bep 'core')) -and (Test-Path $stamp) -and ((Get-Content $stamp -Raw).Trim() -eq $hash)

    if ($upToDate) {
        Say "`nCarrotCoop is already set up for this version of the game: updating the mod only."
        $dest = Join-Path $bep 'plugins\CarrotCoop'
        New-Item -ItemType Directory -Force $dest | Out-Null
        Copy-Item $plugin $dest -Force
    } else {
        Say "`nSetting up. This takes a few minutes (it reads your copy of the game). Don't close this window." 'Cyan'
        & (Join-Path $root 'Setup-Interop.ps1') -GameDir $GameDir -BepInExSource (Join-Path $root 'bepinex') -PluginDll $plugin
    }

    # The updater: checks for a newer CarrotCoop each time the game starts (Updates/AutoUpdate in its config).
    $patchers = Join-Path $bep 'patchers\CarrotCoop'
    New-Item -ItemType Directory -Force $patchers | Out-Null
    Copy-Item (Join-Path $root 'CarrotCoop.Updater.dll') $patchers -Force

    # The setup tools, so the updater can redo the interop step by itself after a game update.
    $toolsDest = Join-Path $bep 'CarrotCoop-tools'
    foreach ($t in 'Cpp2IL\Cpp2IL.exe', 'InteropGen\InteropGen.exe') {
        $dest = Join-Path $toolsDest $t
        New-Item -ItemType Directory -Force (Split-Path $dest) | Out-Null
        Copy-Item (Join-Path $root "tools\$t") $dest -Force
    }

    Say "`nDone! CarrotCoop is installed." 'Green'
    Say "Start the game from Steam as usual. Friends with CarrotCoop can join you from their Steam friends list,"
    Say "and you can join theirs. See 'START HERE.txt' for how to play."
}
catch {
    Say "`nSomething went wrong:" 'Red'
    Say "  $($_.Exception.Message)" 'Red'
    Say "`nIf you can't fix it, send '$log' to whoever gave you CarrotCoop." 'Yellow'
    try { Stop-Transcript | Out-Null } catch { }
    Pause-End
    exit 1
}
try { Stop-Transcript | Out-Null } catch { }
Pause-End
