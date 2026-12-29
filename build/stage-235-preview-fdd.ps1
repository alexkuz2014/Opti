[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{40}\z')][string]$ExpectedCommit,
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{40}\z')][string]$ExpectedTree,
    [Parameter(Mandatory)][ValidatePattern('\A[A-Za-z0-9._/-]{1,160}\z')][string]$ExpectedHeadRef,
    [Parameter(Mandatory)][ValidateRange(1,2147483647)][int]$ExpectedPrNumber,
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{40}\z')][string]$ExpectedBaseCommit,
    [Parameter(Mandatory)][string]$StageRoot,
    [switch]$FeedbackPreview,
    [switch]$Opti24Preview,
    [switch]$Opti24FeedbackPreview,
    [switch]$Opti24BrainPreview,
    [switch]$Opti24DiagnosticsPreview,
    [string]$PassiveBrainProofHead = '',
    [string]$Opti24ProductProofHead = ''
)
# Separate private 2.3.5/2.4 test stages. No runtime installation, release, upload or user/game collection.
# Feedback-only hosted Windows read-only test evidence is explicitly gated below.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (-not $IsWindows -or $env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_OS -cne 'Windows' -or -not $env:RUNNER_TEMP -or
    [System.Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne [System.Runtime.InteropServices.Architecture]::X64) {
    throw 'Private 2.3.5 FDD stage requires an isolated x64 Windows GitHub Actions runner.'
}
# The caller supplies the actual independently verified new PR number and approved exact Brain branch.
# Never consume older preview approvals or promotion events.
# Retention is only for this same-repository PR event and exact source, not a workflow dispatch or fork.
$allowedHeadRef = 'dots/opti-2.3.5-brain-preview-20261228'
$allowedBaseRef = 'dots/opti-2.3.0-engineering-20261228'
$version = '2.3.5-preview'
$materialPath = 'build/preview-235-test-materials'
$receiptPath = 'test-artifacts/private-test-receipt-235.json'
$variantArgs = @()
if (@($FeedbackPreview, $Opti24Preview, $Opti24FeedbackPreview, $Opti24BrainPreview, $Opti24DiagnosticsPreview).Where({ $_.IsPresent }).Count -gt 1) { throw 'Select only one exact private preview variant.' }
if (-not ($Opti24Preview -or $Opti24FeedbackPreview -or $Opti24BrainPreview -or $Opti24DiagnosticsPreview) -and $Opti24ProductProofHead -ne '') { throw 'The prior test configurations cannot consume the 2.4 product proof.' }
if ($Opti24Preview) {
    $allowedHeadRef = 'dots/opti-2.4.0-preview-20261228'
    $allowedBaseRef = 'dots/opti-2.3.5-feedback-preview-20261228'
    $version = '2.4.0-preview'
    $materialPath = 'build/preview-24-test-materials'
    $receiptPath = 'test-artifacts/private-test-receipt-24.json'
    $variantArgs = @('--opti24-preview')
    if ($ExpectedBaseCommit -cne '7cf263f174696bbfb78397c5e8413934f66921ac' -or
        $PassiveBrainProofHead -cne $ExpectedCommit -or $Opti24ProductProofHead -cne $ExpectedCommit -or
        $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:RUNNER_ARCH -cne 'X64' -or $env:GITHUB_RUN_ATTEMPT -cne '1') {
        throw '2.4 preview requires the delivered feedback base and positive exact-head passive and product gates on the first hosted x64 attempt.'
    }
} elseif ($Opti24FeedbackPreview) {
    $allowedHeadRef = 'dots/opti-2.4.0-feedback-preview-20261229'
    $allowedBaseRef = 'dots/opti-2.4.0-preview-20261228'
    $version = '2.4.0-preview.2'
    $materialPath = 'build/preview-24-feedback-test-materials'
    $receiptPath = 'test-artifacts/private-test-receipt-24-preview2.json'
    $variantArgs = @('--opti24-feedback-preview')
    if ($ExpectedBaseCommit -cne 'e62c151bdca901c5df95445b47bffa5e91e12ad4' -or
        $PassiveBrainProofHead -cne $ExpectedCommit -or $Opti24ProductProofHead -cne $ExpectedCommit -or
        $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:RUNNER_ARCH -cne 'X64' -or $env:GITHUB_RUN_ATTEMPT -cne '1') {
        throw '2.4 preview.2 requires the delivered 2.4 preview base and positive exact-head passive and product gates on the first hosted x64 attempt.'
    }
} elseif ($Opti24BrainPreview) {
    $allowedHeadRef = 'dots/opti-2.4.0-brain-preview3-20261229'
    $allowedBaseRef = 'dots/opti-2.4.0-feedback-preview-20261229'
    $version = '2.4.0-preview.3'
    $materialPath = 'build/preview-24-brain-test-materials'
    $receiptPath = 'test-artifacts/private-test-receipt-24-preview3.json'
    $variantArgs = @('--opti24-brain-preview')
    if ($ExpectedBaseCommit -cne '5bf00b7911624afce5ebcd3b2f7c69d6923a3197' -or
        $PassiveBrainProofHead -cne $ExpectedCommit -or $Opti24ProductProofHead -cne $ExpectedCommit -or
        $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:RUNNER_ARCH -cne 'X64' -or $env:GITHUB_RUN_ATTEMPT -cne '1') {
        throw '2.4 preview.3 requires the delivered 2.4 preview.2 base and positive exact-head passive and product gates on the first hosted x64 attempt.'
    }
} elseif ($Opti24DiagnosticsPreview) {
    $allowedHeadRef = 'dots/opti-2.4.0-diagnostics-preview4-20261229'
    $allowedBaseRef = 'dots/opti-2.4.0-brain-preview3-20261229'
    $version = '2.4.0-preview.4'
    $materialPath = 'build/preview-24-diagnostics-test-materials'
    $receiptPath = 'test-artifacts/private-test-receipt-24-preview4.json'
    $variantArgs = @('--opti24-diagnostics-preview')
    if ($ExpectedBaseCommit -cne '2a38019d53ca725092f6b56a30b90b980f9c3a9e' -or
        $PassiveBrainProofHead -cne $ExpectedCommit -or $Opti24ProductProofHead -cne $ExpectedCommit -or
        $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:RUNNER_ARCH -cne 'X64' -or $env:GITHUB_RUN_ATTEMPT -cne '1') {
        throw '2.4 preview.4 requires the delivered 2.4 preview.3 base and positive exact-head passive and product gates on the first hosted x64 attempt.'
    }
} elseif ($FeedbackPreview) {
    $allowedHeadRef = 'dots/opti-2.3.5-feedback-preview-20261228'
    $allowedBaseRef = 'dots/opti-2.3.5-brain-preview-20261228'
    $version = '2.3.5-preview.2'
    $materialPath = 'build/preview-235-feedback-test-materials'
    $receiptPath = 'test-artifacts/private-test-receipt-235-preview2.json'
    $variantArgs = @('--feedback-preview')
    if ($ExpectedBaseCommit -cne '50520c90f85e8dd526b8dd41e76d177a4a902d2b' -or $PassiveBrainProofHead -cne $ExpectedCommit) {
        throw 'Feedback preview requires the immutable delivered Brain base and positive exact-head passive observation gate.'
    }
} elseif ($PassiveBrainProofHead -ne '') {
    throw 'The original private preview does not accept a feedback proof parameter.'
}
if ($ExpectedHeadRef -cne $allowedHeadRef -or $ExpectedBaseCommit -cmatch '\A0{40}\z' -or $env:GITHUB_EVENT_NAME -cne 'pull_request' -or $env:GITHUB_REPOSITORY_ID -cne '1449877776' -or
    $env:GITHUB_REPOSITORY -ine 'alexkuz2014/Opti' -or -not $env:GITHUB_EVENT_PATH -or
    $env:GITHUB_RUN_ID -cnotmatch '\A[1-9][0-9]{0,18}\z' -or $env:GITHUB_RUN_ATTEMPT -cnotmatch '\A[1-9][0-9]{0,18}\z') {
    throw 'Private 2.3.5 test stage requires exact same-repository PR runner identity.'
}
$event = Get-Content -LiteralPath $env:GITHUB_EVENT_PATH -Raw | ConvertFrom-Json
$pr = $event.pull_request
if ([string]$event.repository.id -cne '1449877776' -or [string]$pr.head.repo.id -cne '1449877776' -or
    [string]$pr.base.repo.id -cne '1449877776' -or [int]$event.number -ne $ExpectedPrNumber -or [int]$pr.number -ne $ExpectedPrNumber -or $pr.base.ref -cne $allowedBaseRef -or $pr.base.sha -cne $ExpectedBaseCommit -or $pr.head.ref -cne $ExpectedHeadRef -or
    $pr.head.sha -cne $ExpectedCommit -or $event.action -cnotin @('opened','reopened','synchronize','ready_for_review')) {
    throw 'Private 2.3.5 stage event head/base/ref differs from pinned input.'
}
if (($Opti24Preview -or $Opti24FeedbackPreview -or $Opti24BrainPreview -or $Opti24DiagnosticsPreview) -and $event.action -cne 'opened') { throw '2.4 preview requires a newly opened, independently approved exact PR.' }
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
    if ((GitValue @('-C',$Path,'rev-parse','HEAD')) -cne $ExpectedCommit -or
        (GitValue @('-C',$Path,'rev-parse','HEAD^{tree}')) -cne $script:tree -or
        (GitValue @('-C',$Path,'status','--porcelain','--untracked-files=normal')) -ne '') { throw 'Wrong or dirty preview source.' }
}
$tree = $ExpectedTree
VerifyCheckout $repo
$sourceProps = [xml](Get-Content -LiteralPath 'Directory.Build.props' -Raw)
$sourceVersions = @($sourceProps.SelectNodes('/Project/PropertyGroup/Version'))
if ($sourceVersions.Count -ne 1 -or $sourceVersions[0].InnerText -cne $version) { throw "Source must already declare the exact new 2.3.5-preview variant ($version); no relabeling." }
if ((& dotnet --version).Trim() -cne '10.0.405' -or $LASTEXITCODE -ne 0) { throw 'Unexpected .NET SDK.' }
$runtimes = @(& dotnet --list-runtimes)
if ($LASTEXITCODE -ne 0 -or -not ($runtimes -match '^Microsoft\.NETCore\.App 10\.0\.16 \[') -or
    -not ($runtimes -match '^Microsoft\.WindowsDesktop\.App 10\.0\.16 \[')) {
    throw 'Required official x64 .NET Desktop Runtime 10.0.16 and base runtime are not installed on this runner. No installation will be attempted.'
}
# Do not copy machine-local runtime paths into the evidence.
$sdkRoot = Split-Path -Parent (Get-Command dotnet).Source
$runnerRoot = [IO.Path]::GetFullPath($env:RUNNER_TEMP).TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
$stage = [IO.Path]::GetFullPath($StageRoot)
if ((Test-Path -LiteralPath $stage) -or -not $stage.StartsWith($runnerRoot,[StringComparison]::OrdinalIgnoreCase) -or
    $stage.StartsWith($repo + [IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase)) {
    throw 'Use an absent staging directory under isolated RUNNER_TEMP, outside source.'
}
# Root-first, refuse any existing linked/reparse/non-directory ancestor of the absent stage.
$parents = [Collections.Generic.Stack[IO.DirectoryInfo]]::new()
for ($parent = [IO.DirectoryInfo]::new($stage); $null -ne $parent; $parent = $parent.Parent) { $parents.Push($parent) }
foreach ($parent in $parents) {
    if (-not (Test-Path -LiteralPath $parent.FullName)) { break }
    $entry = Get-Item -LiteralPath $parent.FullName -Force
    if ($entry -isnot [IO.DirectoryInfo] -or ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw 'Private stage ancestor is not an ordinary directory.'
    }
}
foreach ($part in 'sources','input-records','binaries','profiles','publish','extract','nuget','report-smoke','host-package') {
    [IO.Directory]::CreateDirectory((Join-Path $stage $part)) | Out-Null
}
$env:NUGET_PACKAGES = Join-Path $stage 'nuget'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$env:OPTI_DATA_DIR = Join-Path $stage 'profiles/static'
[IO.Directory]::CreateDirectory($env:OPTI_DATA_DIR) | Out-Null
# The required small FDD apphost is separately checked against a pinned official signed NuGet archive.
# This is a build-time package download, not a desktop-runtime/installer download or installation.
$hostName = 'microsoft.netcore.app.host.win-x64.10.0.16.nupkg'
$hostArchive = Join-Path $stage ('host-package/' + $hostName)
Invoke-WebRequest -Uri ('https://api.nuget.org/v3-flatcontainer/microsoft.netcore.app.host.win-x64/10.0.16/' + $hostName) -OutFile $hostArchive
if ((Get-FileHash -LiteralPath $hostArchive -Algorithm SHA256).Hash.ToLowerInvariant() -cne 'd62e00bbc67dcf36519f938fc36cda246da8db8c06ac9df98f31bac9b3206555') { throw 'Unexpected official host archive.' }
Checked dotnet @('nuget','verify',$hostArchive,'--all')
Checked python @('-B','-m','unittest','discover','-s','tests/release','-p','test_preview_fdd_inventory.py')
Checked python @('-B','-m','unittest','discover','-s','tests/release','-p','test_preview_23_private_stage.py')
Checked python @('-B','-m','unittest','discover','-s','tests/release','-p','test_preview_235_private_stage.py')
if ($FeedbackPreview -or $Opti24Preview -or $Opti24FeedbackPreview -or $Opti24BrainPreview -or $Opti24DiagnosticsPreview) { Checked python @('-B','-m','unittest','discover','-s','tests/release','-p','test_preview_235_feedback_private_stage.py') }
if ($Opti24Preview -or $Opti24FeedbackPreview -or $Opti24BrainPreview -or $Opti24DiagnosticsPreview) { Checked python @('-B','-m','unittest','discover','-s','tests/release','-p','test_preview_24_private_stage.py') }
if ($Opti24FeedbackPreview -or $Opti24BrainPreview -or $Opti24DiagnosticsPreview) { Checked python @('-B','-m','unittest','discover','-s','tests/release','-p','test_preview_24_feedback_private_stage.py') }
if ($Opti24BrainPreview -or $Opti24DiagnosticsPreview) { Checked python @('-B','-m','unittest','discover','-s','tests/release','-p','test_preview_24_brain_private_stage.py') }
if ($Opti24DiagnosticsPreview) { Checked python @('-B','-m','unittest','discover','-s','tests/release','-p','test_preview_24_diagnostics_private_stage.py') }
$names = @{ordinary='Opti.exe'; dev='Opti.Dev.exe'}
$hashes = @{}
$common = @("-p:Version=$version", "-p:SourceRevisionId=$ExpectedCommit", '-p:IncludeSourceRevisionInInformationalVersion=true',
    '-p:OptiBlockUnsafeLegacyEtw=true','-p:OptiIncludeExperimentalCapture=true','-p:OptiPublicUpdateChannel=false', '-p:ContinuousIntegrationBuild=true',
    '-p:PublishSingleFile=true','-p:EnableCompressionInSingleFile=false','-p:IncludeAllContentForSelfExtract=true','-p:DebugType=none','-p:DebugSymbols=false')
foreach ($variant in 'ordinary','dev') {
    $source = Join-Path $stage "sources/$variant"
    Checked git @('-C',$repo,'worktree','add','--detach',$source,$ExpectedCommit)
    VerifyCheckout $source
    Push-Location $source
    try {
        $devFlag = if ($variant -eq 'dev') { 'true' } else { 'false' }
        $out = Join-Path $stage "publish/$variant"
        $record = Join-Path $stage "input-records/$variant.txt"
        $targets = Join-Path $source 'build/preview-fdd-inputs.targets'
        Checked dotnet (@('publish','src/Opti.App/Opti.App.csproj','-c','Release','-r','win-x64','--self-contained','false',
            '--source','https://api.nuget.org/v3/index.json','--nologo','-m:1','-o',$out) + $common + @("-p:DevBuild=$devFlag", "-p:CustomAfterMicrosoftCommonTargets=$targets", "-p:OptiFddInputRecord=$record"))
        $file = Join-Path $out 'Opti.exe'
        if (-not (Test-Path -LiteralPath $record -PathType Leaf) -or -not (Test-Path -LiteralPath $file -PathType Leaf) -or
            @(Get-ChildItem -LiteralPath $out -Force).Count -ne 1) { throw 'Missing FDD single-file or exact inputs.' }
        $hash = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant()
        $dest = Join-Path $stage ('binaries/' + $names[$variant])
        Copy-Item -LiteralPath $file -Destination $dest
        if ((Get-FileHash -LiteralPath $dest -Algorithm SHA256).Hash.ToLowerInvariant() -cne $hash) { throw 'FDD staged copy differs.' }
        $hashes[$variant] = $hash
        VerifyCheckout $source
    } finally { Pop-Location }
}
# Prove exact package/host/member bytes and metadata *before* starting either hidden UI.
Checked python (@('-B',(Join-Path $repo 'build/preview-235-private-stage.py'),'prepare','--root',$stage,'--nuget-cache',$env:NUGET_PACKAGES,'--sdk-root',$sdkRoot,'--commit',$ExpectedCommit,'--tree',$tree,'--ci-run',$env:GITHUB_RUN_ID,'--ci-attempt',$env:GITHUB_RUN_ATTEMPT,'--expected-pr-number',([string]$ExpectedPrNumber),'--expected-head-ref',$ExpectedHeadRef,'--expected-base-commit',$ExpectedBaseCommit) + $variantArgs)
$inspectorOut = Join-Path $stage 'metadata-inspector'
Checked dotnet @('build','build/preview-metadata/PreviewMetadata.csproj','-c','Release','--nologo','-m:1','-o',$inspectorOut)
$evidence = Join-Path $stage 'evidence'
foreach ($variant in 'ordinary','dev') {
    & dotnet (Join-Path $inspectorOut 'PreviewMetadata.dll') (Join-Path $stage "inspect/$variant") $ExpectedCommit $variant $version |
        Set-Content -LiteralPath (Join-Path $evidence "metadata-$variant.json") -Encoding utf8
    if ($LASTEXITCODE -ne 0) { throw 'FDD embedded metadata verification failed.' }
}
foreach ($variant in 'ordinary','dev') {
    $source = Join-Path $stage "sources/$variant"
    $out = Join-Path $stage "publish/$variant"
    $file = Join-Path $out 'Opti.exe'
    $env:OPTI_DATA_DIR = Join-Path $stage "profiles/$variant"
    $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR = Join-Path $stage "extract/$variant"
    [IO.Directory]::CreateDirectory($env:OPTI_DATA_DIR) | Out-Null
    [IO.Directory]::CreateDirectory($env:DOTNET_BUNDLE_EXTRACT_BASE_DIR) | Out-Null
    & (Join-Path $source 'build/windows-ui-smoke.ps1') -Executable $file -ExpectedSha256 $hashes[$variant]
    if (@(Get-ChildItem -LiteralPath $env:OPTI_DATA_DIR -Force).Count -ne 0 -or @(Get-ChildItem -LiteralPath $out -Force).Count -ne 1 -or
        (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant() -cne $hashes[$variant]) { throw 'Hidden FDD smoke changed product bytes/state.' }
}
# The existing early synthetic DEV report contract is checked on the actual copied bytes. No profile/report uploaded.
foreach ($variant in 'ordinary','dev') {
    $dir = Join-Path $stage "report-smoke/$variant"
    [IO.Directory]::CreateDirectory($dir) | Out-Null
    $file = Join-Path $dir $names[$variant]
    Copy-Item -LiteralPath (Join-Path $stage ('binaries/' + $names[$variant])) -Destination $file
    if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant() -cne $hashes[$variant]) { throw 'FDD report smoke copy differs.' }
    $env:OPTI_DATA_DIR = Join-Path $stage "profiles/report-$variant"
    $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR = Join-Path $stage "extract/report-$variant"
    [IO.Directory]::CreateDirectory($env:OPTI_DATA_DIR) | Out-Null
    [IO.Directory]::CreateDirectory($env:DOTNET_BUNDLE_EXTRACT_BASE_DIR) | Out-Null
    $p = Start-Process -FilePath $file -ArgumentList '--smoke-dev-report' -WorkingDirectory $dir -PassThru
    try {
        if (-not $p.WaitForExit(30000)) { throw 'FDD synthetic report smoke timed out.' }
        $expectedExit = if ($variant -eq 'dev') { 0 } else { 2 }
        if ($p.ExitCode -ne $expectedExit) { throw 'Unexpected FDD synthetic report smoke exit code.' }
    } finally { if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }; $p.Dispose() }
    if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant() -cne $hashes[$variant] -or
        @(Get-ChildItem -LiteralPath $env:OPTI_DATA_DIR -Force).Count -ne 0) { throw 'FDD report smoke changed candidate/profile.' }
    $all = @(Get-ChildItem -LiteralPath $dir -Recurse -Force | ForEach-Object { [IO.Path]::GetRelativePath($dir,$_.FullName).Replace('\','/') })
    $wanted = if ($variant -eq 'dev') { @($names[$variant], 'Opti.Dev-report', 'Opti.Dev-report/report-01.json') } else { @($names[$variant]) }
    if (@(Compare-Object $all $wanted).Count -ne 0) { throw 'Unexpected FDD report smoke files.' }
    if ($variant -eq 'dev') {
        Checked python (@('-B',(Join-Path $repo 'build/preview-235-private-stage.py'),'verify-dev-report','--report',(Join-Path $dir 'Opti.Dev-report/report-01.json'),'--commit',$ExpectedCommit) + $variantArgs)
    }
}
[ordered]@{
    ordinarySha256=$hashes.ordinary; devSha256=$hashes.dev; ordinaryHiddenUiPassed=$true; devHiddenUiPassed=$true;
    desktopRuntimeVerified=$true; devSyntheticReportPassed=$true; ordinaryDevReportRefused=$true; nativeCaptureRan=$false
} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $evidence 'smoke.json') -Encoding utf8
if ($FeedbackPreview -or $Opti24Preview -or $Opti24FeedbackPreview -or $Opti24BrainPreview -or $Opti24DiagnosticsPreview) {
    # Exact same-head, isolated, read-only native counter proof. The pass cannot be a silent opt-out.
    # Keep console/TRX local to the runner; retain only fixed marker dispositions and immutable source/CI identity.
    $nativeProofDir = Join-Path $stage 'workload-native-test'
    [IO.Directory]::CreateDirectory($nativeProofDir) | Out-Null
    $env:OPTI_DATA_DIR = Join-Path $stage 'profiles/workload-native-test'
    [IO.Directory]::CreateDirectory($env:OPTI_DATA_DIR) | Out-Null
    $nativeLog = Join-Path $nativeProofDir 'console.log'
    $filter = 'Opti.Tests.WorkloadResourceEvidenceTests.WindowsOptInReadOnlySmoke'
    $env:OPTI_WORKLOAD_RESOURCE_WINDOWS_SMOKE = '1'
    try {
        dotnet test tests/Opti.Tests/Opti.Tests.csproj -c Release --nologo '-p:DevBuild=false' --filter "FullyQualifiedName=$filter" --results-directory $nativeProofDir --logger 'trx;LogFileName=workload.trx' --logger 'console;verbosity=detailed' | Tee-Object -FilePath $nativeLog
        if ($LASTEXITCODE -ne 0) { throw 'Actual native workload read-only test failed.' }
    } finally { Remove-Item Env:OPTI_WORKLOAD_RESOURCE_WINDOWS_SMOKE -ErrorAction SilentlyContinue }
    $trx = [xml](Get-Content -LiteralPath (Join-Path $nativeProofDir 'workload.trx') -Raw)
    $rows = @($trx.SelectNodes('//*[local-name()="UnitTestResult"]'))
    if ($rows.Count -ne 1 -or $rows[0].GetAttribute('testName') -cne $filter -or $rows[0].GetAttribute('outcome') -cne 'Passed') {
        throw 'Missing exact passed workload TRX test.'
    }
    function MarkerCount([string]$Marker) {
        return @(Select-String -LiteralPath $nativeLog -CaseSensitive -Pattern ('^\s*' + [regex]::Escape($Marker) + '\s*$')).Count
    }
    $own = MarkerCount 'OPTI_WORKLOAD_RESOURCE_NATIVE_SELF_READ_POSITIVE'
    $cohort = MarkerCount 'OPTI_WORKLOAD_RESOURCE_NATIVE_COHORT_ACCEPTED'
    $resident = MarkerCount 'OPTI_WORKLOAD_RESOURCE_NATIVE_PRIVATE_RESIDENT_AVAILABLE'
    $unknownResident = MarkerCount 'OPTI_WORKLOAD_RESOURCE_NATIVE_PRIVATE_RESIDENT_NOT_CONFIRMED'
    if ($own -ne 1 -or $cohort -ne 1 -or ($resident + $unknownResident) -ne 1) {
        throw 'Positive own-read and production cohort receipt (with explicit EX2 coverage) is required; skipped/unavailable/duplicated markers are not accepted.'
    }
    $coverage = if ($resident -eq 1) { 'available-on-own-process' } else { 'not-confirmed' }
    [ordered]@{
        schema='opti.windows.readonly-workload-proof.v1'
        source=[ordered]@{commit=$ExpectedCommit; tree=$ExpectedTree; version=$version; sdk='10.0.405'}
        ci=[ordered]@{runId=$env:GITHUB_RUN_ID; runAttempt=$env:GITHUB_RUN_ATTEMPT; repositoryId='1449877776';
            prNumber=$ExpectedPrNumber; headRef=$ExpectedHeadRef; baseRef=$allowedBaseRef; baseSha=$ExpectedBaseCommit}
        passiveBrainPositive=$true; ownProcessCountersPositive=$true; productionCohortAccepted=$true; privateResidentCoverage=$coverage
    } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $evidence 'workload-native-proof.json') -Encoding utf8
    VerifyCheckout $repo
}
VerifyCheckout $repo
# Only these verified binary/notice bytes and static evidence enter the distinct private test artifact.
# No synthetic report/profile, raw publish directory, old approval manifest or public release receipt is retained.
Checked python (@('-B',(Join-Path $repo 'build/preview-235-private-stage.py'),'finalize-and-pack','--root',$stage,
    '--notice-source',(Join-Path $repo 'build/fdd-notice-materials'),'--material-source',(Join-Path $repo $materialPath),
    '--commit',$ExpectedCommit,'--tree',$ExpectedTree,'--ci-run',$env:GITHUB_RUN_ID,'--ci-attempt',$env:GITHUB_RUN_ATTEMPT,
    '--expected-pr-number',([string]$ExpectedPrNumber),'--expected-head-ref',$ExpectedHeadRef,'--expected-base-commit',$ExpectedBaseCommit) + $variantArgs)
VerifyCheckout $repo
$manifest = (Get-FileHash -LiteralPath (Join-Path $stage $receiptPath) -Algorithm SHA256).Hash.ToLowerInvariant()
Write-Output "Private $version FDD test-only receipt SHA-256: $manifest. No release or distribution approval. Retain only test-artifacts/ after explicit CI authorization."
