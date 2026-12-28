[CmdletBinding()]
param([Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{40}\z')][string]$ExpectedCommit)
# Only a separate explicitly reviewed exact-head hosted CI job, whose trusted workflow
# depends on positive owned-marker and dormant SDK proofs of that same head/run, may
# supply these prerequisites. Neither this test nor its executable is part of Opti.
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
if (-not $IsWindows -or $env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_OS -cne 'Windows' -or
    $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or -not $env:RUNNER_TEMP -or
    $env:OPTI_FRAME_LAB_OWN_RENDER_AUTHORIZED -cne '1' -or
    $env:OPTI_FRAME_LAB_VERIFIED_PREREQUISITES -cne 'owned-marker-and-sdk-exact-head' -or
    $env:OPTI_FRAME_LAB_OWNED_HEAD -cne $ExpectedCommit -or $env:OPTI_FRAME_LAB_SDK_HEAD -cne $ExpectedCommit -or
    [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne [Runtime.InteropServices.Architecture]::X64) {
    throw 'FrameLab own-render proof not authorized by exact predecessor CI gates. No native test started.'
}
$repo=(Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$actual=& git -C $repo rev-parse HEAD
if ($LASTEXITCODE -ne 0 -or $actual -cne $ExpectedCommit) { throw 'Wrong FrameLab fixture source.' }
$status=@(& git -C $repo status --porcelain --untracked-files=normal)
if ($LASTEXITCODE -ne 0 -or $status.Count -ne 0) { throw 'FrameLab fixture requires clean source.' }
$env:OPTI_FRAME_LAB_SOURCE_HEAD=$ExpectedCommit
$root=Join-Path $repo 'experiments/AntiStutterCapture/WarpProducerFixture'
$work=Join-Path $env:RUNNER_TEMP 'opti-framelab-own-render'
if (Test-Path -LiteralPath $work) { throw 'Expected an absent isolated fixture directory.' }
$vswhere=Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
if (-not (Test-Path -LiteralPath $vswhere -PathType Leaf)) { throw 'N/A: installed Microsoft SDK tooling unavailable; no install attempted.' }
$install=@(& $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath)
if ($LASTEXITCODE -ne 0 -or $install.Count -ne 1) { throw 'N/A: installed Microsoft compiler unavailable.' }
$devcmd=Join-Path $install[0] 'Common7/Tools/VsDevCmd.bat'
if (-not (Test-Path -LiteralPath $devcmd -PathType Leaf)) { throw 'N/A: installed developer environment unavailable.' }
[IO.Directory]::CreateDirectory($work)|Out-Null
$producer=Join-Path $root 'warp_producer.cpp'
$supervisor=Join-Path $root 'own_render_supervisor.cpp'
$exe=Join-Path $work 'opti-framelab-own-render.exe'
$bat=Join-Path $work 'compile.cmd'
foreach ($path in @($devcmd,$producer,$supervisor,$exe,$bat)) {
    if ($path -match '["%!\r\n]' -or $path -match '[^\u0020-\u007e]') { throw 'Unexpected character in isolated SDK path.' }
}
@(
    '@echo off',
    "call `"$devcmd`" -no_logo -arch=x64 -host_arch=x64",
    'if errorlevel 1 exit /b 2',
    "cl.exe /nologo /std:c++17 /permissive- /EHsc /W4 /Od /DUNICODE /D_UNICODE /DOPTI_FRAME_LAB_RENDER_TEST `"$producer`" `"$supervisor`" /Fe:`"$exe`" /link d3d11.lib dxgi.lib user32.lib advapi32.lib ole32.lib",
    'exit /b %errorlevel%'
)|Set-Content -LiteralPath $bat -Encoding ascii
Push-Location $work
try { & $env:ComSpec /d /c compile.cmd; if ($LASTEXITCODE -ne 0) { throw 'FrameLab own-render SDK compile failed.' } }
finally { Pop-Location }
if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'FrameLab SDK output absent.' }
$hash=(Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash
function Read-Receipt([string]$Path) {
    # One small fixed line, not arbitrary logs or identities. Check EOF before parsing.
    if (-not [IO.File]::Exists($Path)) { return @{Valid=$false;Text='';Size=0} }
    $stream=$null
    try {
        $stream=[IO.File]::Open($Path,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::ReadWrite)
        $bytes=[byte[]]::new(1025);$used=0
        while ($used -lt $bytes.Length) { $nr=$stream.Read($bytes,$used,$bytes.Length-$used); if ($nr -eq 0) { break }; $used+=$nr }
        if ($used -gt 1024) { return @{Valid=$false;Text='';Size=$used} }
        if ($used -eq 0) { return @{Valid=$true;Text='';Size=0} }
        $text=[Text.Encoding]::ASCII.GetString($bytes,0,$used)
        if (-not $text.EndsWith("`n",[StringComparison]::Ordinal)) { return @{Valid=$false;Text='';Size=$used} }
        $rows=@($text.Split([char]10)); if ($rows.Count -ne 2) { return @{Valid=$false;Text='';Size=$used} }
        return @{Valid=$true;Text=$rows[0].TrimEnd([char]13);Size=$used}
    } catch { return @{Valid=$false;Text='';Size=0} }
    finally { if ($null -ne $stream) { $stream.Dispose() } }
}
# A normally invoked standalone fixture must still do no work. Explicit own-render
# mode is the only parent entry; this is not a native capability proof.
$gateOut=Join-Path $work 'closed-gate-out.txt';$gateErr=Join-Path $work 'closed-gate-err.txt'
$gate=Start-Process -FilePath $exe -WorkingDirectory $work -PassThru -NoNewWindow `
    -RedirectStandardOutput $gateOut -RedirectStandardError $gateErr
try {
    if (-not $gate.WaitForExit(10000)) { throw 'FrameLab no-argument gate failed to exit; discard disposable runner.' }
    $go=Read-Receipt $gateOut;$ge=Read-Receipt $gateErr
    if ($gate.ExitCode -ne 77 -or -not $go.Valid -or -not $ge.Valid -or $go.Size -ne 0 -or $ge.Size -ne 0 -or
        (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash -cne $hash) { throw 'FrameLab no-argument gate not confirmed.' }
    Write-Output 'PASS: no-argument render test executable hard-off (exit 77).'
} finally { $gate.Dispose() }

# The registration receipt has just fixed diagnostic fields, no provider instance
# count/list, foreign IDs, map values or arbitrary native strings. Treat all API errors
# as Unknown even when Win32 identifies the failure as not-found or unsupported.
$regPattern=' registration=(?<registration>[0-6]) regPhase=(?<phase>not-queried|held-before|size-call|size-bounds|allocation|held-after-size|read-call|read-bounds|held-after-read|header|instance-bounds|enable-bounds|next-offset|last-extent|own-ledger|held-terminal|classified) regClass=(?<ledger>not-queried|stale|api-not-found|api-empty-status|api-unsupported|api-denied|api-buffer-changed|api-unexpected|over-budget|malformed|allocation-unavailable|empty-ledger|missing-own|modern-unused|already-enabled|legacy-or-preenabled|unknown-own-flags|duplicate-own|other-uncertain) regSizeStatus=(?<sizeStatus>[0-9]{1,10}) regReadStatus=(?<readStatus>[0-9]{1,10}) regRequired=(?<required>[0-9]{1,10}) regReturned=(?<returned>[0-9]{1,10}) regLiveBefore=(?<before>[01]) regLiveAfter=(?<after>[01]) regExtent=(?<extent>not-examined|exact|zero-tail|nonzero-next|malformed|over-budget|nonzero-tail) regLastNext=(?<lastNext>[0-9]{1,10}) regTailBytes=(?<tailBytes>[0-9]{1,10}) regTailZero=(?<tailZero>[012])'
function Test-RegistrationFields([hashtable]$Fields,[bool]$RenderPassed) {
    try {
        $reg=[int]$Fields.registration;$phase=$Fields.phase;$ledger=$Fields.ledger
        $sizeStatus=[uint32]$Fields.sizeStatus;$readStatus=[uint32]$Fields.readStatus
        $required=[uint32]$Fields.required;$returned=[uint32]$Fields.returned
        $before=[int]$Fields.before;$after=[int]$Fields.after
        $extent=$Fields.extent;$lastNext=[uint32]$Fields.lastNext;$tailBytes=[uint32]$Fields.tailBytes;$tailZero=[int]$Fields.tailZero
    } catch { return $false }
    $notCalled=[uint32]::MaxValue
    if ($tailBytes -gt 65536) { return $false }
    $extentAccepted=$false;$extentFailure=$false
    switch -CaseSensitive ($extent) {
        'not-examined' { if ($lastNext -ne $notCalled -or $tailBytes -ne 0 -or $tailZero -ne 2) { return $false } }
        'exact' { if ($lastNext -ne 0 -or $tailBytes -ne 0 -or $tailZero -ne 1) { return $false };$extentAccepted=$true }
        'zero-tail' { if ($lastNext -ne 0 -or $tailBytes -lt 1 -or $tailBytes -gt 64 -or $tailZero -ne 1) { return $false };$extentAccepted=$true }
        'nonzero-next' { if ($lastNext -eq 0 -or $tailZero -ne 2) { return $false };$extentFailure=$true }
        'malformed' { if ($tailBytes -ne 0 -or $tailZero -ne 2) { return $false };$extentFailure=$true }
        'over-budget' { if ($lastNext -ne 0 -or $tailBytes -le 64 -or $tailZero -ne 2) { return $false };$extentFailure=$true }
        'nonzero-tail' { if ($lastNext -ne 0 -or $tailBytes -lt 1 -or $tailBytes -gt 64 -or $tailZero -ne 0) { return $false };$extentFailure=$true }
        default { return $false }
    }
    if ($extentFailure -and ($phase -cne 'last-extent' -or $reg -notin @(0,6))) { return $false }
    if ($phase -ceq 'last-extent' -and -not $extentFailure) { return $false }
    if ($reg -eq 0 -and $phase -cne 'last-extent' -and $extent -cne 'not-examined') { return $false }
    if ($RenderPassed -and ($before -ne 1 -or $after -ne 1 -or $reg -eq 6 -or $phase -ceq 'not-queried')) { return $false }
    if ($phase -ceq 'not-queried') {
        return (-not $RenderPassed -and $reg -eq 0 -and $ledger -ceq 'not-queried' -and $before -eq 0 -and $after -eq 0 -and
            $sizeStatus -eq $notCalled -and $readStatus -eq $notCalled -and $required -eq 0 -and $returned -eq 0)
    }
    if ($reg -eq 6) { return (-not $RenderPassed -and $ledger -ceq 'stale') }
    if ($before -ne 1 -or $after -ne 1) { return $false }
    if ($reg -ne 0) {
        # Positive ledger categories require a complete successful bounded API read;
        # no absent/unsupported/denied API status may become eligible registration.
        if ($sizeStatus -ne 122 -or $readStatus -ne 0 -or $required -lt 8 -or $required -gt 65536 -or $returned -lt 8 -or $returned -gt $required) { return $false }
        # Valid empty ledger and an early duplicate own record have no complete final record.
        if (-not $extentAccepted -and -not ($extent -ceq 'not-examined' -and (($reg -eq 2 -and $ledger -ceq 'empty-ledger') -or ($reg -eq 5 -and $ledger -ceq 'duplicate-own')))) { return $false }
        switch ($reg) {
            1 { return ($phase -ceq 'classified' -and $ledger -ceq 'modern-unused') }
            2 { return ($phase -ceq 'classified' -and $ledger -cin @('empty-ledger','missing-own')) }
            3 { return ($phase -ceq 'classified' -and $ledger -ceq 'already-enabled') }
            4 { return ($phase -ceq 'classified' -and $ledger -ceq 'legacy-or-preenabled') }
            5 { return (($phase -ceq 'classified' -and $ledger -cin @('unknown-own-flags','other-uncertain')) -or ($phase -ceq 'own-ledger' -and $ledger -ceq 'duplicate-own')) }
            default { return $false }
        }
    }
    if ($phase -cin @('size-call','read-call')) {
        $nativeStatus=$sizeStatus
        if ($phase -ceq 'size-call') {
            if ($readStatus -ne $notCalled -or $returned -ne 0 -or $sizeStatus -eq 122) { return $false }
        } else {
            if ($sizeStatus -ne 122 -or $required -lt 8 -or $required -gt 65536 -or $readStatus -eq 0) { return $false }
            $nativeStatus=$readStatus
        }
        switch -CaseSensitive ($ledger) {
            'api-not-found' { return ($nativeStatus -in @(2,1168)) }
            'api-empty-status' { return ($nativeStatus -eq 4306) }
            'api-unsupported' { return ($nativeStatus -in @(50,120)) }
            'api-denied' { return ($nativeStatus -in @(5,1314)) }
            'api-buffer-changed' { return ($phase -ceq 'read-call' -and $nativeStatus -eq 122) }
            'api-unexpected' { return ($nativeStatus -notin @(2,1168,4306,50,120,5,1314,122)) }
            default { return $false }
        }
    }
    switch -CaseSensitive ($ledger) {
        'over-budget' { return ($phase -cin @('size-bounds','header') -or ($phase -ceq 'last-extent' -and $extent -ceq 'over-budget')) }
        'malformed' { return ($phase -cin @('size-bounds','read-bounds','header','instance-bounds','enable-bounds','next-offset') -or ($phase -ceq 'last-extent' -and $extent -cin @('nonzero-next','malformed','nonzero-tail'))) }
        'allocation-unavailable' { return ($phase -ceq 'allocation') }
        default { return $false }
    }
}

$stdout=Join-Path $work 'own-render-receipt.txt'
$stderr=Join-Path $work 'own-render-stderr.txt'
# No PID/path/external game args. Test uses software WARP on a fixture-owned small window.
$process=Start-Process -FilePath $exe -ArgumentList '--own-warp-render-only' -WorkingDirectory $work -PassThru -NoNewWindow `
    -RedirectStandardOutput $stdout -RedirectStandardError $stderr
try {
    if (-not $process.WaitForExit(60000)) { throw 'FrameLab own-render deadline exceeded; child cleanup unconfirmed. Discard disposable runner.' }
    $out=Read-Receipt $stdout;$err=Read-Receipt $stderr;$code=$process.ExitCode
    Write-Host "FrameLab own-render supervisor exit=$code receiptBytes=$($out.Size) stderrBytes=$($err.Size)"
    if ((Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash -cne $hash) { throw 'FrameLab native executable changed.' }
    if (-not $out.Valid -or -not $err.Valid -or $err.Size -ne 0) { throw 'FrameLab own-render receipt invalid or incomplete.' }
    $success='^FRAME-LAB own-render pass calls=16 intervals=15 minSubmissionUs=(?<min>[1-9][0-9]{0,6}) meanSubmissionUs=(?<mean>[1-9][0-9]{0,6}) maxSubmissionUs=(?<max>[1-9][0-9]{0,6})'+$regPattern+' lifetime=1 retired=1 nativeCapture=0$'
    $failure='^FRAME-LAB own-render failed stage=(launch|ready|registration|done|receipt|retire) childExit=[0-9]{1,10} exitConfirmed=[01]'+$regPattern+'$'
    if ($code -eq 0 -and $out.Text -cmatch $success) {
        $fields=$Matches.Clone()
        $min=[uint32]$fields.min;$mean=[uint32]$fields.mean;$max=[uint32]$fields.max
        if ($min -gt $mean -or $mean -gt $max -or $max -gt 5000000 -or -not (Test-RegistrationFields $fields $true)) { throw 'Invalid bounded FrameLab attempt-spacing/registration receipt.' }
        Write-Output $out.Text
        Write-Output "PASS: exact own WARP API submission attempts only; source $ExpectedCommit, executable SHA-256 $hash. No ETW activation, FPS or game capability."
    } else {
        if ($out.Text -cmatch $failure) {
            if (Test-RegistrationFields $Matches $false) { Write-Host $out.Text }
        } elseif ($out.Text -cin @('FRAME-LAB own-render setup failed','FRAME-LAB own-render mapping failed','FRAME-LAB own-render supervisor exception; completion unconfirmed')) { Write-Host $out.Text }
        throw 'FrameLab own-render proof unavailable/failed. No capture is approved.'
    }
} finally { $process.Dispose() }
