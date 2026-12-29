[CmdletBinding(DefaultParameterSetName = 'Smoke')]
param(
    [Parameter(Mandatory = $true)]
    [string] $Executable,
    [Parameter(ParameterSetName = 'Smoke')]
    [ValidateRange(1, 120)]
    [int] $TimeoutSeconds = 30,
    [Parameter(ParameterSetName = 'Smoke')]
    [Parameter(Mandatory = $true, ParameterSetName = 'Verify')]
    [ValidatePattern('\A[0-9A-Fa-f]{64}\z')]
    [string] $ExpectedSha256,
    [Parameter(Mandatory = $true, ParameterSetName = 'Verify')]
    [switch] $VerifyOnly
)

$ErrorActionPreference = 'Stop'
$exe = Get-Item -LiteralPath $Executable
if ($exe -isnot [System.IO.FileInfo] -or $exe.Name -ine 'Opti.exe') {
    throw 'Provide a trusted, freshly built Opti.exe with --smoke-ui support.'
}
$hash = (Get-FileHash -LiteralPath $exe.FullName -Algorithm SHA256).Hash
if ($ExpectedSha256 -and $hash -ine $ExpectedSha256) {
    throw 'Opti.exe SHA-256 does not match the expected candidate.'
}
if ($VerifyOnly) {
    Write-Output "Opti.exe SHA-256 verified without running the executable: $hash"
    return
}
if (-not $IsWindows -or $env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows' -or $env:RUNNER_ARCH -cne 'X64') {
    throw 'This check requires native Windows and PowerShell 7.'
}

$process = Start-Process -FilePath $exe.FullName -ArgumentList '--smoke-ui' -PassThru
try {
    if (-not $process.WaitForExit($TimeoutSeconds * 1000)) {
        throw 'Opti UI did not finish in time.'
    }
    if ($process.ExitCode -ne 0) {
        throw "Opti UI smoke failed with exit code $($process.ExitCode)."
    }
    if ((Get-FileHash -LiteralPath $exe.FullName -Algorithm SHA256).Hash -ine $hash) {
        throw 'Opti.exe changed during the smoke check.'
    }
    Write-Output "Native Windows package smoke passed: WPF startup, host window and initial XAML layout. Opti.exe SHA-256: $hash"
}
finally {
    # Never reacquire a process by PID. A timeout fails this isolated hosted job; runner teardown owns cleanup.
    $process.Dispose()
}
