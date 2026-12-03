<#
.SYNOPSIS
  Dev check for game updates: does the game still have everything CarrotCoop uses?

.DESCRIPTION
  Builds the mod (without installing it) and the CompatCheck tool, then checks every game type, method and field
  the mod uses against the game's BepInEx\interop folder. Lists what's missing or changed, grouped by the mod
  feature that needs it, with suggestions for what it became. Run Install.ps1 (or Setup-Interop.ps1) for the new
  game version first, so the interop folder describes it.

.EXAMPLE
  .\Check-Compat.ps1                                   # the full game if installed, else the demo
  .\Check-Compat.ps1 -GameDir "E:\Steam\steamapps\common\Quadrillion Carrots"
  .\Check-Compat.ps1 -Dll .\dist\CarrotCoop.dll        # check an already built DLL instead
#>
param([string] $GameDir, [string] $Dll)

$ErrorActionPreference = 'Stop'

if (-not $GameDir) {
    $steam = (Get-ItemProperty 'HKCU:\Software\Valve\Steam' -ErrorAction SilentlyContinue).SteamPath
    $libs = @($steam)
    $vdf = Join-Path "$steam" 'steamapps\libraryfolders.vdf'
    if ($steam -and (Test-Path $vdf)) {
        $libs += Select-String -Path $vdf -Pattern '"path"\s+"([^"]+)"' | ForEach-Object { $_.Matches[0].Groups[1].Value -replace '\\', '\' }
    }
    :find foreach ($name in 'Quadrillion Carrots', 'Quadrillion Carrots Demo') {
        foreach ($lib in $libs | Where-Object { $_ } | Select-Object -Unique) {
            $p = Join-Path $lib "steamapps\common\$name"
            if (Test-Path (Join-Path $p 'GameAssembly.dll')) { $GameDir = $p; break find }
        }
    }
    if (-not $GameDir) { throw "Couldn't find the game; pass -GameDir." }
}
$GameDir = [IO.Path]::GetFullPath($GameDir)
$interop = Join-Path $GameDir 'BepInEx\interop'
if (-not (Test-Path (Join-Path $interop 'Assembly-CSharp.dll'))) {
    throw "No interop files in $interop. Run Install.ps1 for this game first (and launch the game once if it asks)."
}
Write-Host "Game: $GameDir"

if (-not $Dll) {
    # CoreBuild: compile only, skip the step that copies the DLL into the game.
    dotnet build (Join-Path $PSScriptRoot 'CarrotCoop') -c Release -t:Restore,CoreBuild "-p:GameDir=$GameDir" -v q -nologo |
        Select-String -Pattern ' error |Build succeeded'
    if ($LASTEXITCODE -ne 0) {
        Write-Host 'The mod does not compile against this game version: the errors above name what changed.' -ForegroundColor Yellow
        Write-Host 'Checking the last good build instead.' -ForegroundColor Yellow
    }
    $Dll = Join-Path $PSScriptRoot 'CarrotCoop\bin\Release\net6.0\CarrotCoop.dll'
}

$tool = Join-Path $PSScriptRoot 'CompatCheck'
dotnet build $tool -c Release "-p:BepInExDir=$(Join-Path $GameDir 'BepInEx')" -v q -nologo | Select-String -Pattern ' error '
& (Join-Path $tool 'bin\Release\net8.0\CompatCheck.exe') $Dll $interop
exit $LASTEXITCODE
