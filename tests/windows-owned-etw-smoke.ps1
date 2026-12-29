[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{40}\z')][string]$ExpectedCommit,
    [switch]$SdkAndMetadataOnly
)
# Isolated explicitly authorized Windows CI only. No package install, no product process,
# no administrative elevation, no existing logger or external data.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (-not $IsWindows -or $env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_OS -cne 'Windows' -or
    $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
    -not $env:RUNNER_TEMP -or $env:OPTI_NATIVE_ETW_SMOKE_AUTHORIZED -cne '1' -or
    [System.Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne [System.Runtime.InteropServices.Architecture]::X64) {
    throw 'N/A: explicitly authorized disposable Windows x64 CI runner required; native test not started.'
}
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$actual = & git -C $repo rev-parse HEAD
if ($LASTEXITCODE -ne 0 -or $actual -cne $ExpectedCommit) { throw 'Wrong native smoke source.' }
$status = @(& git -C $repo status --porcelain --untracked-files=normal)
if ($LASTEXITCODE -ne 0 -or $status.Count -ne 0) { throw 'Native smoke requires a clean checkout.' }
$directory = if ($SdkAndMetadataOnly) { 'opti-native-warp-sdk-smoke' } else { 'opti-native-owned-marker-smoke' }
$work = Join-Path $env:RUNNER_TEMP $directory
if (Test-Path -LiteralPath $work) { throw 'Expected an absent isolated native smoke directory.' }
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
if (-not (Test-Path -LiteralPath $vswhere -PathType Leaf)) { throw 'N/A: preinstalled Microsoft C++ SDK tooling not found; no install attempted.' }
$install = @(& $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath)
if ($LASTEXITCODE -ne 0 -or $install.Count -ne 1) { throw 'N/A: Microsoft C++ x64 SDK tooling not available.' }
$devcmd = Join-Path $install[0] 'Common7/Tools/VsDevCmd.bat'
if (-not (Test-Path -LiteralPath $devcmd -PathType Leaf)) { throw 'N/A: Microsoft developer environment unavailable.' }
[IO.Directory]::CreateDirectory($work) | Out-Null
$source = Join-Path $repo 'experiments/AntiStutterCapture/NativeSmoke/owned_marker_smoke.cpp'
$exe = Join-Path $work 'opti-owned-etw-smoke.exe'
$obj = Join-Path $work 'owned_marker_smoke.obj'
$bat = Join-Path $work 'compile.cmd'
foreach ($path in @($devcmd,$source,$exe,$obj,$bat)) {
    if ($path -match '["%!\r\n]' -or $path -match '[^\u0020-\u007e]') { throw 'Unexpected character in isolated SDK path.' }
}
# Microsoft compiler/SDK only; no downloading script/dependency, no dumping developer environment.
@(
    '@echo off',
    "call `"$devcmd`" -no_logo -arch=x64 -host_arch=x64",
    'if errorlevel 1 exit /b 2',
    "cl.exe /nologo /std:c++17 /permissive- /EHsc /W4 /DUNICODE /D_UNICODE `"$source`" /Fo:`"$obj`" /Fe:`"$exe`" /link advapi32.lib ole32.lib tdh.lib",
    'exit /b %errorlevel%'
) | Set-Content -LiteralPath $bat -Encoding ascii
Push-Location $work
try { & $env:ComSpec /d /c compile.cmd; if ($LASTEXITCODE -ne 0) { throw 'Native SDK smoke compile failed.' } }
finally { Pop-Location }
if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'Native smoke compile output is absent.' }
$sha = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash
# Capture only the bounded, privacy-safe receipt protocol. Start-Process does not guarantee
# native stdout reaches this PowerShell step. Never print raw stdout/stderr or runner paths.
function Read-BoundedNativeReceipt([string]$Path, [int]$Limit, [int]$RowLimit) {
    if (-not [IO.File]::Exists($Path)) { return @{ Lines=@(); Complete=$false; Bytes=0; Readable=$false } }
    $stream = $null
    try {
        $stream = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite)
        $buffer = [byte[]]::new($Limit + 1)
        $used = 0
        while ($used -lt $buffer.Length) {
            $read = $stream.Read($buffer, $used, $buffer.Length - $used)
            if ($read -eq 0) { break }
            $used += $read
        }
        if ($used -gt $Limit) { return @{ Lines=@(); Complete=$false; Bytes=$used; Readable=$true } }
        if ($used -eq 0) { return @{ Lines=@(); Complete=$false; Bytes=0; Readable=$true } }
        $text = [Text.Encoding]::ASCII.GetString($buffer, 0, $used)
        $end = $text.EndsWith("`n", [StringComparison]::Ordinal)
        $rows = @($text.Split([char]10))
        # Drop the terminal empty item or a partial last line, not arbitrary malformed rows.
        if ($rows.Count -gt ($RowLimit + 1)) { return @{ Lines=@(); Complete=$false; Bytes=$used; Readable=$true } }
        $lines = [System.Collections.Generic.List[string]]::new()
        for ($i=0; $i -lt ($rows.Count - 1); $i++) { $lines.Add($rows[$i].TrimEnd([char]13)) }
        return @{ Lines=$lines.ToArray(); Complete=$end; Bytes=$used; Readable=$true }
    } catch { return @{ Lines=@(); Complete=$false; Bytes=0; Readable=$false } }
    finally { if ($null -ne $stream) { $stream.Dispose() } }
}

