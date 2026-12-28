[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{40}\z')][string]$ExpectedCommit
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
$work = Join-Path $env:RUNNER_TEMP 'opti-native-owned-marker-smoke'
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
$p = Start-Process -FilePath $exe -ArgumentList '--owned-session-smoke' -WorkingDirectory $work -PassThru -NoNewWindow
try {
    if (-not $p.WaitForExit(120000)) {
        # The synchronous native API or callback drain is not proven. The disposable runner
        # must be discarded; never enumerate/stop loggers, terminate a foreign PID, or retry.
        throw 'Native smoke timed out; cleanup unconfirmed. Discard disposable runner.'
    }
    if ($p.ExitCode -eq 77) {
        Write-Output 'N/A: native ETW permission/support unavailable; native proof not established.'
        exit 77
    }
    if ($p.ExitCode -ne 0) { throw 'Native owned fixture failed; review exact receipts, no native capability approval.' }
    if ((Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash -cne $sha) { throw 'Native smoke executable changed.' }
    Write-Output "PASS: exact custom fixture marker/retired-target and independently owned test logger lifecycle only, source $ExpectedCommit, harness SHA-256 $sha. Not a game trace, FPS result or production capability."
} finally { $p.Dispose() }

# Separate, read-only installed manifest capability probe. No capture is enabled.
$probe = Start-Process -FilePath $exe -ArgumentList '--dxgi-manifest-only' -WorkingDirectory $work -PassThru -NoNewWindow
try {
    if (-not $probe.WaitForExit(30000)) { throw 'DXGI metadata query timed out; no manifest proof.' }
    if ($probe.ExitCode -eq 77) { Write-Output 'N/A: installed DXGI PresentStart manifest metadata unavailable. No native capture approval.' }
    elseif ($probe.ExitCode -ne 0) { throw 'DXGI manifest metadata verification failed; no native capture approval.' }
    else { Write-Output 'Read-only DXGI manifest field schema reported. This is not a trace or normalization proof.' }
    if ((Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash -cne $sha) { throw 'Native smoke executable changed.' }
} finally { $probe.Dispose() }
