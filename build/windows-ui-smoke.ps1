param(
    [Parameter(Mandatory = $true)]
    [string] $Executable,
    [ValidateRange(1, 120)]
    [int] $TimeoutSeconds = 30
)

$ErrorActionPreference = 'Stop'
if (-not $IsWindows) {
    throw 'This check requires native Windows and PowerShell 7.'
}

$exe = Get-Item -LiteralPath $Executable
if ($exe.PSIsContainer -or $exe.Name -ine 'Opti.exe') {
    throw 'Provide a trusted, freshly built Opti.exe with --smoke-ui support.'
}
$process = Start-Process -FilePath $exe.FullName -ArgumentList '--smoke-ui' -PassThru
try {
    if (-not $process.WaitForExit($TimeoutSeconds * 1000)) {
        throw 'Opti UI did not finish in time.'
    }
    if ($process.ExitCode -ne 0) {
        throw "Opti UI smoke failed with exit code $($process.ExitCode)."
    }
    Write-Output 'Native Windows package smoke passed: WPF startup, host window and initial XAML layout.'
}
finally {
    if (-not $process.HasExited) { Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue }
    $process.Dispose()
}