function Publish-OwnedReceipt([string]$Path, [string]$ErrorPath) {
    $data = Read-BoundedNativeReceipt $Path 65536 256
    $stderr = Read-BoundedNativeReceipt $ErrorPath 65536 0
    $pattern = '^\{"kind":"opti-owned-etw-v1","role":"(?<role>controller|marker-child|sentinel-child)","phase":"(?<phase>main|sentinel|marker|cancel|child)","step":"(?<step>[a-z][a-z0-9-]{0,47})","status":(?<status>[0-9]{1,10}),"a":(?<a>[0-9]{1,10}),"b":(?<b>[0-9]{1,10}),"c":(?<c>[0-9]{1,10}),"d":(?<d>[0-9]{1,10}),"e":(?<e>[0-9]{1,10}),"f":(?<f>[0-9]{1,10})\}$'
    $steps = @(
        'trace-start','trace-buffers','trace-query','trace-stop-withheld','trace-stop','trace-cleanup-unconfirmed',
        'child-events-failed','child-output-failed','child-input-failed','child-exe-failed','child-attributes-size-failed',
        'child-attributes-alloc-failed','child-attributes-init-failed','child-launch','child-identity','child-ready-wait',
        'child-exit-no-handle','child-exit-wait','child-exit','provider-register','marker-child-wait','provider-write',
        'marker-finish-wait','provider-unregister','sentinel-start-result','sentinel-child-wait','sentinel-child-result',
        'reader-marker-event-failed','reader-open','reader-thread','reader-close-no-worker','reader-initial-drain-wait',
        'reader-close','reader-final-drain-wait','reader-drain-unconfirmed','reader-terminal','reader-counts','reader-emergency-close',
        'phase-begin','phase-start-result','provider-enable','phase-reader-ready','phase-marker-wait','phase-result',
        'run-begin','primary-exits','sentinel-result','owned-fixture-pass','run-result','child-result','child-args-invalid','exception-failure'
    )
    $bad = 0; $shown = 0; $terminal = @(); $passes = 0
    $markerPass=0; $cancelPass=0; $sentinelPass=0; $markerChildren=0; $sentinelChildren=0
    if ($data.Lines.Count -le 256) {
        foreach ($row in $data.Lines) {
            if ($row -cmatch $pattern -and $steps -ccontains $Matches.step) {
                try {
                    $status = [uint32]$Matches.status
                    $a=[uint32]$Matches.a; $b=[uint32]$Matches.b; $c=[uint32]$Matches.c
                    $d=[uint32]$Matches.d; $e=[uint32]$Matches.e; $f=[uint32]$Matches.f
                    if ($Matches.role -ceq 'controller' -and $Matches.phase -ceq 'main' -and $Matches.step -ceq 'run-result') {
                        $terminal += $status
                    }
                    if ($Matches.role -ceq 'controller' -and $Matches.step -ceq 'owned-fixture-pass' -and $status -eq 0) { $passes++ }
                    if ($Matches.role -ceq 'controller' -and $Matches.step -ceq 'phase-result' -and $status -eq 0 -and
                        $a -eq 1 -and $b -eq 1 -and $c -eq 1 -and $d -eq 1 -and $e -eq 1 -and $f -eq 0) {
                        if ($Matches.phase -ceq 'marker') { $markerPass++ }
                        elseif ($Matches.phase -ceq 'cancel') { $cancelPass++ }
                    }
                    if ($Matches.role -ceq 'controller' -and $Matches.step -ceq 'sentinel-result' -and $status -eq 0 -and $a -eq 1) { $sentinelPass++ }
                    if ($Matches.step -ceq 'child-result' -and $status -eq 0) {
                        if ($Matches.role -ceq 'marker-child') { $markerChildren++ }
                        elseif ($Matches.role -ceq 'sentinel-child') { $sentinelChildren++ }
                    }
                    Write-Host $row
                    $shown++
                } catch { $bad++ }
            } else { $bad++ }
        }
    } else { $bad = $data.Lines.Count }
    Write-Host "Owned fixture receipt: accepted=$shown suppressed=$bad complete=$([int]$data.Complete) stderrBytes=$($stderr.Bytes)"
    return @{ Valid=($data.Readable -and $data.Complete -and $bad -eq 0 -and $shown -gt 0 -and $stderr.Readable -and $stderr.Bytes -eq 0);
        Terminal=$terminal; Passes=$passes; Lifecycle=($markerPass -eq 1 -and $cancelPass -eq 1 -and $sentinelPass -eq 1 -and
            $markerChildren -eq 2 -and $sentinelChildren -eq 1) }
}

