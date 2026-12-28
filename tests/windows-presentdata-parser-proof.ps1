[CmdletBinding()]param([Parameter(Mandatory)][string]$ExpectedCommit)
$ErrorActionPreference='Stop'
$base='3bab992f2ceacfae00c67a5c2372aabb780b49cc'
$headBranch='dots/opti-2.3.5-presentdata-parser-proof-20261228'
$baseBranch='dots/opti-2.3.5-framelab-proof-20261228'
if($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:RUNNER_OS -ne 'Windows' -or $env:RUNNER_ARCH -ne 'X64' -or $env:ImageOS -ne 'win22' -or $env:GITHUB_EVENT_NAME -ne 'pull_request'){throw 'Only dedicated approved GitHub-hosted Windows 2022 x64 PR fixture.'}
if($env:ImageVersion -notmatch '^[0-9]+\.[0-9]+\.[0-9]+$'){throw 'Exact hosted image version unavailable.'}
if($ExpectedCommit -notmatch '^[0-9a-f]{40}$' -or $env:OPTI_PRESENTDATA_APPROVED_HEAD -ne $ExpectedCommit){throw 'Exact reviewed PR head required.'}
$event=Get-Content -Raw -LiteralPath $env:GITHUB_EVENT_PATH|ConvertFrom-Json
if($event.repository.id -ne 1449877776 -or $event.repository.full_name -ne 'alexkuz2014/Opti' -or $event.pull_request.head.repo.id -ne 1449877776 -or $event.pull_request.base.repo.id -ne 1449877776 -or $event.pull_request.head.ref -ne $headBranch -or $event.pull_request.base.ref -ne $baseBranch -or $event.pull_request.head.sha -ne $ExpectedCommit -or $event.pull_request.base.sha -ne $base){throw 'Not exact same-repository stacked engineering head/base.'}
$repo=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$fixture=Join-Path $repo 'experiments\AntiStutterCapture\PresentDataParserFixture'
# actions/checkout used this exact preinstalled Git on windows-2022. Multiple
# Git aliases on the hosted PATH must never turn into an array command name.
$git=Join-Path $env:ProgramFiles 'Git\bin\git.exe'
if(!(Test-Path -LiteralPath $git -PathType Leaf)){throw 'Preinstalled hosted Git unavailable.'}
$git=(Resolve-Path -LiteralPath $git).Path
if((& $git -C $repo rev-parse HEAD).Trim() -ne $ExpectedCommit -or (& $git -C $repo status --porcelain --untracked-files=no)){throw 'Checkout is not exact clean engineering head.'}
& $git -C $repo merge-base --is-ancestor $base $ExpectedCommit
if($LASTEXITCODE -ne 0){throw 'Not a descendant of pinned #15.'}
if((& $git -C $repo rev-parse "${base}^{tree}").Trim() -ne 'c4a30e0da08f6ad5fedc79524c672538612fb055'){throw 'Pinned #15 base tree mismatch.'}
$changed=@(& $git -C $repo diff --name-only $base $ExpectedCommit)
if($changed.Count -lt 3 -or @($changed|Where-Object {$_ -notlike 'experiments/AntiStutterCapture/PresentDataParserFixture/*' -and $_ -ne 'tests/windows-presentdata-parser-proof.ps1' -and $_ -ne '.github/workflows/presentdata-parser-engineering.yml' -and $_ -ne '.github/workflows/ci.yml'}).Count -ne 0){throw 'Unexpected change outside isolated engineering scope.'}
# The only additional permission is the exact reviewed inherited-job exclusion blob.
if((& $git -C $repo rev-parse "${ExpectedCommit}:.github/workflows/ci.yml").Trim() -ne 'f4b4e84d638edc86394a4ffd76eaa2e9da239350'){throw 'Unexpected inherited CI workflow; refuse diagnostic.'}
$env:GIT_TERMINAL_PROMPT='0'
$tag=@(& $git -c credential.helper= -c http.extraHeader= ls-remote --exit-code 'https://github.com/GameTechDev/PresentMon.git' refs/tags/v2.6.1)
if($LASTEXITCODE -ne 0 -or $tag.Count -ne 1 -or $tag[0] -ne "95d0312ab564d89f4b98278a3501ba347259f6cb`trefs/tags/v2.6.1"){throw 'Upstream release tag verification failed.'}
$root=(Resolve-Path -LiteralPath $env:RUNNER_TEMP).Path
$work=Join-Path $root "opti-presentdata-$($ExpectedCommit.Substring(0,12))"
if(Test-Path -LiteralPath $work){throw 'Private scratch must be absent.'}
New-Item -ItemType Directory -Path $work|Out-Null
$inputs=Join-Path $work 'inputs';$build=Join-Path $work 'build'
# Accept only preinstalled Windows runner tool-cache Python, not checkout,
# WinApps aliases or a package/installer downloaded by this job.
$toolCache=(Resolve-Path -LiteralPath $env:RUNNER_TOOL_CACHE).Path
$pythonPrefix=(Join-Path $toolCache 'Python')+'\'
$pythonCommand=Get-Command python.exe -CommandType Application -All|Where-Object {$_.Source.StartsWith($pythonPrefix,[StringComparison]::OrdinalIgnoreCase)}|Select-Object -First 1
if(!$pythonCommand){throw 'Preinstalled hosted Python tool-cache executable unavailable.'}
$python=(Resolve-Path -LiteralPath $pythonCommand.Source).Path
if(!$python.StartsWith($pythonPrefix,[StringComparison]::OrdinalIgnoreCase) -or $python.StartsWith($repo,[StringComparison]::OrdinalIgnoreCase) -or $python.StartsWith($work,[StringComparison]::OrdinalIgnoreCase)){throw 'Unexpected runner Python path.'}
& $python (Join-Path $fixture 'hydrate_verified_sources.py') $inputs
if($LASTEXITCODE -ne 0){throw 'Exact official source/header hydration refused.'}
& $python (Join-Path $fixture 'hydrate_verified_sources.py') $inputs --verify-existing
if($LASTEXITCODE -ne 0){throw 'Locked source/header tree not verified.'}
# Only runner-preinstalled VS2022 toolchain. No VS installer, vcpkg, CMake,
# boost, CLI, bootstrap, third-party script execution, package restore or NuGet.
$vswhere=Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if(!(Test-Path -LiteralPath $vswhere -PathType Leaf)){throw 'Preinstalled vswhere unavailable.'}
$vs=@(& $vswhere -latest -products '*' -version '[17.0,18.0)' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath)
if($LASTEXITCODE -ne 0 -or $vs.Count -ne 1){throw 'Hosted VS2022 v143 unavailable.'}
$vs=(Resolve-Path -LiteralPath $vs[0]).Path
$vs2022Prefix=(Join-Path $env:ProgramFiles 'Microsoft Visual Studio\2022\')
if(!$vs.StartsWith($vs2022Prefix,[StringComparison]::OrdinalIgnoreCase)){throw 'Unexpected VS installation.'}
$vcVersion=(Get-Content -Raw -LiteralPath (Join-Path $vs 'VC\Auxiliary\Build\Microsoft.VCToolsVersion.default.txt')).Trim()
if($vcVersion -notmatch '^14\.[0-9]+\.[0-9]+$'){throw 'Exact v143 version unavailable.'}
$vcBin=Join-Path $vs "VC\Tools\MSVC\$vcVersion\bin\Hostx64\x64"
$msbuild=Join-Path $vs 'MSBuild\Current\Bin\amd64\MSBuild.exe';$dumpbin=Join-Path $vcBin 'dumpbin.exe';$libExe=Join-Path $vcBin 'lib.exe'
foreach($tool in @($msbuild,$dumpbin,$libExe,(Join-Path $vcBin 'cl.exe'))){if(!(Test-Path -LiteralPath $tool -PathType Leaf)){throw 'Exact hosted compiler/linker tool unavailable.'}}
$sdkRoot=Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10'
$sdks=@(Get-ChildItem -LiteralPath (Join-Path $sdkRoot 'Include') -Directory | Where-Object { $_.Name -match '^10\.0\.[0-9]+\.[0-9]+$' -and (Test-Path (Join-Path $_.FullName 'um\tdh.h')) -and (Test-Path (Join-Path $sdkRoot "Lib\$($_.Name)\um\x64\tdh.lib")) -and (Test-Path (Join-Path $sdkRoot "Lib\$($_.Name)\ucrt\x64")) }| Sort-Object {[version]$_.Name} -Descending)
if($sdks.Count -lt 1){throw 'No complete preinstalled Windows SDK x64 TDH.'};$sdk=$sdks[0].Name
$sourceLock=Get-Content -Raw -LiteralPath (Join-Path $fixture 'source-lock.json')|ConvertFrom-Json
[xml]$project=Get-Content -Raw -LiteralPath (Join-Path $fixture 'PrivatePresentDataAdapter.vcxproj')
$nodes=@($project.SelectNodes("//*[local-name()='ClCompile' and @Include]")|ForEach-Object {$_.Include})
$want=@($sourceLock.files|Where-Object role -eq 'translation-unit'|ForEach-Object {'$(PresentMonRoot)\'+($_.path -replace '/','\')})+@('opti_pm_fixture.cpp')
if($nodes.Count -ne 33 -or @(Compare-Object ($nodes|Sort-Object) ($want|Sort-Object)).Count -ne 0 -or $project.SelectNodes("//*[local-name()='ProjectReference']").Count -ne 0){throw 'Unexpected translation unit/project reference.'}
Write-Host ("Engineering head {0}; hosted image {1} {2}; MSVC {3}; SDK {4}; two verified header archives; actual TU count 32" -f $ExpectedCommit,$env:ImageOS,$env:ImageVersion,$vcVersion,$sdk)
$source=Join-Path $inputs 'upstream';$headers=Join-Path $inputs 'include'
$env:CL='';$env:_CL_='';$env:LINK='';$env:_LINK_=''
$argsList=@((Join-Path $fixture 'PrivatePresentDataFixtureTest.vcxproj'),'/nologo','/m:1','/t:Build','/verbosity:normal','/p:Configuration=Release','/p:Platform=x64',
 '/p:PrivateFixtureApproved=true','/p:VcpkgEnabled=false','/p:VcpkgManifestInstall=false','/p:ImportDirectoryBuildProps=false','/p:ImportDirectoryBuildTargets=false',
 "/p:VCToolsVersion=$vcVersion","/p:WindowsTargetPlatformVersion=$sdk","/p:PresentMonRoot=$source","/p:VerifiedHeaderRoot=$headers","/p:FixtureBuildRoot=$build")
# The one final static provenance run: capture verbose library diagnostics only
# in disposable runner scratch. Never send raw linker paths or output to CI logs.
$linkLog=Join-Path $work 'private-link-verbose.txt'
& $msbuild @argsList *> $linkLog
$linkCode=$LASTEXITCODE
if($linkCode -ne 0){throw 'Actual pinned parser link failed; raw private linker log not published. Do not stub, broaden dependencies or restore anything.'}
if(!(Test-Path -LiteralPath $linkLog -PathType Leaf) -or (Get-Item -LiteralPath $linkLog).Length -gt 64MB){throw 'Verbose static evidence unavailable or oversized; no test execution.'}
Write-Host 'PINNED MSVC COMPILE/LINK COMPLETE (private verbose output withheld; no fixture execution)'
& $python (Join-Path $fixture 'hydrate_verified_sources.py') $inputs --verify-existing
if($LASTEXITCODE -ne 0){throw 'Source inputs changed during compile.'}
$adapter=Join-Path $build 'fixture\PrivatePresentDataAdapter.dll';$test=Join-Path $build 'fixture\PrivatePresentDataFixtureTest.exe'
foreach($artifact in @($adapter,$test)){if(!(Test-Path -LiteralPath $artifact -PathType Leaf)){throw 'Native fixture artifact missing.'}}
$imports=(& $dumpbin /nologo /imports $adapter|Out-String);if($LASTEXITCODE -ne 0){throw 'Adapter import audit failed.'}
$map=Get-Content -Raw -LiteralPath (Join-Path $build 'fixture\PrivatePresentDataAdapter.map')
$testImports=(& $dumpbin /nologo /imports $test|Out-String);if($LASTEXITCODE -ne 0){throw 'Test import audit failed.'}
$forbiddenSession='(?i)(?:^|[^A-Za-z0-9])(?:StartTrace[AW]?|ControlTrace[AW]?|EnableTrace(?:Ex2|Ex)?|OpenTrace[AW]?|CloseTrace|ProcessTrace|StopTrace[AW]?|QueryAllTraces[AW]?|EventRegister|EventUnregister|EventWrite(?:Ex|Transfer|String)?|RegisterTraceGuids[AW]?|UnregisterTraceGuids|TraceEvent)(?:[^A-Za-z0-9]|$)|PMTraceSession|PresentMonTraceSession|StopNamedTraceSession|GeneratedReflection|ControlLib|igcl_api|PresentMonService|PresentMonAPI2\.dll'
$forbiddenAdapter='(?i)(?:^|[^A-Za-z0-9])(?:OpenProcess|TerminateProcess|CreateProcess[AW]?|ShellExecute(?:Ex)?[AW]?|AdjustTokenPrivileges|CreateService[AW]?)(?:[^A-Za-z0-9]|$)'
# Diagnostic-only receipt for the exact existing denial regexes. Emit only
# fixed literal policy tokens and bounded non-overlapping regex match counts,
# never raw match values, import/map lines, paths or additional source text.
$sessionTokens=@('StartTrace','StartTraceA','StartTraceW','ControlTrace','ControlTraceA','ControlTraceW','EnableTrace','EnableTraceEx','EnableTraceEx2','OpenTrace','OpenTraceA','OpenTraceW','CloseTrace','ProcessTrace','StopTrace','StopTraceA','StopTraceW','QueryAllTraces','QueryAllTracesA','QueryAllTracesW','EventRegister','EventUnregister','EventWrite','EventWriteEx','EventWriteTransfer','EventWriteString','RegisterTraceGuids','RegisterTraceGuidsA','RegisterTraceGuidsW','UnregisterTraceGuids','TraceEvent','PMTraceSession','PresentMonTraceSession','StopNamedTraceSession','GeneratedReflection','ControlLib','igcl_api','PresentMonService','PresentMonAPI2.dll')
$adapterTokens=@('OpenProcess','TerminateProcess','CreateProcess','CreateProcessA','CreateProcessW','ShellExecute','ShellExecuteA','ShellExecuteW','ShellExecuteEx','ShellExecuteExA','ShellExecuteExW','AdjustTokenPrivileges','CreateService','CreateServiceA','CreateServiceW')
function Get-ForbiddenMatchReceipt([string]$Category,[string]$Value,[string]$Pattern,[string[]]$FixedTokens){
 $counts=[ordered]@{};foreach($literal in $FixedTokens){$counts[$literal]=[long]0}
 $total=[long]0;$unclassified=[long]0;$cap=[long]1000000
 foreach($hit in [regex]::Matches($Value,$Pattern)){
  $total=[Math]::Min($cap,$total+1L)
  $trimmed=$hit.Value -replace '^[^A-Za-z0-9]+|[^A-Za-z0-9]+$',''
  $canonical=$FixedTokens|Where-Object {[string]::Equals($_,$trimmed,[StringComparison]::OrdinalIgnoreCase)}|Select-Object -First 1
  if($canonical){$counts[$canonical]=[Math]::Min($cap,$counts[$canonical]+1L)}else{$unclassified=[Math]::Min($cap,$unclassified+1L)}
 }
 $symbols=@(foreach($literal in $FixedTokens){if($counts[$literal] -gt 0){[ordered]@{token=$literal;count=$counts[$literal]}}})
 return [ordered]@{category=$Category;nonoverlappingMatches=$total;unclassifiedMatches=$unclassified;symbols=$symbols}
}
$guardReceipt=[ordered]@{schema='presentdata-static-deny-diagnostic-v1';head=$ExpectedCommit;captureExecuted=$false;fixtureExecuted=$false;countCap=1000000;checks=@(
 (Get-ForbiddenMatchReceipt -Category 'adapter-import-session-provider' -Value $imports -Pattern $forbiddenSession -FixedTokens $sessionTokens),
 (Get-ForbiddenMatchReceipt -Category 'adapter-map-session-provider' -Value $map -Pattern $forbiddenSession -FixedTokens $sessionTokens),
 (Get-ForbiddenMatchReceipt -Category 'fixture-import-session-provider' -Value $testImports -Pattern $forbiddenSession -FixedTokens $sessionTokens),
 (Get-ForbiddenMatchReceipt -Category 'adapter-import-process-privilege' -Value $imports -Pattern $forbiddenAdapter -FixedTokens $adapterTokens)
)}
Write-Host ('PRESENTDATA_STATIC_DENY_RECEIPT '+($guardReceipt|ConvertTo-Json -Compress -Depth 6))
# Exact preinstalled VC/SDK library roots; helper accepts only four fixed static
# CRT lib basenames and validated bound members. No additional libraries linked.
$vcLib=Join-Path $vs "VC\Tools\MSVC\$vcVersion\lib\x64"
$sdkUcrt=Join-Path $sdkRoot "Lib\$sdk\ucrt\x64"
$provErr=Join-Path $work 'private-provenance-stderr.txt'
$prov=@(& $python -B (Join-Path $fixture 'link_provenance_receipt.py') --work $work --build $build --dumpbin $dumpbin --lib $libExe --vc-lib $vcLib --sdk-ucrt $sdkUcrt --verbose $linkLog --source-lock (Join-Path $fixture 'source-lock.json') --head $ExpectedCommit 2> $provErr)
$provCode=$LASTEXITCODE
try{
 $prefix='PRESENTDATA_LINK_PROVENANCE_RECEIPT '
 if($provCode -ne 0 -or $prov.Count -ne 1 -or $prov[0].Length -gt 65536 -or !$prov[0].StartsWith($prefix,[StringComparison]::Ordinal)){throw 'Invalid receipt'}
 $parsed=$prov[0].Substring($prefix.Length)|ConvertFrom-Json
 if($parsed.schema -ne 'presentdata-link-provenance-v1' -or $parsed.head -ne $ExpectedCommit -or $parsed.fixtureExecuted -ne $false -or $parsed.captureExecuted -ne $false -or $parsed.handleOriginProven -ne $false){throw 'Invalid receipt'}
 Write-Host $prov[0]
}catch{Write-Host 'PRESENTDATA_LINK_PROVENANCE_UNRESOLVED (raw diagnostics withheld; no fixture execution)'}

if($imports -match $forbiddenSession -or $map -match $forbiddenSession -or $testImports -match $forbiddenSession -or $imports -match $forbiddenAdapter){throw 'Stock session/privilege/external process control references present; no test execution.'}
$inbox=@('kernel32.dll','kernelbase.dll','ntdll.dll','advapi32.dll','sechost.dll','tdh.dll','user32.dll','shell32.dll','ole32.dll','oleaut32.dll','combase.dll','dbghelp.dll','gdi32.dll','bcrypt.dll','rpcrt4.dll','psapi.dll','version.dll','shlwapi.dll','crypt32.dll','ucrtbase.dll')
foreach($text in @($imports,$testImports)){
 foreach($line in ($text -split "`r?`n")){
  if($line -match '^\s{2,}([A-Za-z0-9_.-]+\.dll)\s*$'){
   $dll=$Matches[1].ToLowerInvariant();if($dll -notin $inbox -and $dll -ne 'privatepresentdataadapter.dll' -and $dll -notmatch '^(api|ext)-ms-win-[a-z0-9-]+\.dll$'){throw "Unexpected native import; no test execution."}
  }
 }
}
$exports=(& $dumpbin /nologo /exports $adapter|Out-String);if($LASTEXITCODE -ne 0){throw 'Export audit failed.'}
$symbols=@($exports -split "`r?`n"|ForEach-Object {if($_ -match '^\s+\d+\s+[0-9A-Fa-f]+\s+[0-9A-Fa-f]+\s+(\S+)\s*$'){$Matches[1]}})
$expectedExports=@('opti_pm_fixture_begin','opti_pm_fixture_ingest','opti_pm_fixture_finish','opti_pm_fixture_destroy')
if($symbols.Count -ne 4 -or @(Compare-Object ($symbols|Sort-Object) ($expectedExports|Sort-Object)).Count -ne 0){throw 'Exact private C ABI export audit failed.'}
$adapterHash=(Get-FileHash -LiteralPath $adapter -Algorithm SHA256).Hash;$testHash=(Get-FileHash -LiteralPath $test -Algorithm SHA256).Hash
Write-Host "STATIC LINK/IMPORT/EXPORT PROOF PASS adapterSha256=$adapterHash fixtureSha256=$testHash"
# Diagnostic revision stops unconditionally at the static audit. Native fixture,
# parser execution, provider/session activity and product admission are not authorized.
Write-Host "PRESENTDATA COMPILE-LINK-ONLY AUDIT PASS head=$ExpectedCommit fixtureExecuted=false captureAuthenticated=false displayedEvidence=false renderedEvidence=false"
# Intentionally no publish/upload of binary, native source, raw records or private data.
