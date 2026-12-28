# Run with: pwsh -NoProfile -File ./tests/windows-first-run-checksum.ps1
$ErrorActionPreference = 'Stop'
# Standalone execution uses the same strict scope as build/stage-preview.ps1.
Set-StrictMode -Version Latest

# Exercise the exact copy/paste verifier. Never evaluate the process-launch part.
$doc = Get-Content -LiteralPath (Join-Path $PSScriptRoot '../docs/windows-first-run.txt') -Raw -Encoding UTF8
$sections = [regex]::Matches($doc, '(?m)^[ \t]*# SHA-256 verification begin[ \t]*\r?\n([\s\S]*?)^[ \t]*# SHA-256 verification end[ \t]*\r?$')
if ($sections.Count -ne 1) { throw 'Expected one checksum block in the first-run guide.' }
$tokens = $null
$errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseInput($sections[0].Groups[1].Value, [ref]$tokens, [ref]$errors)
if ($errors.Count -ne 0) { throw "Invalid checksum block: $($errors[0].Message)" }
foreach ($command in $ast.FindAll({ param($node) $node -is [System.Management.Automation.Language.CommandAst] }, $true)) {
    if ($command.GetCommandName() -notin @('Get-Content', 'Get-Item', 'Get-FileHash')) {
        throw 'Unexpected command in the read-only checksum block.'
    }
}
$verify = $ast.GetScriptBlock()

$testDir = Join-Path ([System.IO.Path]::GetTempPath()) "opti-first-run-$([guid]::NewGuid().ToString('N'))"
$null = New-Item -ItemType Directory -Path $testDir
Push-Location -LiteralPath $testDir
try {
    $filePath = Join-Path $testDir 'Opti.exe'
    $manifestPath = Join-Path $testDir 'SHA256SUMS.txt'
    # Plain, synthetic bytes, not a program.
    $original = [byte[]](17, 0, 29, 255)
    [System.IO.File]::WriteAllBytes($filePath, $original)
    $hash = (Get-FileHash -LiteralPath $filePath -Algorithm SHA256).Hash.ToLowerInvariant()
    $target = "$hash  Opti.exe"
    # Exact companion lines and order in the shipped v2.1.0 release; only the
    # Opti.exe digest is replaced with the digest of the local test fixture.
    $cli = '031c55d50429d686152ed16c7e0b711d6b3b519986a0024c42180b4055919069  opti-cli.exe'
    $dev = '52252497b99bf8f30fb2a75c64830daecde5531a791fabb16b867d04adbf39c3  Opti.Dev.exe'
    $multi = "$cli`r`n$dev`r`n$target`r`n"
    $otherHash = 'a' * 64
    $cases = @(
        @{ Name = 'published release shape, CRLF'; Text = $multi }
        @{ Name = 'single-file checkpoint, LF'; Text = "$target`n" }
        @{ Name = 'standard binary marker and upper-case digest'; Text = "$($hash.ToUpperInvariant()) *Opti.exe" }
        @{ Name = 'target may be first and no final newline'; Text = "$target`n$cli`n$dev" }
        @{ Name = 'missing exact basename'; Text = "$cli`n$dev"; Error = 'STOP: missing Opti.exe checksum' }
        @{ Name = 'similar basename'; Text = "$hash  BackupOpti.exe"; Error = 'STOP: missing Opti.exe checksum' }
        @{ Name = 'case-only target alias'; Text = "$hash  OPTI.EXE"; Error = 'STOP: missing Opti.exe checksum' }
        @{ Name = 'duplicate matching checksum'; Text = "$multi$target"; Error = 'STOP: duplicate SHA-256 filename' }
        @{ Name = 'duplicate conflicting checksum'; Text = "$multi$otherHash  Opti.exe"; Error = 'STOP: duplicate SHA-256 filename' }
        @{ Name = 'duplicate Windows basename alias'; Text = "$multi$hash  opti.EXE"; Error = 'STOP: duplicate SHA-256 filename' }
        @{ Name = 'wrong valid digest'; Text = "$otherHash  Opti.exe"; Error = 'STOP: SHA-256 mismatch (Opti.exe)' }
        @{ Name = 'bad hex row'; Text = "$('z' * 64)  Opti.exe"; Error = 'STOP: invalid SHA-256 manifest line' }
        @{ Name = 'short digest'; Text = "$($hash.Substring(1))  Opti.exe"; Error = 'STOP: invalid SHA-256 manifest line' }
        @{ Name = 'filename is not a path'; Text = "$target`n$hash  bundle/notes.txt"; Error = 'STOP: invalid SHA-256 manifest line' }
        @{ Name = 'whitespace is not part of filename'; Text = "$target "; Error = 'STOP: invalid SHA-256 manifest line' }
        @{ Name = 'empty manifest'; Text = ''; Error = 'STOP: missing Opti.exe checksum' }
        @{ Name = 'changed bytes with original manifest'; Text = $multi; ChangeBytes = $true; Error = 'STOP: SHA-256 mismatch (Opti.exe)' }
    )

    foreach ($case in $cases) {
        [System.IO.File]::WriteAllText($manifestPath, $case.Text, [System.Text.Encoding]::ASCII)
        if ($case.ContainsKey('ChangeBytes') -and $case['ChangeBytes']) { [System.IO.File]::WriteAllBytes($filePath, [byte[]](17, 0, 30, 255)) }
        else { [System.IO.File]::WriteAllBytes($filePath, $original) }
        $errorMessage = $null
        try { & $verify } catch { $errorMessage = $_.Exception.Message }
        $expectedError = $null
        if ($case.ContainsKey('Error')) { $expectedError = $case['Error'] }
        if ($errorMessage -cne $expectedError) {
            throw "$($case.Name): expected '$expectedError', got '$errorMessage'."
        }
        "PASS: $($case.Name)"
    }
}
finally {
    Pop-Location
    Remove-Item -LiteralPath $testDir -Recurse -Force
}
