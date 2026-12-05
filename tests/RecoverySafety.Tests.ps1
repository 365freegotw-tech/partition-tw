# Behavior tests against the production PowerShell guard; no disks are mounted or modified.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '..\src\PartitionTW.App\Storage\RecoverySafety.ps1')
$originalSystemRoot = $env:SystemRoot
$testRoot = Join-Path ([IO.Path]::GetTempPath()) ('PartitionTW-safety-' + [guid]::NewGuid())
$script:enabled = $false
$script:passed = 0
function reagentc.exe {
  $global:LASTEXITCODE = 0
  if ($script:enabled) { 'Windows RE status: Enabled' } else { 'Windows RE status: Disabled' }
}
function Check([string]$Name, [bool]$Expected) {
  $actual = $false
  try { $actual = Test-StandardRecoveryTree (Join-Path $testRoot 'volume') } catch { $actual = $false }
  if ($actual -ne $Expected) { throw "FAIL $Name expected=$Expected actual=$actual" }
  $script:passed++
  "PASS $Name"
}
try {
  $env:SystemRoot = Join-Path $testRoot 'Windows'
  $stage = Join-Path $env:SystemRoot 'System32\Recovery'
  $volume = Join-Path $testRoot 'volume'
  $folder = Join-Path $volume 'Recovery\WindowsRE'
  New-Item -ItemType Directory $stage,$folder -Force | Out-Null
  [IO.File]::WriteAllBytes((Join-Path $stage 'winre.wim'), [byte[]](1,2,3))
  [IO.File]::WriteAllBytes((Join-Path $folder 'winre.wim'), [byte[]](1,2,3))
  $script:enabled = $true
  Check 'standard enabled image' $true
  Remove-Item $folder -Recurse -Force
  Check 'missing WindowsRE with enabled WinRE' $false
  $script:enabled = $false
  Check 'Win10 removed WindowsRE with staged image' $true
  [IO.File]::WriteAllText((Join-Path $volume 'Recovery\oem.dat'),'keep')
  Check 'OEM file beside missing WindowsRE' $false
  Remove-Item (Join-Path $volume 'Recovery\oem.dat') -Force
  Remove-Item (Join-Path $volume 'Recovery') -Recurse -Force
  Check 'Win10 removed entire Recovery with staged image' $true
  [IO.File]::WriteAllText((Join-Path $volume 'personal.txt'),'keep')
  Check 'extra root file' $false
  Remove-Item (Join-Path $volume 'personal.txt') -Force
  [IO.File]::WriteAllBytes((Join-Path $stage 'winre.wim'), [byte[]]@())
  Check 'empty staged image' $false
  Remove-Item (Join-Path $stage 'winre.wim') -Force
  Check 'missing staged image' $false
  [IO.File]::WriteAllBytes((Join-Path $stage 'winre.wim'), [byte[]](1,2,3))
  New-Item -ItemType Directory $folder -Force | Out-Null
  [IO.File]::WriteAllText((Join-Path $folder 'oem.dat'),'keep')
  Check 'extra file inside WindowsRE' $false
  Remove-Item (Join-Path $folder 'oem.dat') -Force
  [IO.File]::WriteAllText((Join-Path $folder 'SrSettings.ini'),'nonempty')
  Check 'nonempty SrSettings.ini' $false
  [IO.File]::WriteAllText((Join-Path $folder 'SrSettings.ini'),'')
  Check 'empty SrSettings.ini' $true
  New-Item -ItemType Directory (Join-Path $folder 'winre.wim') | Out-Null
  Check 'directory named winre.wim' $false
  Remove-Item (Join-Path $folder 'winre.wim') -Force
  Remove-Item $folder -Recurse -Force
  New-Item -ItemType Junction -Path $folder -Target $stage | Out-Null
  Check 'WindowsRE junction' $false
  # Remove the junction itself, without traversing its target.
  [IO.Directory]::Delete($folder)
  "Passed: $script:passed; Failed: 0"
} finally {
  $env:SystemRoot = $originalSystemRoot
  Remove-Item $testRoot -Recurse -Force -ErrorAction SilentlyContinue
  Remove-Item function:reagentc.exe
}
