[CmdletBinding()]
param([Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{40}\z')][string]$ExpectedCommit,
      [Parameter(Mandatory)][switch]$ApproveHostedOwnChildProof)
# Only a separate explicitly approved exact-head disposable hosted CI job may provide these prerequisites.
$ErrorActionPreference='Stop';Set-StrictMode -Version Latest
if (-not $IsWindows -or -not $ApproveHostedOwnChildProof -or $env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_OS -cne 'Windows' -or
    $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or -not $env:RUNNER_TEMP -or
    $env:OPTI_GAME_RESERVE_OWN_CHILD_AUTHORIZED -cne '1' -or $env:OPTI_GAME_RESERVE_APPROVED_HEAD -cne $ExpectedCommit -or
    [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne [Runtime.InteropServices.Architecture]::X64) {
    throw 'Own-child QoS proof not authorized by the exact hosted engineering gate. No native test started.'
}
$repo=(Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$actual=& git -C $repo rev-parse HEAD
if ($LASTEXITCODE -ne 0 -or $actual -cne $ExpectedCommit) { throw 'Wrong Game Reserve fixture source.' }
$status=@(& git -C $repo status --porcelain --untracked-files=normal)
if ($LASTEXITCODE -ne 0 -or $status.Count -ne 0) { throw 'Own-child QoS fixture requires clean source.' }
. (Join-Path $PSScriptRoot 'game-reserve-owned-child-receipt.ps1')
& (Join-Path $PSScriptRoot 'game-reserve-owned-child-receipt-tests.ps1')
$root=Join-Path $repo 'experiments/GameReserveOwnedChild'
$work=Join-Path $env:RUNNER_TEMP 'opti-game-reserve-owned-child'
if (Test-Path -LiteralPath $work) { throw 'Expected an absent isolated QoS fixture directory.' }
$vswhere=Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
if (-not (Test-Path -LiteralPath $vswhere -PathType Leaf)) { throw 'N/A: installed Microsoft SDK tooling unavailable; no install attempted.' }
$install=@(& $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath)
if ($LASTEXITCODE -ne 0 -or $install.Count -ne 1) { throw 'N/A: installed Microsoft compiler unavailable.' }
$devcmd=Join-Path $install[0] 'Common7/Tools/VsDevCmd.bat'
if (-not (Test-Path -LiteralPath $devcmd -PathType Leaf)) { throw 'N/A: installed developer environment unavailable.' }
[IO.Directory]::CreateDirectory($work)|Out-Null
$contract=Join-Path $root 'qos_contract_tests.cpp';$native=Join-Path $root 'own_child_qos.cpp'
$contractExe=Join-Path $work 'qos-contract-tests.exe';$exe=Join-Path $work 'opti-game-reserve-owned-child.exe'
$bat=Join-Path $work 'compile.cmd'
foreach ($path in @($devcmd,$contract,$native,$contractExe,$exe,$bat)) {
    if ($path -match '["%!\r\n]' -or $path -match '[^\u0020-\u007e]') { throw 'Unexpected character in isolated SDK path.' }
}
@(
    '@echo off',
    "call `"$devcmd`" -no_logo -arch=x64 -host_arch=x64",
    'if errorlevel 1 exit /b 2',
    "cl.exe /nologo /std:c++17 /permissive- /EHsc /W4 /Od `"$contract`" /Fe:`"$contractExe`"",
    'if errorlevel 1 exit /b 3',
    "cl.exe /nologo /std:c++17 /permissive- /EHsc /W4 /Od /DUNICODE /D_UNICODE /DOPTI_GAME_RESERVE_OWN_CHILD_TEST `"$native`" /Fe:`"$exe`" /link kernel32.lib",
    'exit /b %errorlevel%'
)|Set-Content -LiteralPath $bat -Encoding ascii
Push-Location $work
try { & $env:ComSpec /d /c compile.cmd; if ($LASTEXITCODE -ne 0) { throw 'Own-child QoS SDK compile failed.' } }
finally { Pop-Location }
if (-not (Test-Path -LiteralPath $exe -PathType Leaf) -or -not (Test-Path -LiteralPath $contractExe -PathType Leaf)) { throw 'QoS SDK output absent.' }
$hash=(Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash
function Read-BoundedLine([string]$Path) {
    if (-not [IO.File]::Exists($Path)) { return @{Valid=$false;Text='';Size=0} }
    $stream=$null
    try {
        $stream=[IO.File]::Open($Path,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::ReadWrite)
        $bytes=[byte[]]::new(2049);$used=0
        while ($used -lt $bytes.Length) { $nr=$stream.Read($bytes,$used,$bytes.Length-$used); if ($nr -eq 0) { break };$used+=$nr }
        if ($used -gt 2048) { return @{Valid=$false;Text='';Size=$used} }
        if ($used -eq 0) { return @{Valid=$true;Text='';Size=0} }
        for ($i=0;$i -lt $used;$i++) { if (($bytes[$i] -lt 32 -or $bytes[$i] -gt 126) -and $bytes[$i] -notin @(10,13)) { return @{Valid=$false;Text='';Size=$used} } }
        $text=[Text.Encoding]::ASCII.GetString($bytes,0,$used)
        if (-not $text.EndsWith("`n",[StringComparison]::Ordinal)) { return @{Valid=$false;Text='';Size=$used} }
        $rows=@($text.Split([char]10)); if ($rows.Count -ne 2) { return @{Valid=$false;Text='';Size=$used} }
        $line=$rows[0]; if ($line.EndsWith("`r",[StringComparison]::Ordinal)) { $line=$line.Substring(0,$line.Length-1) }
        if ($line.Contains("`r")) { return @{Valid=$false;Text='';Size=$used} }
        return @{Valid=$true;Text=$line;Size=$used}
    } catch { return @{Valid=$false;Text='';Size=0} }
    finally { if ($null -ne $stream) { $stream.Dispose() } }
}
function Invoke-Bounded([string]$File,[string]$Label,[string[]]$Arguments,[int]$TimeoutMs) {
    $stdout=Join-Path $work "$Label-stdout.txt";$stderr=Join-Path $work "$Label-stderr.txt"
    $parameters=@{FilePath=$File;WorkingDirectory=$work;PassThru=$true;NoNewWindow=$true;RedirectStandardOutput=$stdout;RedirectStandardError=$stderr}
    if ($Arguments.Count -gt 0) { $parameters.ArgumentList=$Arguments }
    $p=Start-Process @parameters
    try {
        # Outer bound on synchronous native calls. Never look up or kill an arbitrary PID/tree;
        # an outer timeout is a failed proof and this disposable hosted runner must be discarded.
        if (-not $p.WaitForExit($TimeoutMs)) { throw 'Own-child QoS proof deadline exceeded; retirement unconfirmed. Discard disposable runner.' }
        $out=Read-BoundedLine $stdout;$err=Read-BoundedLine $stderr
        if (-not $out.Valid -or -not $err.Valid -or $err.Size -ne 0) { throw 'Own-child QoS receipt missing/malformed or unexpected stderr.' }
        return @{Code=$p.ExitCode;Text=$out.Text;Size=$out.Size}
    } finally { $p.Dispose() }
}
$portable=Invoke-Bounded $contractExe 'portable' @() 10000
if ($portable.Code -ne 0 -or $portable.Text -cnotmatch '\APASS: owned-child QoS portable contract checks=[1-9][0-9]{0,5} \(no Windows APIs\)\z') { throw 'Portable QoS contract failed under MSVC.' }
Write-Output $portable.Text
$priorSource=$env:OPTI_GAME_RESERVE_SOURCE_HEAD;$priorAuthorization=$env:OPTI_GAME_RESERVE_OWN_CHILD_AUTHORIZED
try {
    $env:OPTI_GAME_RESERVE_SOURCE_HEAD=$ExpectedCommit
    $ordinary=Invoke-Bounded $exe 'ordinary' @() 10000
    $wrong=Invoke-Bounded $exe 'wrong-args' @('--run-owned-child-qos-proof','unexpected') 10000
    $env:OPTI_GAME_RESERVE_OWN_CHILD_AUTHORIZED='0'
    $denied=Invoke-Bounded $exe 'authorization-missing' @('--run-owned-child-qos-proof') 10000
    $env:OPTI_GAME_RESERVE_OWN_CHILD_AUTHORIZED=$priorAuthorization
    foreach ($gate in @($ordinary,$wrong,$denied)) { if ($gate.Code -ne 77 -or $gate.Size -ne 0) { throw 'Own-child QoS locked gate not confirmed.' } }
    Write-Output 'PASS: ordinary, invalid-argument and missing-authorization gates exit 77 with no output.'
    if ((Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash -cne $hash) { throw 'QoS fixture executable changed before authorized proof.' }
    # The only native positive invocation; no path/PID/action values accepted by this fixture.
    $result=Invoke-Bounded $exe 'owned-proof' @('--run-owned-child-qos-proof') 45000
    if ((Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash -cne $hash) { throw 'QoS fixture executable changed.' }
    $parsed=Get-GameReserveQosReceipt $result.Text $result.Code
    if ($parsed.ShapeValid) { Write-Output $result.Text }
    if (-not $parsed.Passed) { throw 'Own-child QoS capability unavailable/failed: exact apply/readback/restore/retirement not confirmed. No product activation approved.' }
    Write-Output "PASS: exact own-child EcoQoS and memory-priority round trips; source $ExpectedCommit, fixture SHA-256 $hash. No FPS or product capability assertion."
} finally {
    $env:OPTI_GAME_RESERVE_OWN_CHILD_AUTHORIZED=$priorAuthorization
    $env:OPTI_GAME_RESERVE_SOURCE_HEAD=$priorSource
}
