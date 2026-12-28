[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{40}\z')][string]$ExpectedCommit,
    [switch]$ApproveHostedCompileOnly
)
# Isolated engineering proof only. The native GUI/bootstrapper is never launched.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$PSNativeCommandUseErrorActionPreference = $false
if (!$ApproveHostedCompileOnly -or !$IsWindows -or $env:GITHUB_ACTIONS -cne 'true' -or
    $env:RUNNER_OS -cne 'Windows' -or $env:RUNNER_ARCH -cne 'X64' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
    $env:GITHUB_RUN_ATTEMPT -cne '1' -or $env:OPTI_RUNTIME_BOOTSTRAPPER_COMPILE_PROOF_AUTHORIZED -cne '1' -or
    ![string]::IsNullOrWhiteSpace($env:OPTI_RUNTIME_BOOTSTRAPPER_EXECUTION_AUTHORIZED) -or
    [System.Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne [System.Runtime.InteropServices.Architecture]::X64 -or
    [string]::IsNullOrWhiteSpace($env:RUNNER_TEMP)) { throw 'Compile-only proof requires explicit authorization on a disposable hosted Windows x64 runner.' }
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$base = '50520c90f85e8dd526b8dd41e76d177a4a902d2b'
$firstProof = '59d4003074a65f199c711fa6f691d0211c6b2254'
$prior = '68766ad85d1a1b7822c1659beaf4671ae91f8bc0'
if ($env:GITHUB_EVENT_NAME -cne 'pull_request' -or $env:EXPECTED_BEFORE -cne $prior -or $env:EXPECTED_AFTER -cne $ExpectedCommit) { throw 'Expected the reviewed one-time #22 dormant SDK-type synchronization.' }
$head = & git -C $repo rev-parse HEAD
if ($LASTEXITCODE -ne 0 -or $head -cne $ExpectedCommit) { throw 'Unexpected source commit.' }
$parent = & git -C $repo show -s --format=%P HEAD
if ($LASTEXITCODE -ne 0 -or $parent -cne $prior) { throw 'Unexpected previous proof parent.' }
$priorParent = & git -C $repo show -s --format=%P $prior
if ($LASTEXITCODE -ne 0 -or $priorParent -cne $firstProof) { throw 'Unexpected previous fixture correction parent.' }
$firstParent = & git -C $repo show -s --format=%P $firstProof
if ($LASTEXITCODE -ne 0 -or $firstParent -cne $base) { throw 'Unexpected exact delivered base ancestor.' }
$firstTree = & git -C $repo rev-parse "${firstProof}^{tree}"
if ($LASTEXITCODE -ne 0 -or $firstTree -cne '7f03292b0ad54f662a7fe5336f2a9eb9d78b98a4') { throw 'Unexpected first proof tree.' }
$priorTree = & git -C $repo rev-parse "${prior}^{tree}"
if ($LASTEXITCODE -ne 0 -or $priorTree -cne '221c01ef5cd518b18b429ba6eff956b741d41f04') { throw 'Unexpected previous proof tree.' }
$baseTree = & git -C $repo rev-parse "${base}^{tree}"
if ($LASTEXITCODE -ne 0 -or $baseTree -cne '20bebcd48d4421fa7f867716c90ac1fd341b47ff') { throw 'Unexpected delivered base tree.' }
$tree = & git -C $repo rev-parse 'HEAD:experiments/RuntimeBootstrapper'
if ($LASTEXITCODE -ne 0 -or $tree -cne '8a6046dd67a57138e9ae48318d9ccc93d26d3196') { throw 'Unexpected corrected experiment tree.' }
$fixture = & git -C $repo rev-parse 'HEAD:experiments/RuntimeBootstrapper/probe_contract_tests.cpp'
if ($LASTEXITCODE -ne 0 -or $fixture -cne '18885eda4af614984d67cd330e3473a44636f88a') { throw 'Unexpected corrected pure test fixture blob.' }
$typedNative = & git -C $repo rev-parse 'HEAD:experiments/RuntimeBootstrapper/windows_installer_evidence.cpp'
if ($LASTEXITCODE -ne 0 -or $typedNative -cne 'be7dbde9b65f0182f4a578309f0de0ba5fedf87f') { throw 'Unexpected reviewed dormant WinVerifyTrust source blob.' }
$expectedNativeDelta = @("M`texperiments/RuntimeBootstrapper/probe_contract_tests.cpp", "M`texperiments/RuntimeBootstrapper/windows_installer_evidence.cpp")
$nativeDelta = @(& git -C $repo diff --name-status $base HEAD -- experiments/RuntimeBootstrapper)
if ($LASTEXITCODE -ne 0 -or $nativeDelta.Count -ne $expectedNativeDelta.Count -or
    @(Compare-Object -ReferenceObject $expectedNativeDelta -DifferenceObject $nativeDelta -CaseSensitive).Count -ne 0) { throw 'Unreviewed native source or manifest changed.' }
$reviewedCorrection = @(
    "M`t.github/workflows/runtime-bootstrapper-compile-proof.yml",
    "M`tdocs/engineering/opti-runtime-bootstrapper-compile-proof.md",
    "M`texperiments/RuntimeBootstrapper/windows_installer_evidence.cpp",
    "M`ttests/windows-runtime-bootstrapper-compile-proof.ps1"
)
$correction = @(& git -C $repo diff --name-status $prior HEAD --)
if ($LASTEXITCODE -ne 0 -or $correction.Count -ne $reviewedCorrection.Count -or
    @(Compare-Object -ReferenceObject $reviewedCorrection -DifferenceObject $correction -CaseSensitive).Count -ne 0) { throw 'Unexpected proof correction paths.' }
$allowed = @(
    "A`t.github/workflows/runtime-bootstrapper-compile-proof.yml",
    "A`tdocs/engineering/opti-runtime-bootstrapper-compile-proof.md",
    "A`ttests/release/runtime_bootstrapper_pe_audit.py",
    "A`ttests/release/test_runtime_bootstrapper_pe_audit.py",
    "A`ttests/windows-runtime-bootstrapper-compile-proof.ps1",
    "M`texperiments/RuntimeBootstrapper/probe_contract_tests.cpp",
    "M`texperiments/RuntimeBootstrapper/windows_installer_evidence.cpp"
)
$changed = @(& git -C $repo diff --name-status $base HEAD --)
if ($LASTEXITCODE -ne 0 -or $changed.Count -ne $allowed.Count -or
    @(Compare-Object -ReferenceObject $allowed -DifferenceObject $changed -CaseSensitive).Count -ne 0) { throw 'Unexpected compile-proof changes.' }
$dirty = @(& git -C $repo status --porcelain --untracked-files=all)
if ($LASTEXITCODE -ne 0 -or $dirty.Count -ne 0) { throw 'Compile proof requires a clean checkout.' }
$headTree = & git -C $repo rev-parse 'HEAD^{tree}'
if ($LASTEXITCODE -ne 0 -or $headTree -cnotmatch '\A[0-9a-f]{40}\z') { throw 'Unknown exact proof tree.' }

# Trusted preinstalled toolchain only. Never fetch an installer, script, package, SDK or runtime.
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
if (!(Test-Path -LiteralPath $vswhere -PathType Leaf)) { throw 'N/A: preinstalled Microsoft C++ SDK tooling not found; no install attempted.' }
$install = @(& $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath)
if ($LASTEXITCODE -ne 0 -or $install.Count -ne 1) { throw 'N/A: one preinstalled C++ x64 SDK toolchain required.' }
$installation = [IO.Path]::GetFullPath($install[0])
$programFiles = @($env:ProgramFiles, ${env:ProgramFiles(x86)}) | ForEach-Object { [IO.Path]::GetFullPath($_).TrimEnd('\') + '\' }
if (!@($programFiles | Where-Object { $installation.StartsWith($_,[StringComparison]::OrdinalIgnoreCase) }).Count) { throw 'Unexpected Visual Studio installation path.' }
$devcmd = Join-Path $installation 'Common7/Tools/VsDevCmd.bat'
if (!(Test-Path -LiteralPath $devcmd -PathType Leaf)) { throw 'N/A: preinstalled developer environment unavailable.' }
$python = (Get-Command python.exe -CommandType Application | Select-Object -First 1).Source
if ([string]::IsNullOrWhiteSpace($python) -or ![IO.Path]::IsPathFullyQualified($python) -or
    $python.StartsWith($repo + '\',[StringComparison]::OrdinalIgnoreCase)) { throw 'N/A: expected preinstalled Python interpreter for byte audit only.' }
$work = Join-Path $env:RUNNER_TEMP 'opti-runtime-bootstrapper-compile-proof'
if (Test-Path -LiteralPath $work) { throw 'Expected an absent isolated proof directory.' }
[IO.Directory]::CreateDirectory($work) | Out-Null
$sourceDir = Join-Path $repo 'experiments/RuntimeBootstrapper'
$manifest = Join-Path $sourceDir 'bootstrap.manifest'
$modelSource = Join-Path $sourceDir 'model_tests.cpp'
$probeSource = Join-Path $sourceDir 'probe_contract_tests.cpp'
$nativeSources = @('windows_ui.cpp','windows_runtime_probe.cpp','windows_installer_evidence.cpp') | ForEach-Object { Join-Path $sourceDir $_ }
$nativeName = 'Opti.RuntimeBootstrapper.CompileOnly.exe'
$native = Join-Path $work $nativeName
$embedded = Join-Path $work 'embedded.manifest'
$bat = Join-Path $work 'compile.cmd'
foreach ($path in @($devcmd,$manifest,$modelSource,$probeSource,$bat) + $nativeSources) {
    if ($path -match '["%!&|<>^\r\n]' -or $path -match '[^\u0020-\u007e]') { throw 'Unexpected literal SDK path.' }
}
$tester = Join-Path $repo 'tests/release/test_runtime_bootstrapper_pe_audit.py'
$auditor = Join-Path $repo 'tests/release/runtime_bootstrapper_pe_audit.py'
& $python -B $tester
if ($LASTEXITCODE -ne 0) { throw 'Pure byte-audit metadata tests failed.' }

# Compile both portable tests separately. Compile ALL three original native TUs; only the
# normal optimized linker removes unreachable COMDATs. No alternate entry, macros enabling
# action gates, /FORCE, payload resource, custom loader, package restore or link substitution.
$common = '/nologo /std:c++17 /EHsc /permissive- /W4 /utf-8 /MT /O2 /Gy /Gw /Zc:inline /guard:cf /DUNICODE /D_UNICODE /D_WIN32_WINNT=0x0A00 /DWINVER=0x0A00'
$batLines = @(
    '@echo off', 'setlocal', 'set "VSLANG=1033"',
    "call `"$devcmd`" -no_logo -arch=x64 -host_arch=x64",
    'if errorlevel 1 exit /b 2',
    'set "CL="', 'set "_CL_="', 'set "LINK="', 'set "_LINK_="',
    'if not defined VCToolsInstallDir exit /b 3', 'if not defined WindowsSdkVerBinPath exit /b 3',
    'if not defined VCToolsVersion exit /b 3', 'if not defined WindowsSDKVersion exit /b 3',
    'if not exist "%VCToolsInstallDir%bin\Hostx64\x64\cl.exe" exit /b 3',
    'if not exist "%VCToolsInstallDir%bin\Hostx64\x64\link.exe" exit /b 3',
    'if not exist "%WindowsSdkVerBinPath%x64\mt.exe" exit /b 3',
    '>toolchain.txt echo MSVC=%VCToolsVersion% SDK=%WindowsSDKVersion%',
    "`"%VCToolsInstallDir%bin\Hostx64\x64\cl.exe`" $common /WX `"$modelSource`" /Fo:model.obj /Fe:model-test.exe /link /MACHINE:X64 /SUBSYSTEM:CONSOLE /INCREMENTAL:NO /OPT:REF /GUARD:CF",
    'if errorlevel 1 exit /b 4',
    "`"%VCToolsInstallDir%bin\Hostx64\x64\cl.exe`" $common /WX `"$probeSource`" /Fo:probe.obj /Fe:probe-test.exe /link /MACHINE:X64 /SUBSYSTEM:CONSOLE /INCREMENTAL:NO /OPT:REF /GUARD:CF",
    'if errorlevel 1 exit /b 4'
)
$objects = @('windows_ui.obj','windows_runtime_probe.obj','windows_installer_evidence.obj')
for ($i=0; $i -lt $nativeSources.Count; $i++) {
    $batLines += "`"%VCToolsInstallDir%bin\Hostx64\x64\cl.exe`" $common /c `"$($nativeSources[$i])`" /Fo:$($objects[$i])"
    $batLines += 'if errorlevel 1 exit /b 5'
}
$batLines += @(
    "`"%VCToolsInstallDir%bin\Hostx64\x64\link.exe`" $($objects -join ' ') /NOLOGO /OUT:$nativeName /MACHINE:X64 /SUBSYSTEM:WINDOWS /INCREMENTAL:NO /OPT:REF /OPT:NOICF /DYNAMICBASE /HIGHENTROPYVA /NXCOMPAT /GUARD:CF /MANIFEST:EMBED /MANIFESTINPUT:`"$manifest`" /MANIFESTUAC:NO kernel32.lib user32.lib comctl32.lib advapi32.lib shell32.lib ole32.lib uuid.lib winhttp.lib bcrypt.lib wintrust.lib crypt32.lib",
    'if errorlevel 1 exit /b 6',
    "`"%WindowsSdkVerBinPath%x64\mt.exe`" -nologo -inputresource:`"$nativeName;#1`" -out:embedded.manifest",
    'if errorlevel 1 exit /b 7',
    'exit /b 0'
)
$batLines | Set-Content -LiteralPath $bat -Encoding ascii
Push-Location $work
try { & $env:ComSpec /d /c compile.cmd; if ($LASTEXITCODE -ne 0) { throw "Compile/link/extract failed (stage $LASTEXITCODE). Native EXE not executed." } }
finally { Pop-Location }
foreach ($expected in @('toolchain.txt','model-test.exe','probe-test.exe') + $objects + @($nativeName,'embedded.manifest')) {
    if (!(Test-Path -LiteralPath (Join-Path $work $expected) -PathType Leaf)) { throw 'Expected compile-only output absent.' }
}
$toolchain = (Get-Content -LiteralPath (Join-Path $work 'toolchain.txt') -Raw).Trim()
if ($toolchain -cnotmatch '\AMSVC=[0-9]+\.[0-9]+\.[0-9]+(?:\.[0-9]+)? SDK=[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+\\?\z') { throw 'Unconfirmed compiler/SDK version.' }
Write-Host "BOOTSTRAPPER_TOOLCHAIN $toolchain"
Write-Host 'BOOTSTRAPPER_LINK_PASS: original three native TUs linked as /MT x64 GUI; native GUI not launched.'

# The ONLY executables run are the two fixed portable model tests with no native port linked.
function Invoke-PortableTest([string]$name, [string]$expected) {
    if ($name -cnotin @('model-test.exe','probe-test.exe')) { throw 'Not an authorized pure portable test.' }
    $p = [Diagnostics.Process]::new()
    $p.StartInfo.FileName = Join-Path $work $name
    $p.StartInfo.WorkingDirectory = $work
    $p.StartInfo.UseShellExecute = $false
    $p.StartInfo.RedirectStandardOutput = $true
    $p.StartInfo.RedirectStandardError = $true
    try {
        if (!$p.Start()) { throw 'Portable test failed to start.' }
        $out = $p.StandardOutput.ReadToEndAsync(); $err = $p.StandardError.ReadToEndAsync()
        if (!$p.WaitForExit(20000)) {
            try { $p.Kill(); $null = $p.WaitForExit(2000) } catch [InvalidOperationException] { }
            throw 'Owned portable test exceeded its deadline.'
        }
        if ($p.ExitCode -ne 0 -or $out.GetAwaiter().GetResult().Trim() -cne $expected -or
            ![string]::IsNullOrWhiteSpace($err.GetAwaiter().GetResult())) { throw 'Missing exact portable synthetic test receipt.' }
        Write-Host $expected
    } finally { $p.Dispose() }
}
Invoke-PortableTest 'model-test.exe' 'PASS: 12 independent synthetic runtime bootstrapper groups; native activation disabled'
Invoke-PortableTest 'probe-test.exe' 'Runtime prerequisite portable tests passed (414 checks; no native operations)'
$proof = @(& $python -B $auditor $native $embedded)
if ($LASTEXITCODE -ne 0 -or $proof.Count -ne 1 -or $proof[0].Length -gt 16384) { throw 'Missing closed native import/manifest audit receipt.' }
$receipt = $proof[0] | ConvertFrom-Json -AsHashtable -Depth 20
$sha = (Get-FileHash -LiteralPath $native -Algorithm SHA256).Hash.ToLowerInvariant()
if ($receipt.schema -cne 'opti.runtime-bootstrapper.compile-import-audit.v1' -or $receipt.sha256 -cne $sha -or
    $receipt.machine -cne 'AMD64' -or $receipt.subsystem -cne 'WindowsGui' -or $receipt.clr -ne $false -or
    $receipt.delayImports -ne $false -or $receipt.executionLevel -cne 'asInvoker' -or $receipt.uiAccess -ne $false -or
    $receipt.executedNativeBootstrapper -ne $false -or $receipt.approvedInstallerOrPayload -ne $false) { throw 'Wrong proof scope or artifact identity.' }
Write-Host "BOOTSTRAPPER_PE_AUDIT $($proof[0])"
@("Exact compile-only source: $head", "Tree: $headTree", "Experiment tree (only reviewed unsigned fixture and dormant HWND type corrections): $tree", "Toolchain: $toolchain",
    "Native GUI SHA-256 (runner only): $sha", 'PASS: 12 model groups, 414 receipt checks, 8 byte-audit test groups.',
    'PASS: native x64 GUI /MT compile/link and embedded asInvoker manifest; closed direct-import inventory; no CLR/delay imports.',
    'Native bootstrapper NOT EXECUTED. No UI, runtime detection, installer, download, trust/network, registry or payload launch tested/enabled. No binary or notice/licensing approval for release.') | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Encoding utf8
