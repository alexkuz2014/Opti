[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Policy,
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{40}\z')][string]$ExpectedCommit,
    [Parameter(Mandatory)][ValidatePattern('\A[1-9][0-9]{0,18}\z')][string]$CiRun
)
# GitHub Actions trusted control workflow only, read-only API calls.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($env:GITHUB_ACTIONS -cne 'true' -or -not $env:GITHUB_REPOSITORY -or -not $env:GH_TOKEN) { throw 'Trusted Actions context required.' }
$p = Get-Content -LiteralPath $Policy -Raw | ConvertFrom-Json
$c = $p.ci
if ($p.status -cne 'APPROVED_EXACT_FDD_PREVIEW_DISTRIBUTION' -or $p.source.commit -cne $ExpectedCommit -or
    $c.runId -cne $CiRun -or $c.runAttempt -cnotmatch '\A[1-9][0-9]{0,18}\z' -or
    $c.artifactId -cnotmatch '\A[1-9][0-9]{0,18}\z' -or $c.artifactDigest -cnotmatch '\Asha256:[0-9a-f]{64}\z') {
    throw 'Exact approved CI identity is absent.'
}
function Get-GitHubJson([string]$Endpoint) {
    $payload = & gh api $Endpoint
    if ($LASTEXITCODE -ne 0) { throw 'Read-only GitHub evidence lookup failed.' }
    return ($payload | ConvertFrom-Json)
}
$prefix = "repos/$env:GITHUB_REPOSITORY/actions"
$run = Get-GitHubJson "$prefix/runs/$CiRun"
$jobs = Get-GitHubJson "$prefix/runs/$CiRun/attempts/$($c.runAttempt)/jobs?per_page=100"
$artifact = Get-GitHubJson "$prefix/artifacts/$($c.artifactId)"
$receipt = @{run=$run; jobs=$jobs; artifact=$artifact} | ConvertTo-Json -Depth 100 -Compress
$id = $receipt | python -B (Join-Path $PSScriptRoot 'preview-fdd-release-gate.py') proof-ci --policy $Policy --commit $ExpectedCommit --ci-run $CiRun --repository $env:GITHUB_REPOSITORY
if ($LASTEXITCODE -ne 0 -or $id -cnotmatch '\A[1-9][0-9]{0,18}\z') { throw 'Exact CI proof not accepted.' }
Write-Output $id
