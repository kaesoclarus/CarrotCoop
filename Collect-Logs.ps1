<#
.SYNOPSIS
  Gathers everything needed to look into a CarrotCoop problem into one zip on your desktop.

  Includes: the mod's log (BepInEx\LogOutput.log), the game's own log (Player.log and the previous one), and your
  CarrotCoop / BepInEx settings. No save files.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\Collect-Logs.ps1
  powershell -ExecutionPolicy Bypass -File .\Collect-Logs.ps1 -GameDir "E:\Steam\steamapps\common\Quadrillion Carrots"
#>
param([string] $GameDir, [switch] $NoPause)

$ErrorActionPreference = 'Stop'

function Find-Game {
    $steam = (Get-ItemProperty 'HKCU:\Software\Valve\Steam' -ErrorAction SilentlyContinue).SteamPath
    if (-not $steam) { return $null }
    $libs = @($steam)
    $vdf = Join-Path $steam 'steamapps\libraryfolders.vdf'
    if (Test-Path $vdf) {
        $libs += Select-String -Path $vdf -Pattern '"path"\s+"([^"]+)"' | ForEach-Object { $_.Matches[0].Groups[1].Value -replace '\\\\', '\' }
    }
    foreach ($lib in $libs | Select-Object -Unique) {
        foreach ($name in 'Quadrillion Carrots', 'Quadrillion Carrots Demo') {
            $p = Join-Path $lib "steamapps\common\$name"
            if (Test-Path (Join-Path $p 'BepInEx')) { return $p }
        }
    }
    return $null
}

if (-not $GameDir) { $GameDir = Find-Game }
if (-not $GameDir) { throw "Couldn't find the game with CarrotCoop installed. Run again with -GameDir `"<path to the game folder>`"." }

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$stage = Join-Path $env:TEMP "CarrotCoop-logs-$stamp"
New-Item -ItemType Directory -Force $stage | Out-Null

$found = @()
function Add-File([string] $path, [string] $as) {
    if (Test-Path $path) { Copy-Item $path (Join-Path $stage $as); $script:found += $as }
}

Add-File (Join-Path $GameDir 'BepInEx\LogOutput.log') 'LogOutput.log'
Add-File (Join-Path $GameDir 'BepInEx\config\local.carrotcoop.cfg') 'local.carrotcoop.cfg'
Add-File (Join-Path $GameDir 'BepInEx\config\BepInEx.cfg') 'BepInEx.cfg'

# The game's own Unity log lives in LocalLow\<company>\<game name>.
$gameName = Split-Path $GameDir -Leaf
$localLow = Join-Path $env:USERPROFILE 'AppData\LocalLow'
$dataDir = Get-ChildItem $localLow -Directory -ErrorAction SilentlyContinue |
           ForEach-Object { Join-Path $_.FullName $gameName } | Where-Object { Test-Path $_ } | Select-Object -First 1
if ($dataDir) {
    Add-File (Join-Path $dataDir 'Player.log') 'Player.log'
    Add-File (Join-Path $dataDir 'Player-prev.log') 'Player-prev.log'
    $ours = Join-Path $dataDir 'CarrotCoop'
    if (Test-Path $ours) {
        Get-ChildItem $ours | Select-Object Name, Length, LastWriteTime | Format-Table -AutoSize | Out-String |
            Set-Content (Join-Path $stage 'carrotcoop-save-folder.txt')
        $found += 'carrotcoop-save-folder.txt'
    }
}

"Game folder: $GameDir`r`nCollected: $(Get-Date -Format u)`r`nGame running: $([bool](Get-Process 'Quadrillion*' -ErrorAction SilentlyContinue))" |
    Set-Content (Join-Path $stage 'info.txt')

$zip = Join-Path ([Environment]::GetFolderPath('Desktop')) "CarrotCoop-logs-$stamp.zip"
Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip -Force
Remove-Item $stage -Recurse -Force
Write-Host "Saved $zip" -ForegroundColor Green
Write-Host ("Contains: " + ($found -join ', '))
Write-Host "`nSend that zip file (it's on your desktop) to whoever is helping you with CarrotCoop."
if (-not $NoPause) {
    Start-Process explorer.exe "/select,`"$zip`""
    Read-Host "`nPress Enter to close this window" | Out-Null
}
