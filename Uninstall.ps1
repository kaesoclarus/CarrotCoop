<#
.SYNOPSIS
  Removes CarrotCoop and BepInEx from Quadrillion Carrots. Normally started by double-clicking "Uninstall CarrotCoop".

  If you last joined someone's game, your own world save is put back first (CarrotCoop normally does that the next
  time the game starts, which won't happen once it's uninstalled). Your saves and CarrotCoop's save backups are kept.
#>
param([string] $GameDir, [switch] $NoPause, [switch] $Yes)

$ErrorActionPreference = 'Stop'
function Say([string] $msg, [string] $color = 'White') { Write-Host $msg -ForegroundColor $color }
function Pause-End { if (-not $NoPause) { Write-Host ''; Read-Host 'Press Enter to close this window' | Out-Null } }

function Find-Game {
    $steam = (Get-ItemProperty 'HKCU:\Software\Valve\Steam' -ErrorAction SilentlyContinue).SteamPath
    if (-not $steam) { return @() }
    $libs = @($steam)
    $vdf = Join-Path $steam 'steamapps\libraryfolders.vdf'
    if (Test-Path $vdf) {
        $libs += Select-String -Path $vdf -Pattern '"path"\s+"([^"]+)"' | ForEach-Object { $_.Matches[0].Groups[1].Value -replace '\\\\', '\' }
    }
    $found = @()
    foreach ($lib in $libs | Select-Object -Unique) {
        foreach ($name in 'Quadrillion Carrots', 'Quadrillion Carrots Demo') {
            $p = Join-Path $lib "steamapps\common\$name"
            if (Test-Path (Join-Path $p 'BepInEx')) { $found += $p }
        }
    }
    return $found
}

try {
    Say "CarrotCoop uninstaller`n" 'Cyan'
    $games = if ($GameDir) { @($GameDir) } else { @(Find-Game) }
    if ($games.Count -eq 0) { Say "CarrotCoop doesn't seem to be installed (no BepInEx folder in the game)."; Pause-End; exit 0 }

    while (Get-Process -Name 'Quadrillion_Carrots*' -ErrorAction SilentlyContinue) {
        Say "Quadrillion Carrots is running. Close the game, then press Enter here." 'Yellow'
        Read-Host | Out-Null
    }

    foreach ($g in $games) {
        Say "Game: $g"
        if (-not $Yes) {
            $a = Read-Host "Remove CarrotCoop and BepInEx from this game? (y/n)"
            if ($a -notmatch '^[yY]') { Say "Skipped."; continue }
        }

        # Put the player's own save back if they last joined someone (the mod won't be there to do it any more).
        $gameName = Split-Path $g -Leaf
        $localLow = Join-Path $env:USERPROFILE 'AppData\LocalLow'
        $dataDir = Get-ChildItem $localLow -Directory -ErrorAction SilentlyContinue |
                   ForEach-Object { Join-Path $_.FullName $gameName } | Where-Object { Test-Path $_ } | Select-Object -First 1
        if ($dataDir) {
            $ours = Join-Path $dataDir 'CarrotCoop'
            $marker = Join-Path $ours 'joined-as-guest.txt'
            $solo = Join-Path $ours 'your-own-World.bin'
            $world = Join-Path $dataDir 'Game\World.bin'
            if ((Test-Path $marker) -and (Test-Path $solo)) {
                if (Test-Path $world) { Copy-Item $world (Join-Path $ours ("last-coop-World-" + (Get-Date -Format 'yyyyMMdd-HHmmss') + ".bin")) -Force }
                Copy-Item $solo $world -Force
                Remove-Item $marker -Force
                Say "Put your own world save back (you had joined someone's game)." 'Green'
            }
        }

        foreach ($f in 'winhttp.dll', 'doorstop_config.ini', '.doorstop_version', 'changelog.txt') {
            $p = Join-Path $g $f
            if (Test-Path $p) { Remove-Item $p -Force }
        }
        foreach ($d in 'BepInEx', 'dotnet') {
            $p = Join-Path $g $d
            if (Test-Path $p) { Remove-Item $p -Recurse -Force }
        }
        Say "Removed. The game is back to normal." 'Green'
    }
    Say "`nYour saves are untouched. CarrotCoop's save backups stay in AppData\LocalLow\...\CarrotCoop (safe to delete)."
}
catch {
    Say "`nSomething went wrong: $($_.Exception.Message)" 'Red'
    Pause-End
    exit 1
}
Pause-End
