# Synthetic bytes only. No executable image or Windows settings are used.
$ErrorActionPreference = 'Stop'
$root = Join-Path ([System.IO.Path]::GetTempPath()) "opti-smoke-hash-$([Guid]::NewGuid().ToString('N'))"
$smoke = Join-Path $PSScriptRoot '../build/windows-ui-smoke.ps1'
try {
    [System.IO.Directory]::CreateDirectory($root) | Out-Null
    $candidate = Join-Path $root 'Opti.exe'
    [System.IO.File]::WriteAllText($candidate, 'The Opti test fixture is not executable.')
    $hash = (Get-FileHash -LiteralPath $candidate -Algorithm SHA256).Hash

    $result = & $smoke -Executable $candidate -ExpectedSha256 $hash.ToLowerInvariant() -VerifyOnly
    if ($result -notlike "*without running the executable: $hash") {
        throw "Unexpected verify-only output: $result"
    }

    [System.IO.File]::AppendAllText($candidate, 'A different candidate.')
    $failed = $false
    try {
        # Normal mode must stop before any attempt to run a mismatched candidate.
        & $smoke -Executable $candidate -ExpectedSha256 $hash
    }
    catch {
        if ($_.Exception.Message -ne 'Opti.exe SHA-256 does not match the expected candidate.') { throw }
        $failed = $true
    }
    if (-not $failed) { throw 'A mismatched candidate was accepted.' }
    Write-Output 'Verified exact candidate SHA-256, rejected changed bytes before startup.'
}
finally {
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}
