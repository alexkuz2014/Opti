[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{40}\z')][string]$ExpectedCommit,
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{40}\z')][string]$ExpectedTree,
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{40}\z')][string]$ExpectedControlHead,
    [Parameter(Mandatory)][string]$StageRoot
)
# Isolated nonpublishing candidate assembly. The separately reviewed exact RC workflow
# must authenticate ancestry and verify all dependency jobs; this script does not infer
# positive native evidence from a successful job with typed unavailable cases.
$ErrorActionPreference='Stop'; Set-StrictMode -Version Latest
if (-not $IsWindows -or $env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
    $env:RUNNER_OS -cne 'Windows' -or $env:RUNNER_ARCH -cne 'X64' -or
    [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne [Runtime.InteropServices.Architecture]::X64 -or
    $env:GITHUB_REPOSITORY -cne 'alexkuz2014/Opti' -or $env:GITHUB_REPOSITORY_ID -cne '1449877776' -or
    $env:GITHUB_EVENT_NAME -cne 'push' -or $env:GITHUB_RUN_ATTEMPT -cne '1' -or
    $env:GITHUB_REF -cne 'refs/heads/dots/opti-2.4.1-rc-20270102' -or
    $env:GITHUB_SHA -cne $ExpectedControlHead -or $env:GITHUB_RUN_ID -cnotmatch '\A[1-9][0-9]{0,18}\z' -or
    -not $env:GITHUB_EVENT_PATH -or -not $env:RUNNER_TEMP -or
    $env:OPTI_RC_VERIFY_RESULT -cne 'success' -or $env:OPTI_RC_NATIVE_RESULT -cne 'success') {
    throw 'Wrong hosted RC proof context or incomplete dependency jobs.'
}
$event=Get-Content -LiteralPath $env:GITHUB_EVENT_PATH -Raw | ConvertFrom-Json
if ([string]$event.repository.id -cne '1449877776' -or $event.ref -cne $env:GITHUB_REF -or $event.after -cne $ExpectedControlHead) {
    throw 'Exact same-repository push event differs.'
}
if (@(Get-ChildItem Env: | Where-Object {$_.Name -like 'OPTI_*' -and $_.Value -eq '1'}).Count -ne 0) { throw 'Unexpected native gate.' }
$version='2.4.1'
$sourceIdentity=[ordered]@{commit=$ExpectedCommit;tree=$ExpectedTree;version=$version;sdk='10.0.405'}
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
        (GitValue @('-C',$Path,'rev-parse','HEAD^{tree}')) -cne $ExpectedTree -or
        (GitValue @('-C',$Path,'status','--porcelain','--untracked-files=normal')) -ne '') { throw 'Wrong or dirty versioned product source.' }
}
$controlTree=GitValue @('-C',$repo,'rev-parse','HEAD^{tree}')
function VerifyControl {
    if ((GitValue @('-C',$repo,'rev-parse','HEAD')) -cne $ExpectedControlHead -or
        (GitValue @('-C',$repo,'rev-parse','HEAD^{tree}')) -cne $controlTree -or
        (GitValue @('-C',$repo,'status','--porcelain','--untracked-files=normal')) -ne '') { throw 'Wrong or dirty RC control source.' }
    if ((GitValue @('-C',$repo,'rev-parse',"${ExpectedCommit}^{tree}")) -cne $ExpectedTree) { throw 'Wrong product tree.' }
    Checked git @('-C',$repo,'merge-base','--is-ancestor',$ExpectedCommit,$ExpectedControlHead)
}
VerifyControl
$ciIdentity=[ordered]@{repositoryId='1449877776';runId=$env:GITHUB_RUN_ID;runAttempt='1';controlCommit=$ExpectedControlHead;controlTree=$controlTree}
$sourceProps = [xml](GitValue @('-C',$repo,'show',"${ExpectedCommit}:Directory.Build.props"))
$sourceVersions = @($sourceProps.SelectNodes('/Project/PropertyGroup/Version'))
if ($sourceVersions.Count -ne 1 -or $sourceVersions[0].InnerText -cne $version) { throw 'Source must already declare literal stable 2.4.1; no relabeling.' }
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
Checked python @('-B','-m','unittest','discover','-s','tests/release','-p','test_stable_241*.py')
$names = @{ordinary='Opti.exe'; dev='Opti.Dev.exe'}
$hashes = @{}
$common = @("-p:SourceRevisionId=$ExpectedCommit", '-p:IncludeSourceRevisionInInformationalVersion=true',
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

$producer=Join-Path $repo 'build/stable-241-fdd-producer.py'
$identity=@('--root',$stage,'--commit',$ExpectedCommit,'--tree',$ExpectedTree,'--run',$env:GITHUB_RUN_ID,'--attempt','1','--control-commit',$ExpectedControlHead,'--control-tree',$controlTree)
Checked python (@('-B',$producer,'prepare','--nuget-cache',$env:NUGET_PACKAGES,'--sdk-root',$sdkRoot)+$identity)
$inspectorOut=Join-Path $stage 'metadata-inspector'
Checked dotnet @('build','build/stable-241-metadata/Stable241Metadata.csproj','-c','Release','--nologo','-m:1','-o',$inspectorOut)
$evidence=Join-Path $stage 'evidence'
foreach ($variant in 'ordinary','dev') {
    & dotnet (Join-Path $inspectorOut 'Stable241Metadata.dll') (Join-Path $stage "inspect/$variant") $ExpectedCommit $variant |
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
        Checked python @('-B',(Join-Path $repo 'build/stable-241-fdd-producer.py'),'verify-dev-report','--report',(Join-Path $dir 'Opti.Dev-report/report-01.json'),'--commit',$ExpectedCommit)
    }
}
[ordered]@{
    source=$sourceIdentity; ci=$ciIdentity; ordinarySha256=$hashes.ordinary; devSha256=$hashes.dev; ordinaryHiddenUiPassed=$true; devHiddenUiPassed=$true;
    desktopRuntimeVerified=$true; devSyntheticReportPassed=$true; ordinaryDevReportRefused=$true; nativeCaptureRan=$false
} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $evidence 'smoke.json') -Encoding utf8
# Only the trusted workflow dependency outcomes are recorded here. They are not
# proof of a positive reading from any optional native source; the reviewer examines
# exact hosted typed native receipts independently. No native opt-in is run here.
[ordered]@{source=$sourceIdentity;ci=$ciIdentity;verifyResult=$env:OPTI_RC_VERIFY_RESULT;nativeResult=$env:OPTI_RC_NATIVE_RESULT;
    nativeCoverage='typed-results-reviewed-separately'} | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $evidence 'qualification.json') -Encoding utf8
VerifyControl
Checked python (@('-B',$producer,'finalize','--notice-source',(Join-Path $repo 'build/fdd-notice-materials'),
    '--material-source',(Join-Path $repo 'build/stable-241-fdd-candidate-materials'))+$identity)
VerifyControl
Write-Output 'Stable 2.4.1 FDD candidate bytes retained locally only; no release or rights approval.'
