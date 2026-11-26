<#
.SYNOPSIS
  Switch CarrotCoop between bot testing and normal play, and start the bots.

.EXAMPLE
  .\Bot-Test.ps1 -On       # game hosts over UDP so bots can join (restart the game after switching)
  .\Bot-Test.ps1 -Bots 3   # start 3 bots (game must be running and loaded into the world)
  .\Bot-Test.ps1 -Off      # back to Auto (normal Steam play)
  .\Bot-Test.ps1 -Echo     # back to the single-PC echo test
#>
param([switch] $On, [switch] $Off, [switch] $Echo, [int] $Bots = 0,
      [string] $GameDir = "D:\SteamLibrary\steamapps\common\Quadrillion Carrots Demo")

$ErrorActionPreference = 'Stop'
$cfg = Join-Path $GameDir 'BepInEx\config\local.carrotcoop.cfg'

function Set-Cfg([string] $key, [string] $value) {
    $text = Get-Content $cfg -Raw
    $text = [regex]::Replace($text, "(?m)^$key = .*$", "$key = $value")
    [IO.File]::WriteAllText($cfg, $text)
}

if ($On)   { Set-Cfg 'Mode' 'Host'; Set-Cfg 'Transport' 'Udp'; Write-Host 'Bot test on: Mode = Host, Transport = Udp. Restart the game.' }
if ($Off)  { Set-Cfg 'Mode' 'Auto'; Set-Cfg 'Transport' 'Steam'; Write-Host 'Normal play: Mode = Auto, Transport = Steam. Restart the game.' }
if ($Echo) { Set-Cfg 'Mode' 'Echo'; Write-Host 'Echo test: Mode = Echo. Restart the game.' }

if ($Bots -gt 0) {
    $proj = Join-Path $PSScriptRoot 'CarrotBots'
    dotnet build $proj -c Release | Select-String -Pattern ' error |Build succeeded'
    dotnet (Join-Path $proj 'bin\Release\net8.0\CarrotBots.dll') $Bots
}