function Publish-DxgiReceipt([string]$Path, [string]$ErrorPath) {
    $data = Read-BoundedNativeReceipt $Path 524288 2100
    $stderr = Read-BoundedNativeReceipt $ErrorPath 65536 0
    $headerPattern = '^DXGI manifest event=42 version=[0-9]{1,3} channel=[0-9]{1,3} level=[0-9]{1,3} opcode=[0-9]{1,3} task=[0-9]{1,5} keyword=0x[0-9a-f]{1,16} properties=(?<properties>[0-9]{1,3}) topLevel=(?<top>[0-9]{1,3}) templateFlags=[0-9]{1,10}$'
    $fieldPatterns = @(
        '^ field=[a-zA-Z0-9_]{1,80} flags=[0-9]{1,10} inputType=[0-9]{1,5} outputType=[0-9]{1,5} countOrIndex=[0-9]{1,5} lengthOrIndex=[0-9]{1,5} (?:mapPresent=0 mapName=-|mapPresent=1 mapName=[a-zA-Z0-9_][a-zA-Z0-9_.:-]{0,79})$',
        '^ field=[a-zA-Z0-9_]{1,80} flags=[0-9]{1,10} structStart=[0-9]{1,10} members=[0-9]{1,10}$'
    )
    # TDH documents exactly FILE_NOT_FOUND(2), NOT_FOUND(1168), EMPTY(4306)
    # as absence. No generic unsupported/permissions/status range is a safe N/A.
    $unavailablePattern = '^DXGI manifest N/A, status=(2|1168|4306)$'
    $terminalText = 'DXGI manifest metadata only; no provider activation, payload, stream/clock/sequence, coverage or frame evidence.'
    $bad=0; $shown=0; $terminal=0; $absent=0; $descriptors=0; $remaining=0
    if ($data.Lines.Count -le 2100) {
        foreach ($row in $data.Lines) {
            $allowed=$false
            if ($row -cmatch $headerPattern) {
                $properties=[int]$Matches.properties; $top=[int]$Matches.top
                if ($remaining -eq 0 -and $descriptors -lt 16 -and $terminal -eq 0 -and $absent -eq 0 -and $properties -le 128 -and $top -le $properties) {
                    $descriptors++; $remaining=$properties; $allowed=$true
                }
            } elseif ($row -ceq $terminalText) {
                if ($remaining -eq 0 -and $descriptors -gt 0 -and $terminal -eq 0 -and $absent -eq 0) { $terminal++; $allowed=$true }
            } elseif ($row -cmatch $unavailablePattern -or $row -ceq 'DXGI PresentStart descriptor 42 N/A' -or
                      $row -ceq 'DXGI PresentStart descriptor 42 unsupported custom schema; no metadata inference.') {
                # N/A is only the complete one-line result, never mixed with partial metadata.
                if ($data.Lines.Count -eq 1 -and $shown -eq 0 -and $descriptors -eq 0 -and $terminal -eq 0) { $absent++; $allowed=$true }
            } elseif ($remaining -gt 0 -and $terminal -eq 0 -and $absent -eq 0) {
                foreach ($pattern in $fieldPatterns) { if ($row -cmatch $pattern) { $allowed=$true; $remaining--; break } }
            }
            if ($allowed) { Write-Host $row; $shown++ } else { $bad++ }
        }
    } else { $bad=$data.Lines.Count }
    Write-Host "DXGI receipt: accepted=$shown suppressed=$bad complete=$([int]$data.Complete) stderrBytes=$($stderr.Bytes)"
    $valid = $data.Readable -and $data.Complete -and $bad -eq 0 -and $shown -gt 0 -and $stderr.Readable -and $stderr.Bytes -eq 0 -and $remaining -eq 0
    return @{ Valid=$valid; Terminal=$terminal; Unavailable=($valid -and $absent -eq 1 -and $shown -eq 1 -and $descriptors -eq 0 -and $terminal -eq 0) }
}

