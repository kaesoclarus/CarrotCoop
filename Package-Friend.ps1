<#
.SYNOPSIS
  Builds a zip your teammate can use to install CarrotCoop on their own PC.

  Contains: CarrotCoop.dll, BepInEx (LGPL-2.1), the Cpp2IL nightly (MIT), InteropGen (source + self-contained exe),
  the setup scripts, the guides, and the licences of everything bundled (files\licenses). It does NOT contain any game files or the generated interop DLLs (those are made from the game's
  own code on the teammate's machine by Install.ps1).

.EXAMPLE
  .\Package-Friend.ps1
#>
param(
    [string] $GameDir = "D:\SteamLibrary\steamapps\common\Quadrillion Carrots Demo",
    [string] $OutDir = (Join-Path $PSScriptRoot 'dist')
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
# Layout: only the double-click launchers and START HERE.txt at the top; everything else in "files".
$top = Join-Path $OutDir 'CarrotCoop'
Remove-Item $top -Recurse -Force -ErrorAction SilentlyContinue
$stage = Join-Path $top 'files'
New-Item -ItemType Directory -Force $stage | Out-Null
Copy-Item (Join-Path $root 'launchers\*') $top

Write-Host "Building CarrotCoop..."
dotnet build (Join-Path $root 'CarrotCoop') -c Release -p:GameDir="$GameDir" | Select-String -Pattern ' error |Build succeeded'
Copy-Item (Join-Path $root 'CarrotCoop\bin\Release\net6.0\CarrotCoop.dll') $stage
dotnet build (Join-Path $root 'CarrotCoop.Updater') -c Release -p:GameDir="$GameDir" | Select-String -Pattern ' error |Build succeeded'
Copy-Item (Join-Path $root 'CarrotCoop.Updater\bin\Release\net6.0\CarrotCoop.Updater.dll') $stage

Write-Host "Copying BepInEx..."
$bep = Join-Path $stage 'bepinex'
New-Item -ItemType Directory -Force (Join-Path $bep 'BepInEx\config') | Out-Null
foreach ($f in 'winhttp.dll', 'doorstop_config.ini', '.doorstop_version', 'changelog.txt') {
    $p = Join-Path $GameDir $f
    if (Test-Path $p) { Copy-Item $p $bep }
}
Copy-Item (Join-Path $GameDir 'dotnet') $bep -Recurse
foreach ($d in 'core', 'patchers', 'unity-libs') { Copy-Item (Join-Path $GameDir "BepInEx\$d") (Join-Path $bep 'BepInEx') -Recurse }
Remove-Item (Join-Path $bep 'BepInEx\patchers\CarrotCoop') -Recurse -Force -ErrorAction SilentlyContinue # the installer puts the updater in
Copy-Item (Join-Path $GameDir 'BepInEx\config\BepInEx.cfg') (Join-Path $bep 'BepInEx\config') # not our CarrotCoop settings
(Get-Item (Join-Path $GameDir 'UnityPlayer.dll')).VersionInfo.ProductVersion | Set-Content (Join-Path $bep 'unity-version.txt')

Write-Host "Building the self-contained InteropGen (so players don't need the .NET SDK)..."
dotnet publish (Join-Path $root 'InteropGen') -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true -p:CoreDir="$GameDir\BepInEx\core" -o (Join-Path $root 'tools\InteropGen') |
    Select-String -Pattern ' error |-> '

Write-Host "Copying tools..."
Copy-Item (Join-Path $root 'tools') $stage -Recurse
New-Item -ItemType Directory -Force (Join-Path $stage 'InteropGen') | Out-Null
Copy-Item (Join-Path $root 'InteropGen\InteropGen.csproj'), (Join-Path $root 'InteropGen\Program.cs') (Join-Path $stage 'InteropGen')
Copy-Item (Join-Path $root 'Setup-Interop.ps1'), (Join-Path $root 'Install.ps1'), (Join-Path $root 'Uninstall.ps1'), (Join-Path $root 'Collect-Logs.ps1') $stage
Copy-Item (Join-Path $root 'CarrotCoop\README.md'), (Join-Path $root 'CarrotCoop\TESTING.md') $stage
Copy-Item (Join-Path $root 'LICENSE'), (Join-Path $root 'THIRD-PARTY-NOTICES.md') $stage
Copy-Item (Join-Path $root 'licenses') $stage -Recurse
Get-ChildItem $stage -Recurse -Filter *.pdb | Remove-Item

# The small package the updater downloads: only the mod and the updater, laid out as under BepInEx.
$upd = Join-Path $OutDir 'update'
Remove-Item $upd -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force (Join-Path $upd 'plugins\CarrotCoop'), (Join-Path $upd 'patchers\CarrotCoop') | Out-Null
Copy-Item (Join-Path $stage 'CarrotCoop.dll') (Join-Path $upd 'plugins\CarrotCoop')
Copy-Item (Join-Path $stage 'CarrotCoop.Updater.dll') (Join-Path $upd 'patchers\CarrotCoop')
$updZip = Join-Path $OutDir 'CarrotCoop-update.zip'
Remove-Item $updZip -ErrorAction SilentlyContinue
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($upd, $updZip) # entry names as the updater expects
Write-Host "Update package: $updZip"

# The setup tools on their own, for installs from before the installer copied them into BepInEx\CarrotCoop-tools:
# the updater downloads this once, the first time the game is updated.
$tl = Join-Path $OutDir 'tools'
Remove-Item $tl -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force (Join-Path $tl 'Cpp2IL'), (Join-Path $tl 'InteropGen') | Out-Null
Copy-Item (Join-Path $stage 'tools\Cpp2IL\Cpp2IL.exe') (Join-Path $tl 'Cpp2IL')
Copy-Item (Join-Path $stage 'tools\InteropGen\InteropGen.exe') (Join-Path $tl 'InteropGen')
$toolsZip = Join-Path $OutDir 'CarrotCoop-tools.zip'
Remove-Item $toolsZip -ErrorAction SilentlyContinue
[IO.Compression.ZipFile]::CreateFromDirectory($tl, $toolsZip)
Write-Host "Tools package: $toolsZip"

$zip = Join-Path $OutDir 'CarrotCoop.zip'
Remove-Item $zip -ErrorAction SilentlyContinue
Compress-Archive -Path (Join-Path $top '*') -DestinationPath $zip
Write-Host ("Done: {0} ({1:N0} MB)" -f $zip, ((Get-Item $zip).Length / 1MB)) -ForegroundColor Green
