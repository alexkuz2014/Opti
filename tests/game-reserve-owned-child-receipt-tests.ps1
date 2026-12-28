$ErrorActionPreference='Stop';Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'game-reserve-owned-child-receipt.ps1')
$ok='1:1:0,1:1:0,1:1:0,1:1:0,1:1:0'
function Receipt([string]$Before,[string]$After) {
    return "GAME-RESERVE-QOS v1 setup=1 setupError=0 lifetime=1 cleanup=2 cancelled=0 powerOutcome=1 powerOriginal=$Before powerProposed=$After powerApplied=$After powerRestored=$Before powerCalls=$ok memoryOutcome=1 memoryOriginal=5 memoryProposed=4 memoryApplied=4 memoryRestored=5 memoryCalls=$ok nativeProduct=0 fps=0"
}
$script:count=0
function Check([string]$Text,[int]$ExitCode,[bool]$Shape,[bool]$Passed) {
    $r=Get-GameReserveQosReceipt $Text $ExitCode
    if ($r.ShapeValid -ne $Shape -or $r.Passed -ne $Passed) { throw "Synthetic receipt validation mismatch at case $($script:count + 1): expected $Shape/$Passed, observed $($r.ShapeValid)/$($r.Passed)." }
    $script:count++
}
foreach ($pair in @(@('1:0:0','1:1:1'),@('1:1:0','1:1:1'),@('1:4:0','1:5:1'),@('1:4:4','1:5:5'),@('1:5:4','1:5:5'))) {
    Check (Receipt $pair[0] $pair[1]) 0 $true $true
}
$real=Receipt '1:4:4' '1:5:5'
Check $real 2 $true $false
foreach ($bad in @(
    $real.Replace('setup=1','setup=5'),$real.Replace('setupError=0','setupError=5'),$real.Replace('lifetime=1','lifetime=0'),
    $real.Replace('cleanup=2','cleanup=3'),$real.Replace('cancelled=0','cancelled=1'),$real.Replace('powerOutcome=1','powerOutcome=8'),
    $real.Replace('memoryOutcome=1','memoryOutcome=6'),$real.Replace('powerRestored=1:4:4','powerRestored=1:5:5'),
    $real.Replace('powerApplied=1:5:5','powerApplied=1:5:1'),$real.Replace('powerProposed=1:5:5','powerProposed=1:1:1'),
    $real.Replace('memoryOriginal=5','memoryOriginal=4'),$real.Replace('memoryProposed=4','memoryProposed=3'),
    $real.Replace('memoryApplied=4','memoryApplied=-'),$real.Replace('memoryRestored=5','memoryRestored=4'),
    $real.Replace("powerCalls=$ok","powerCalls=1:1:0,4:1:5,1:1:0,1:1:0,1:1:0"),
    $real.Replace("memoryCalls=$ok","memoryCalls=1:1:0,1:1:0,1:1:0,5:0:0,5:0:0"),
    (Receipt '1:5:5' '1:5:5'),(Receipt '2:0:0' '1:1:1'),(Receipt '1:1:4' '1:5:5'),(Receipt '1:2:0' '1:3:1'),
    (Receipt '1:2:2' '1:3:3'),(Receipt '1:3:2' '1:3:3'),(Receipt '1:6:4' '1:7:5'),(Receipt '1:5:2' '1:5:3'),(Receipt '1:8:0' '1:9:1')
)) { Check $bad 0 $true $false }
foreach ($bad in @('', ($real+' extra=1'), "`n$real", $real.Replace('fps=0','fps=1'),$real.Replace('nativeProduct=0','nativeProduct=1'),
    $real.Replace('setupError=0','setupError=4294967296'),$real.Replace('powerOriginal=1:4:4','powerOriginal=01:4:4'),
    $real.Replace("powerCalls=$ok","powerCalls=1:0:0,1:1:0,1:1:0,1:1:0,1:1:0"),
    $real.Replace("powerCalls=$ok","powerCalls=1:1:0,2:1:5,1:1:0,1:1:0,1:1:0"),
    $real.Replace("powerCalls=$ok","powerCalls=1:1:0,5:0:1314,1:1:0,1:1:0,1:1:0"))) { Check $bad 0 $false $false }
Write-Output "PASS: owned-child QoS synthetic receipt cases=$script:count (no Windows APIs)."
