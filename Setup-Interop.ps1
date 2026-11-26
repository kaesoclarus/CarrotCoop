<#
.SYNOPSIS
  Sets up BepInEx modding for a Quadrillion Carrots install (demo or full game) whose Unity version is too new
  for BepInEx's bundled Cpp2IL: generates the interop assemblies with the Cpp2IL nightly + InteropGen.

.EXAMPLE
  .\Setup-Interop.ps1 -GameDir "D:\SteamLibrary\steamapps\common\Quadrillion Carrots"
  Then build the mod against it:
  dotnet build CarrotCoop -c Release -p:GameDir="D:\SteamLibrary\steamapps\common\Quadrillion Carrots"
#>
param(
    [Parameter(Mandatory)] [string] $GameDir,
    # Where to copy BepInEx from if the target doesn't have it yet: a modded game folder, or the
    # "bepinex" folder of a CarrotCoop friend package.
    [string] $BepInExSource = "D:\SteamLibrary\steamapps\common\Quadrillion Carrots Demo",
    # Optional: CarrotCoop.dll to install into BepInEx\plugins\CarrotCoop.
    [string] $PluginDll
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$cpp2il = Join-Path $root 'tools\Cpp2IL\Cpp2IL.exe'
$interopGen = Join-Path $root 'InteropGen'
# Prebuilt, self-contained InteropGen (no .NET install needed). Without it, it's built from source with the .NET SDK.
$genExe = Join-Path $root 'tools\InteropGen\InteropGen.exe'
$useExe = Test-Path $genExe

function Step($msg) { Write-Host "`n== $msg" -ForegroundColor Cyan }

if (-not (Test-Path $GameDir)) { throw "Game folder not found: $GameDir" }
if (-not (Test-Path $cpp2il)) { throw "Cpp2IL nightly not found at $cpp2il" }
if (-not $useExe -and (-not (Get-Command dotnet -ErrorAction SilentlyContinue) -or -not (dotnet --list-sdks))) {
    throw "The .NET SDK (version 8 or newer) is needed. Install it from https://dotnet.microsoft.com/download and run this again."
}

$exe = Get-ChildItem $GameDir -Filter *.exe | Where-Object { $_.Name -notmatch 'UnityCrashHandler' } | Select-Object -First 1
if (-not $exe) { throw "No game .exe in $GameDir" }
$exeName = $exe.BaseName
$gameAssembly = Join-Path $GameDir 'GameAssembly.dll'
$bep = Join-Path $GameDir 'BepInEx'

if (Get-Process -Name $exeName -ErrorAction SilentlyContinue) { throw "$exeName is running. Close the game first." }

$unityVersion = (Get-Item (Join-Path $GameDir 'UnityPlayer.dll')).VersionInfo.ProductVersion
Write-Host "Game: $exeName   Unity: $unityVersion"

# --- 1. BepInEx -------------------------------------------------------------------------------
if (-not (Test-Path (Join-Path $bep 'core'))) {
    Step "Copying BepInEx from $BepInExSource"
    $srcBep = Join-Path $BepInExSource 'BepInEx'
    foreach ($f in 'winhttp.dll', 'doorstop_config.ini', '.doorstop_version', 'changelog.txt') {
        $p = Join-Path $BepInExSource $f
        if (Test-Path $p) { Copy-Item $p $GameDir -Force }
    }
    Copy-Item (Join-Path $BepInExSource 'dotnet') $GameDir -Recurse -Force
    New-Item -ItemType Directory -Force $bep | Out-Null
    foreach ($d in 'core', 'config', 'patchers') { Copy-Item (Join-Path $srcBep $d) $bep -Recurse -Force }

    # Unity base libraries are tied to the Unity version; only reuse them if it matches.
    $srcPlayer = Join-Path $BepInExSource 'UnityPlayer.dll'
    $srcVersionFile = Join-Path $BepInExSource 'unity-version.txt'
    $srcUnity = if (Test-Path $srcPlayer) { (Get-Item $srcPlayer).VersionInfo.ProductVersion }
                elseif (Test-Path $srcVersionFile) { (Get-Content $srcVersionFile -Raw).Trim() } else { '' }
    if ($srcUnity -eq $unityVersion) { Copy-Item (Join-Path $srcBep 'unity-libs') $bep -Recurse -Force }
    else { Write-Warning "Unity version differs ($srcUnity vs $unityVersion): unity-libs not copied. Launch the game once so BepInEx downloads them, close it, then rerun this script." }
}

# Settings this setup relies on (see the CarrotCoop notes).
$cfg = Join-Path $bep 'config\BepInEx.cfg'
if (Test-Path $cfg) {
    $c = [IO.File]::ReadAllText($cfg)
    $c = $c -replace 'UpdateInteropAssemblies = true', 'UpdateInteropAssemblies = false' `
            -replace 'UnityLogListening = true', 'UnityLogListening = false' `
            -replace 'InstantFlushing = false', 'InstantFlushing = true'
    [IO.File]::WriteAllText($cfg, $c)
}

# --- 2. Dummy assemblies with the Cpp2IL nightly ------------------------------------------------
$work = Join-Path $root ("work\" + $exeName)
$dummy = Join-Path $work 'dummy'
$stage = Join-Path $work 'interop_staging'
Remove-Item $dummy, $stage -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $dummy, $stage | Out-Null

Step "Running Cpp2IL (a few minutes)"
Push-Location (Split-Path $cpp2il)
try {
    # attributeinjector adds the field offsets; without it every struct field reads as offset 0.
    & $cpp2il --game-path $GameDir --exe-name $exeName --use-processor attributeinjector --output-as dummydll --output-to $dummy
    if ($LASTEXITCODE -ne 0) { throw "Cpp2IL failed (exit $LASTEXITCODE). A newer nightly may be needed for Unity $unityVersion." }
} finally { Pop-Location }

# --- 3. Interop assemblies --------------------------------------------------------------------
if ($useExe) {
    function Invoke-Gen { & $genExe @args }
} else {
    Step "Building InteropGen"
    dotnet build $interopGen -c Release -p:CoreDir="$bep\core" | Select-String -Pattern 'error|Build succeeded'
    $genDll = Get-ChildItem (Join-Path $interopGen 'bin\Release') -Recurse -Filter InteropGen.dll | Select-Object -First 1
    function Invoke-Gen { dotnet $genDll.FullName @args }
}

Step "Generating interop assemblies"
$unityLibs = Join-Path $bep 'unity-libs'
Invoke-Gen $dummy $gameAssembly $unityLibs $stage
if ($LASTEXITCODE -ne 0) { throw "InteropGen failed" }

Step "Fixing duplicate type names"
Invoke-Gen --fix-dupes $stage
Get-ChildItem $stage -Filter *.bak | Remove-Item

# --- 4. Install ---------------------------------------------------------------------------------
$interop = Join-Path $bep 'interop'
if (Test-Path $interop) {
    $backup = Join-Path $work ("interop_backup_" + (Get-Date -Format 'yyyyMMdd_HHmmss'))
    Step "Backing up current interop to $backup"
    Move-Item $interop $backup
}
New-Item -ItemType Directory -Force $interop | Out-Null
Copy-Item (Join-Path $stage '*.dll') $interop
Write-Host ("Installed {0} interop assemblies." -f (Get-ChildItem $interop -Filter *.dll).Count) -ForegroundColor Green
# Record which GameAssembly.dll these were made from, so CarrotCoop can tell when the game has updated since.
(Get-FileHash (Join-Path $GameDir 'GameAssembly.dll') -Algorithm SHA256).Hash | Set-Content (Join-Path $interop 'carrotcoop-gameassembly.sha256')

if ($PluginDll) {
    $dest = Join-Path $bep 'plugins\CarrotCoop'
    New-Item -ItemType Directory -Force $dest | Out-Null
    Copy-Item $PluginDll $dest -Force
    Write-Host "Installed CarrotCoop plugin." -ForegroundColor Green
} else {
    Write-Host "`nNext: dotnet build `"$root\CarrotCoop`" -c Release -p:GameDir=`"$GameDir`""
}