# The independent SDK/metadata mode never starts the owned-marker native fixture.
if (-not $SdkAndMetadataOnly) {
    $ownedOut = Join-Path $work 'owned-receipt.jsonl'
    $ownedErr = Join-Path $work 'owned-stderr.txt'
    $p = Start-Process -FilePath $exe -ArgumentList '--owned-session-smoke' -WorkingDirectory $work -PassThru -NoNewWindow `
        -RedirectStandardOutput $ownedOut -RedirectStandardError $ownedErr
    try {
        if (-not $p.WaitForExit(120000)) {
            # The synchronous native API or callback drain is not proven. The disposable runner
            # must be discarded; never enumerate/stop loggers, terminate a foreign PID, or retry.
            $null = Publish-OwnedReceipt $ownedOut $ownedErr
            throw 'Native smoke timed out; cleanup unconfirmed. Discard disposable runner.'
        }
        $nativeExit = $p.ExitCode
        $receipt = Publish-OwnedReceipt $ownedOut $ownedErr
        Write-Host "Native owned fixture process exit=$nativeExit"
        if ($nativeExit -eq 77) {
            Write-Output 'N/A: native ETW permission/support unavailable; native proof not established.'
            exit 77
        }
        if ($nativeExit -ne 0) { throw "Native owned fixture failed (exit $nativeExit); review exact receipts, no native capability approval." }
        if (-not $receipt.Valid -or $receipt.Terminal.Count -ne 1 -or $receipt.Terminal[0] -ne 0 -or $receipt.Passes -ne 1 -or -not $receipt.Lifecycle) {
            throw 'Native owned fixture receipt missing/incomplete; no native capability approval.'
        }
        if ((Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash -cne $sha) { throw 'Native smoke executable changed.' }
        Write-Output "PASS: exact custom fixture marker/retired-target and independently owned test logger lifecycle only, source $ExpectedCommit, harness SHA-256 $sha. Not a game trace, FPS result or production capability."
    } finally { $p.Dispose() }
    # The independent SDK job owns read-only manifest metadata; no duplicate probe here.
    return
}

if ($SdkAndMetadataOnly) {
    # Compile/link all dormant native TUs under the real x64 SDK, not a Linux shim. The
    # producer entry is permanently closed with no arguments, and the TDH exports retain
    # their own literal false gate. MSVC still type-checks these bodies and links the libraries.
    $warpRoot = Join-Path $repo 'experiments/AntiStutterCapture/WarpProducerFixture'
    $warpSource = Join-Path $warpRoot 'warp_producer.cpp'
    $decoderSource = Join-Path $warpRoot 'candidate_tdh_decoder.cpp'
    $contractSource = Join-Path $warpRoot 'fixture_contract_tests.cpp'
    $warpExe = Join-Path $work 'opti-warp-gate.exe'
    $contractExe = Join-Path $work 'opti-warp-fixture-contract.exe'
    $warpBat = Join-Path $work 'compile-warp.cmd'
    foreach ($path in @($warpSource,$decoderSource,$contractSource,$warpExe,$contractExe,$warpBat)) {
        if ($path -match '["%!\r\n]' -or $path -match '[^\u0020-\u007e]') { throw 'Unexpected character in isolated SDK path.' }
    }
    @(
        '@echo off',
        "call `"$devcmd`" -no_logo -arch=x64 -host_arch=x64",
        'if errorlevel 1 exit /b 2',
        "cl.exe /nologo /std:c++17 /permissive- /EHsc /W4 /Od /DUNICODE /D_UNICODE `"$warpSource`" `"$decoderSource`" /Fe:`"$warpExe`" /link d3d11.lib dxgi.lib user32.lib tdh.lib ole32.lib",
        'if errorlevel 1 exit /b 2',
        "cl.exe /nologo /std:c++17 /permissive- /EHsc /W4 /Od `"$contractSource`" /Fe:`"$contractExe`"",
        'exit /b %errorlevel%'
    ) | Set-Content -LiteralPath $warpBat -Encoding ascii
    Push-Location $work
    try { & $env:ComSpec /d /c compile-warp.cmd; if ($LASTEXITCODE -ne 0) { throw 'Dormant WARP/TDH SDK compile or portable contract compile failed.' } }
    finally { Pop-Location }

    function Assert-DormantSdkProcess([string]$Path, [string]$Name, [int]$ExpectedExit, [bool]$ContractReceipt) {
        if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { throw 'Native SDK output is absent.' }
        $hash = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
        $stdout = Join-Path $work "$Name-out.txt"
        $stderr = Join-Path $work "$Name-err.txt"
        # No args (no requested rendering, ETW activation, event decode, target or child).
        $child = Start-Process -FilePath $Path -WorkingDirectory $work -PassThru -NoNewWindow `
            -RedirectStandardOutput $stdout -RedirectStandardError $stderr
        try {
            if (-not $child.WaitForExit(30000)) { throw 'Dormant SDK process timed out; discard disposable runner.' }
            $code = $child.ExitCode
            $out = Read-BoundedNativeReceipt $stdout 4096 2
            $err = Read-BoundedNativeReceipt $stderr 4096 0
            if ($code -ne $ExpectedExit -or -not $out.Readable -or -not $err.Readable -or $err.Bytes -ne 0) {
                throw "Dormant SDK process failed (exit $code); no native capability approval."
            }
            if ($ContractReceipt) {
                if (-not $out.Complete -or $out.Lines.Count -ne 1 -or $out.Lines[0] -cnotmatch '^[1-9][0-9]{0,5} portable fixture assertions passed; no native capture, Windows or measured frames$') {
                    throw 'Portable SDK contract receipt missing/incomplete.'
                }
                # Print only a verified fixed synthetic-result protocol, never stderr or other stdout.
                Write-Host $out.Lines[0]
            } elseif ($out.Bytes -ne 0) { throw 'Dormant producer gate emitted unexpected output.' }
            if ((Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -cne $hash) { throw 'Native SDK executable changed.' }
            Write-Output "PASS: $Name exact source $ExpectedCommit, executable SHA-256 $hash, expected exit $ExpectedExit. No rendering, tracing or frame proof."
        } finally { $child.Dispose() }
    }

    # 77 is the expected hard-off state of this deliberately dormant binary only,
    # not a positive native operation. The portable contract tests are separately 0.
    Assert-DormantSdkProcess $warpExe 'dormant-warp-tdh-gate' 77 $false
    Assert-DormantSdkProcess $contractExe 'portable-warp-contract' 0 $true
    # Only after the independent Windows SDK compile/link, dormant gate and portable
    # assertions pass can we classify the installed fixed provider's read-only availability.
    $probeOut = Join-Path $work 'dxgi-receipt.txt'
    $probeErr = Join-Path $work 'dxgi-stderr.txt'
    $probe = Start-Process -FilePath $exe -ArgumentList '--dxgi-manifest-only' -WorkingDirectory $work -PassThru -NoNewWindow `
        -RedirectStandardOutput $probeOut -RedirectStandardError $probeErr
    try {
        if (-not $probe.WaitForExit(30000)) {
            $null = Publish-DxgiReceipt $probeOut $probeErr
            throw 'DXGI metadata query timed out; no manifest proof.'
        }
        $probeExit = $probe.ExitCode
        $dxgiReceipt = Publish-DxgiReceipt $probeOut $probeErr
        Write-Host "DXGI manifest process exit=$probeExit"
        if ((Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash -cne $sha) { throw 'Native smoke executable changed.' }
        if ($probeExit -eq 77 -and $dxgiReceipt.Unavailable) {
            # This is successful safety-gate verification, not successful native capability.
            Write-Output 'N/A: installed DXGI PresentStart metadata absent or explicitly unsupported; native capture remains unavailable. Independent dormant SDK safety checks passed, no frame proof.'
        } elseif ($probeExit -eq 0 -and $dxgiReceipt.Valid -and $dxgiReceipt.Terminal -eq 1 -and -not $dxgiReceipt.Unavailable) {
            Write-Output 'Read-only DXGI manifest field schema reported. This is not a trace or normalization proof.'
        } else { throw 'DXGI manifest metadata verification failed or receipt missing; no native capability approval.' }
    } finally { $probe.Dispose() }
}
