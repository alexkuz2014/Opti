[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{40}\z')][string]$ExpectedCommit,
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{40}\z')][string]$ExpectedTree,
    [Parameter(Mandatory)][string]$StageRoot,
    [Parameter(Mandatory)][string]$ProductProofHead,
    [Parameter(Mandatory)][string]$PassiveProofHead,
    [Parameter(Mandatory)][string]$HardwareProofHead,
    [Parameter(Mandatory)][string]$HardwareProofJson
)
# Isolated nonpublishing candidate assembly. Exact predecessor/ref authorization lives in the separately reviewed workflow.
$ErrorActionPreference='Stop'; Set-StrictMode -Version Latest
if (-not $IsWindows -or $env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
    $env:RUNNER_OS -cne 'Windows' -or $env:RUNNER_ARCH -cne 'X64' -or
    [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne [Runtime.InteropServices.Architecture]::X64 -or
    $env:GITHUB_REPOSITORY -cne 'alexkuz2014/Opti' -or $env:GITHUB_REPOSITORY_ID -cne '1449877776' -or
    $env:GITHUB_EVENT_NAME -cne 'pull_request' -or $env:GITHUB_RUN_ATTEMPT -cne '1' -or
    $env:GITHUB_RUN_ID -cnotmatch '\A[1-9][0-9]{0,18}\z' -or -not $env:GITHUB_EVENT_PATH -or -not $env:RUNNER_TEMP -or
    @(@($ProductProofHead,$PassiveProofHead,$HardwareProofHead) | Where-Object {$_ -cne $ExpectedCommit}).Count -ne 0) {
    throw 'Wrong hosted stable proof context or missing exact-head positive proof.'
}
$event=Get-Content -LiteralPath $env:GITHUB_EVENT_PATH -Raw | ConvertFrom-Json
$pr=$event.pull_request
if ($event.action -cne 'opened' -or $pr.state -cne 'open' -or $pr.draft -isnot [bool] -or -not $pr.draft -or
    [string]$pr.number -cne [string]$event.number -or [string]$event.repository.id -cne '1449877776' -or
    [string]$pr.head.repo.id -cne '1449877776' -or [string]$pr.base.repo.id -cne '1449877776' -or
    $pr.head.sha -cne $ExpectedCommit -or $pr.head.ref -cne $env:GITHUB_HEAD_REF -or $pr.base.ref -cne $env:GITHUB_BASE_REF) {
    throw 'Wrong exact hosted draft source.'
}
$hardware=Get-Item -LiteralPath $HardwareProofJson -Force
$runner=[IO.Path]::GetFullPath($env:RUNNER_TEMP).TrimEnd([IO.Path]::DirectorySeparatorChar)+[IO.Path]::DirectorySeparatorChar
if ($hardware -isnot [IO.FileInfo] -or ($hardware.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 -or
    -not $hardware.FullName.StartsWith($runner,[StringComparison]::OrdinalIgnoreCase) -or $hardware.Length -le 0 -or $hardware.Length -gt 8192) {
    throw 'Missing bounded typed hardware receipt under RUNNER_TEMP.'
}
if (@(Get-ChildItem Env: | Where-Object {$_.Name -like 'OPTI_*' -and $_.Value -eq '1'}).Count -ne 0) { throw 'Unexpected native gate.' }
$version='2.4.0'
$sourceIdentity=[ordered]@{commit=$ExpectedCommit;tree=$ExpectedTree;version=$version;sdk='10.0.405'}
$ciIdentity=[ordered]@{repositoryId='1449877776';runId=$env:GITHUB_RUN_ID;runAttempt='1'}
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
        (GitValue @('-C',$Path,'status','--porcelain','--untracked-files=normal')) -ne '') { throw 'Wrong or dirty stable source.' }
}
$tree = $ExpectedTree
VerifyCheckout $repo
$sourceProps = [xml](Get-Content -LiteralPath 'Directory.Build.props' -Raw)
$sourceVersions = @($sourceProps.SelectNodes('/Project/PropertyGroup/Version'))
if ($sourceVersions.Count -ne 1 -or $sourceVersions[0].InnerText -cne $version) { throw "Source must already declare literal stable 2.4.0; no relabeling." }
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
Checked python @('-B','-m','unittest','discover','-s','tests/release','-p','test_stable_fdd*.py')
$names = @{ordinary='Opti.exe'; dev='Opti.Dev.exe'}
$hashes = @{}
$common = @("-p:Version=$version", "-p:SourceRevisionId=$ExpectedCommit", '-p:IncludeSourceRevisionInInformationalVersion=true',
    '-p:OptiBlockUnsafeLegacyEtw=true','-p:OptiIncludeExperimentalCapture=false','-p:OptiPublicUpdateChannel=false', '-p:ContinuousIntegrationBuild=true',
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

$producer=Join-Path $repo 'build/stable-fdd-producer.py'
$identity=@('--root',$stage,'--commit',$ExpectedCommit,'--tree',$ExpectedTree,'--run',$env:GITHUB_RUN_ID,'--attempt','1')
Checked python (@('-B',$producer,'prepare','--nuget-cache',$env:NUGET_PACKAGES,'--sdk-root',$sdkRoot)+$identity)
$inspectorOut=Join-Path $stage 'metadata-inspector'
Checked dotnet @('build','build/stable-metadata/StableMetadata.csproj','-c','Release','--nologo','-m:1','-o',$inspectorOut)
$evidence=Join-Path $stage 'evidence'
foreach ($variant in 'ordinary','dev') {
    & dotnet (Join-Path $inspectorOut 'StableMetadata.dll') (Join-Path $stage "inspect/$variant") $ExpectedCommit $variant |
        Set-Content -LiteralPath (Join-Path $evidence "metadata-$variant.json") -Encoding utf8
    if ($LASTEXITCODE -ne 0) { throw 'Exact stable metadata verification failed.' }
}
foreach ($variant in 'ordinary','dev') {
    $source = Join-Path $stage "sources/$variant"
    $out = Join-Path $stage "publish/$variant"
    $file = Join-Path $out 'Opti.exe'
    $env:OPTI_DATA_DIR = Join-Path $stage "profiles/$variant"
    $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR = Join-Path $stage "extract/$variant"
    [IO.Directory]::CreateDirectory($env:OPTI_DATA_DIR) | Out-Null
    [IO.Directory]::CreateDirectory($env:DOTNET_BUNDLE_EXTRACT_BASE_DIR) | Out-Null
    & (Join-Path $source 'build/windows-stable-ui-smoke.ps1') -Executable $file -ExpectedSha256 $hashes[$variant]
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
    } finally { $p.Dispose() } # On timeout fail closed; isolated runner teardown owns cleanup, no PID reacquisition.
    if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant() -cne $hashes[$variant] -or
        @(Get-ChildItem -LiteralPath $env:OPTI_DATA_DIR -Force).Count -ne 0) { throw 'FDD report smoke changed candidate/profile.' }
    $all = @(Get-ChildItem -LiteralPath $dir -Recurse -Force | ForEach-Object { [IO.Path]::GetRelativePath($dir,$_.FullName).Replace('\','/') })
    $wanted = if ($variant -eq 'dev') { @($names[$variant], 'Opti.Dev-report', 'Opti.Dev-report/report-01.json') } else { @($names[$variant]) }
    if (@(Compare-Object $all $wanted).Count -ne 0) { throw 'Unexpected FDD report smoke files.' }
    if ($variant -eq 'dev') {
        Checked python @('-B',(Join-Path $repo 'build/stable-fdd-producer.py'),'verify-dev-report','--report',(Join-Path $dir 'Opti.Dev-report/report-01.json'),'--commit',$ExpectedCommit)
    }
}
[ordered]@{
    source=$sourceIdentity; ci=$ciIdentity; ordinaryFullTestsPassed=$true; devFullTestsPassed=$true; ordinarySha256=$hashes.ordinary; devSha256=$hashes.dev; ordinaryHiddenUiPassed=$true; devHiddenUiPassed=$true;
    desktopRuntimeVerified=$true; devSyntheticReportPassed=$true; ordinaryDevReportRefused=$true; nativeCaptureRan=$false
} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $evidence 'smoke.json') -Encoding utf8
    $nativeProofDir = Join-Path $stage 'workload-native-test'
    [IO.Directory]::CreateDirectory($nativeProofDir) | Out-Null
    $env:OPTI_DATA_DIR = Join-Path $stage 'profiles/workload-native-test'
    [IO.Directory]::CreateDirectory($env:OPTI_DATA_DIR) | Out-Null
    $nativeLog = Join-Path $nativeProofDir 'console.log'
    $filter = 'Opti.Tests.WorkloadResourceEvidenceTests.WindowsOptInReadOnlySmoke'
    $env:OPTI_WORKLOAD_RESOURCE_WINDOWS_SMOKE = '1'
    try {
        dotnet test tests/Opti.Tests/Opti.Tests.csproj -c Release --nologo '-p:DevBuild=false' '-p:OptiIncludeExperimentalCapture=false' '-p:OptiBlockUnsafeLegacyEtw=true' '-p:OptiPublicUpdateChannel=false' --filter "FullyQualifiedName=$filter" --results-directory $nativeProofDir --logger 'trx;LogFileName=workload.trx' --logger 'console;verbosity=detailed' *> $nativeLog
        if ($LASTEXITCODE -ne 0) { throw 'Actual native workload read-only test failed.' }
    } finally { Remove-Item Env:OPTI_WORKLOAD_RESOURCE_WINDOWS_SMOKE -ErrorAction SilentlyContinue }
    # Bounded exact FQN/definition/counters and actual per-result TRX markers. The
    # trusted workflow must independently authenticate the product/passive/hardware job outputs.
    & python -B $producer verify-workload-trx --trx (Join-Path $nativeProofDir 'workload.trx') --commit $ExpectedCommit --tree $ExpectedTree --run $env:GITHUB_RUN_ID --attempt 1 |
        Set-Content -LiteralPath (Join-Path $evidence 'workload-native-proof.json') -Encoding utf8
    if ($LASTEXITCODE -ne 0) { throw 'Exact bounded workload proof failed.' }

VerifyCheckout $repo
Checked python (@('-B',$producer,'finalize','--notice-source',(Join-Path $repo 'build/fdd-notice-materials'),
    '--material-source',(Join-Path $repo 'build/stable-fdd-candidate-materials'),'--hardware-proof',$hardware.FullName)+$identity)
VerifyCheckout $repo
Write-Output 'Stable FDD candidate bytes retained locally only; no release or rights approval.'
