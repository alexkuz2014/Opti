[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{40}\z')][string]$ExpectedCommit,
    [Parameter(Mandatory)][string]$StageRoot
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (-not $IsWindows) { throw 'Preview staging requires an isolated Windows runner.' }
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
Set-Location $repo
function Checked([string]$Command, [string[]]$Arguments) {
    & $Command @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Command failed." }
}
function GitValue([string[]]$Arguments) {
    $v = & git @Arguments
    if ($LASTEXITCODE -ne 0) { throw 'Git source verification failed.' }
    return ($v | Out-String).Trim()
}
function VerifyCheckout([string]$Path) {
    if ((GitValue @('-C', $Path, 'rev-parse', 'HEAD')) -cne $ExpectedCommit) { throw 'Wrong checked-out source commit.' }
    if ((GitValue @('-C', $Path, 'rev-parse', 'HEAD^{tree}')) -cne $script:tree) { throw 'Wrong source tree.' }
    if ((GitValue @('-C', $Path, 'status', '--porcelain', '--untracked-files=normal')) -ne '') { throw 'Preview checkout has uncommitted changes.' }
}
$tree = GitValue @('rev-parse', 'HEAD^{tree}')
VerifyCheckout $repo
$version = '2.2.0-preview'
if (([xml](Get-Content -LiteralPath 'Directory.Build.props' -Raw)).Project.PropertyGroup.Version -cne $version) { throw 'Preview source version must be exact.' }
if ((& dotnet --version).Trim() -cne '10.0.405' -or $LASTEXITCODE -ne 0) { throw 'Unexpected .NET SDK.' }
$stage = [IO.Path]::GetFullPath($StageRoot)
if ((Test-Path -LiteralPath $stage) -or $stage.StartsWith($repo + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Use an absent staging directory outside the source checkout.'
}
[IO.Directory]::CreateDirectory($stage) | Out-Null
foreach ($dir in 'sources','input-records','binaries','profiles','publish','extract','nuget','report-smoke') { [IO.Directory]::CreateDirectory((Join-Path $stage $dir)) | Out-Null }
$env:NUGET_PACKAGES = Join-Path $stage 'nuget'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$env:OPTI_DATA_DIR = Join-Path $stage 'profiles/test'
[IO.Directory]::CreateDirectory($env:OPTI_DATA_DIR) | Out-Null
$sdkRoot = Split-Path -Parent (Get-Command dotnet).Source
$common = @("-p:Version=$version", "-p:SourceRevisionId=$ExpectedCommit", '-p:IncludeSourceRevisionInInformationalVersion=true',
    '-p:OptiBlockUnsafeLegacyEtw=true', '-p:OptiIncludeExperimentalCapture=true', '-p:OptiPublicUpdateChannel=false', '-p:ContinuousIntegrationBuild=true')
$testFlags = $common + @('-p:DevBuild=false')
# Product tests, separate experiment, existing hash guard and synthetic static release tests; no live optimizer run.
& (Join-Path $repo 'tests/windows-first-run-checksum.ps1')
& (Join-Path $repo 'tests/windows-smoke-artifact.ps1')
Checked python @('-B','-m','unittest','discover','-s','tests/release')
Checked dotnet (@('test','-c','Release','--nologo','-m:1') + $testFlags)
Checked dotnet (@('test','experiments/AntiStutterCapture/Tests/Opti.AntiStutterCapture.Experimental.Tests.csproj','-c','Release','--nologo','-m:1') + $testFlags)
VerifyCheckout $repo

$names = @{ ordinary='Opti.exe'; dev='Opti.Dev.exe'; cli='opti-cli.exe' }
$hashes = @{}
foreach ($variant in 'ordinary','dev','cli') {
    $source = Join-Path $stage "sources/$variant"
    Checked git @('-C',$repo,'worktree','add','--detach',$source,$ExpectedCommit)
    VerifyCheckout $source
    Push-Location $source
    try {
        $project = if ($variant -eq 'cli') { 'src/Opti.Cli/Opti.Cli.csproj' } else { 'src/Opti.App/Opti.App.csproj' }
        $devFlag = if ($variant -eq 'dev') { 'true' } else { 'false' }
        $flags = $common + @("-p:DevBuild=$devFlag", '-p:DebugType=none', '-p:DebugSymbols=false')
        $out = Join-Path $stage "publish/$variant"
        $record = Join-Path $stage "input-records/$variant.txt"
        $targets = Join-Path $source 'build/preview-evidence.targets'
        Checked dotnet (@('publish',$project,'-c','Release','-r','win-x64','--self-contained','true','--nologo','-m:1','-o',$out) + $flags + @("-p:CustomAfterMicrosoftCommonTargets=$targets", "-p:OptiPreviewInputRecord=$record"))
        if (-not (Test-Path -LiteralPath $record -PathType Leaf)) { throw 'Exact publish input record is missing.' }
        $file = Join-Path $out $(if ($variant -eq 'cli') { 'opti-cli.exe' } else { 'Opti.exe' })
        $published = @(Get-ChildItem -LiteralPath $out -Force)
        if ($published.Count -ne 1 -or $published[0].FullName -ine $file) { throw 'Portable publication is not exactly one file.' }
        $hash = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($variant -ne 'cli') {
            $env:OPTI_DATA_DIR = Join-Path $stage "profiles/$variant"
            $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR = Join-Path $stage "extract/$variant"
            [IO.Directory]::CreateDirectory($env:OPTI_DATA_DIR) | Out-Null
            [IO.Directory]::CreateDirectory($env:DOTNET_BUNDLE_EXTRACT_BASE_DIR) | Out-Null
            & (Join-Path $source 'build/windows-ui-smoke.ps1') -Executable $file -ExpectedSha256 $hash
            if (@(Get-ChildItem -LiteralPath $env:OPTI_DATA_DIR -Force).Count -ne 0 -or @(Get-ChildItem -LiteralPath $out -Force).Count -ne 1) {
                throw 'Hidden smoke wrote unexpected Opti state or diagnostics.'
            }
        }
        if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant() -cne $hash) { throw 'Candidate bytes changed.' }
        $dest = Join-Path $stage ('binaries/' + $names[$variant])
        Copy-Item -LiteralPath $file -Destination $dest
        if ((Get-FileHash -LiteralPath $dest -Algorithm SHA256).Hash.ToLowerInvariant() -cne $hash) { throw 'Staged copy hash differs.' }
        $hashes[$variant] = $hash
        VerifyCheckout $source
    }
    finally { Pop-Location }
}
# Separate pre-service synthetic DEV report smoke on EXACT copied candidate bytes. Never open the ordinary UI,
# never run analysis/probes; do not place the report, extraction directory, or profile in evidence.
foreach ($variant in 'ordinary','dev') {
    $dir = Join-Path $stage "report-smoke/$variant"
    [IO.Directory]::CreateDirectory($dir) | Out-Null
    $file = Join-Path $dir $names[$variant]
    Copy-Item -LiteralPath (Join-Path $stage ('binaries/' + $names[$variant])) -Destination $file
    if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant() -cne $hashes[$variant]) { throw 'Report smoke copy differs.' }
    $env:OPTI_DATA_DIR = Join-Path $stage "profiles/report-$variant"
    $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR = Join-Path $stage "extract/report-$variant"
    [IO.Directory]::CreateDirectory($env:OPTI_DATA_DIR) | Out-Null
    [IO.Directory]::CreateDirectory($env:DOTNET_BUNDLE_EXTRACT_BASE_DIR) | Out-Null
    $p = Start-Process -FilePath $file -ArgumentList '--smoke-dev-report' -WorkingDirectory $dir -PassThru
    try {
        if (-not $p.WaitForExit(30000)) { throw 'Synthetic report smoke did not finish in time.' }
        $expectedExit = if ($variant -eq 'dev') { 0 } else { 2 }
        if ($p.ExitCode -ne $expectedExit) { throw 'Unexpected synthetic report smoke exit code.' }
    }
    finally { if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }; $p.Dispose() }
    if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant() -cne $hashes[$variant] -or
        @(Get-ChildItem -LiteralPath $env:OPTI_DATA_DIR -Force).Count -ne 0) { throw 'Report smoke changed the candidate or profile.' }
    $all = @(Get-ChildItem -LiteralPath $dir -Recurse -Force | ForEach-Object { [IO.Path]::GetRelativePath($dir,$_.FullName).Replace('\','/') })
    $wanted = if ($variant -eq 'dev') { @($names[$variant], 'Opti.Dev-report', 'Opti.Dev-report/report-01.json') } else { @($names[$variant]) }
    if (@(Compare-Object $all $wanted).Count -ne 0) { throw 'Unexpected report smoke files.' }
    if ($variant -eq 'dev') {
        Checked python @('-B',(Join-Path $repo 'build/preview-evidence.py'),'verify-dev-report','--report',(Join-Path $dir 'Opti.Dev-report/report-01.json'),'--commit',$ExpectedCommit)
    }
}
# Extract only the expected managed assemblies into a private work directory; do not upload them.
Checked python @('-B',(Join-Path $repo 'build/preview-evidence.py'),'prepare','--root',$stage,'--nuget-cache',$env:NUGET_PACKAGES,'--sdk-root',$sdkRoot,'--commit',$ExpectedCommit,'--tree',$tree)
$inspectorOut = Join-Path $stage 'metadata-inspector'
Checked dotnet @('build','build/preview-metadata/PreviewMetadata.csproj','-c','Release','--nologo','-m:1','-o',$inspectorOut)
$evidence = Join-Path $stage 'evidence'
foreach ($variant in 'ordinary','dev','cli') {
    & dotnet (Join-Path $inspectorOut 'PreviewMetadata.dll') (Join-Path $stage "inspect/$variant") $ExpectedCommit $variant |
        Set-Content -LiteralPath (Join-Path $evidence "metadata-$variant.json") -Encoding utf8
    if ($LASTEXITCODE -ne 0) { throw 'Embedded metadata verification failed.' }
}
[ordered]@{
    ordinarySha256=$hashes.ordinary; devSha256=$hashes.dev; ordinaryHiddenUiPassed=$true; devHiddenUiPassed=$true;
    productTestsPassed=$true; experimentTestsPassed=$true; staticTestsPassed=$true;
    devReportFixtureOnly=$true; devSyntheticReportPassed=$true; ordinaryDevReportRefused=$true; nativeCaptureRan=$false
} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $evidence 'smoke.json') -Encoding utf8
$notes = Join-Path $repo 'docs/release-notes/v2.2.0-preview.md'
if (-not (Test-Path -LiteralPath $notes -PathType Leaf)) { throw 'Exact preview release notes are missing.' }
Copy-Item -LiteralPath $notes -Destination (Join-Path $evidence 'RELEASE-NOTES.md')
Copy-Item -LiteralPath (Join-Path $repo 'THIRD-PARTY-NOTICES.md') -Destination (Join-Path $evidence 'THIRD-PARTY-NOTICES.md')
Checked python @('-B',(Join-Path $repo 'build/preview-evidence.py'),'finalize','--root',$stage)
VerifyCheckout $repo
$manifest = (Get-FileHash -LiteralPath (Join-Path $evidence 'candidate.json') -Algorithm SHA256).Hash.ToLowerInvariant()
if ($env:GITHUB_STEP_SUMMARY) {
    @("### 2.2.0-preview static review only", "- Exact checked-out source: $ExpectedCommit", "- Tree: $tree", "- Candidate evidence SHA-256: $manifest",
      "- Ordinary hidden smoke SHA-256: $($hashes.ordinary)", "- DEV hidden smoke SHA-256: $($hashes.dev)", "- CLI SHA-256 (static): $($hashes.cli)",
      '- No native ETW, real collection, release, or redistribution approval. Separate notice/right review is required.') |
      Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Encoding utf8
}
