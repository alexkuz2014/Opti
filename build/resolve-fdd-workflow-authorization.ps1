[CmdletBinding()]
param([Parameter(Mandatory)][ValidateSet('stage','promote')][string]$Mode)
# This resolver runs on a separate read-only control job. Comment contents are never interpolated.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($env:GITHUB_ACTIONS -cne 'true' -or $env:GITHUB_REPOSITORY_ID -cne '1449877776' -or
    $env:GITHUB_REPOSITORY -cne 'alexkuz2014/Opti' -or $env:GITHUB_REF -cne 'refs/heads/main' -or
    $env:GITHUB_SHA -cnotmatch '\A[0-9a-f]{40}\z' -or -not $env:GITHUB_OUTPUT -or -not $env:GH_TOKEN) {
    throw 'Trusted main control context required.'
}
function RequireMatch([string]$Value,[string]$Pattern) {
    if ($Value -cnotmatch $Pattern) { throw 'Required exact workflow authorization value is absent.' }
    return $Value
}
$sha = '\A[0-9a-f]{40}\z'
$number = '\A[1-9][0-9]{0,18}\z'
$digest = '\Asha256:[0-9a-f]{64}\z'
$hash = '\A[0-9a-f]{64}\z'
$live = & gh api 'repos/alexkuz2014/Opti/git/ref/heads/main' --method GET
if ($LASTEXITCODE -ne 0 -or ($live | ConvertFrom-Json).object.sha -cne $env:GITHUB_SHA) { throw 'Live trusted main changed.' }
$path = 'build/preview-fdd-approval.json'
if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw 'No exact reviewed FDD distribution policy.' }
$policy = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
$output = [ordered]@{}
if ($env:GITHUB_EVENT_NAME -ceq 'workflow_dispatch') {
    $output.request_kind = 'manual'
    $output.source_commit = RequireMatch $env:REQUESTED_COMMIT $sha
    if ($policy.source.commit -cne $output.source_commit) { throw 'Manual input not covered by reviewed policy.' }
    $output.ci_run = RequireMatch $policy.ci.runId $number
    if ($Mode -eq 'stage') {
        if ((RequireMatch $env:REQUESTED_CI_RUN $number) -cne $output.ci_run) { throw 'Reviewed CI input differs.' }
    } else {
        $output.stage_run = RequireMatch $env:REQUESTED_STAGE_RUN $number
        $output.stage_artifact = RequireMatch $env:REQUESTED_STAGE_ARTIFACT $number
        $output.stage_digest = RequireMatch $env:REQUESTED_STAGE_DIGEST $digest
        $output.zip_sha = RequireMatch $env:REQUESTED_ZIP_SHA $hash
        $output.retention_control = $env:GITHUB_SHA
        $output.stage_attempt = ''
        $output.stage_event = ''
        $output.public_assets = ''
        $promotionPath = 'build/preview-fdd-promotion-approval.json'
        if ((Test-Path -LiteralPath $promotionPath -PathType Leaf) -and (Get-Content -LiteralPath $promotionPath -Raw | ConvertFrom-Json).stageEvent -ceq 'pull_request') {
            # Explicit owner manual CI reuse: same trusted committed promotion manifest and Git
            # proof as the command route, but authenticate the actual manual event rather than a comment.
            $temp = Join-Path $env:RUNNER_TEMP 'opti-manual-ci-authorization'
            if (Test-Path -LiteralPath $temp) { throw 'Unexpected authorization directory.' }
            New-Item -ItemType Directory -Path $temp | Out-Null
            $prFile = Join-Path $temp 'pr.json'
            $receiptFile = Join-Path $temp 'authorized.json'
            & gh api 'repos/alexkuz2014/Opti/pulls/11' --method GET | Set-Content -LiteralPath $prFile -Encoding utf8
            if ($LASTEXITCODE -ne 0) { throw 'Current approved PR identity could not be checked.' }
            python -B build/preview-fdd-comment-guard.py --event $env:GITHUB_EVENT_PATH --pr $prFile --repo (Get-Location).Path --command promote --manual-ci-promote --output $receiptFile
            if ($LASTEXITCODE -ne 0) { throw 'Explicit owner manual retained-CI authorization denied.' }
            $receipt = Get-Content -LiteralPath $receiptFile -Raw | ConvertFrom-Json -AsHashtable
            if ($receipt.command -cne 'promote' -or $receipt.stageEvent -cne 'pull_request' -or
                $receipt.sourceCommit -cne $output.source_commit -or $receipt.ciRunId -cne $output.ci_run -or
                $receipt.stageRunId -cne $output.stage_run -or $receipt.stageArtifactId -cne $output.stage_artifact -or
                $receipt.stageArtifactDigest -cne $output.stage_digest -or $receipt.primaryZipSha256 -cne $output.zip_sha) {
                throw 'Owner manual inputs differ from committed exact CI promotion approval.'
            }
            $output.request_kind = 'owner-manual-ci'
            $output.retention_control = RequireMatch $receipt.retentionControlCommit $sha
            $output.stage_attempt = RequireMatch $receipt.stageAttempt $number
            $output.stage_event = 'pull_request'
            $output.public_assets = $receipt.publicAssets | ConvertTo-Json -Compress -Depth 3
        }
    }
} elseif ($env:GITHUB_EVENT_NAME -ceq 'issue_comment') {
    if ($env:GITHUB_RUN_ATTEMPT -cne '1' -or $env:GITHUB_ACTOR_ID -cne '75032967') { throw 'Only the authorized owner creation event can request FDD work.' }
    $event = Get-Content -LiteralPath $env:GITHUB_EVENT_PATH -Raw | ConvertFrom-Json
    $commentId = RequireMatch ([string]$event.comment.id) $number
    $temp = Join-Path $env:RUNNER_TEMP "opti-comment-authorization-$Mode"
    if (Test-Path -LiteralPath $temp) { throw 'Unexpected authorization directory.' }
    New-Item -ItemType Directory -Path $temp | Out-Null
    $prFile = Join-Path $temp 'pr.json'
    $commentFile = Join-Path $temp 'comment.json'
    $receiptFile = Join-Path $temp 'authorized.json'
    & gh api 'repos/alexkuz2014/Opti/pulls/11' --method GET | Set-Content -LiteralPath $prFile -Encoding utf8
    if ($LASTEXITCODE -ne 0) { throw 'Current approved PR identity could not be checked.' }
    & gh api "repos/alexkuz2014/Opti/issues/comments/$commentId" --method GET | Set-Content -LiteralPath $commentFile -Encoding utf8
    if ($LASTEXITCODE -ne 0) { throw 'Current owner comment could not be verified.' }
    python -B build/preview-fdd-comment-guard.py --event $env:GITHUB_EVENT_PATH --pr $prFile --comment $commentFile --repo (Get-Location).Path --command $Mode --output $receiptFile
    if ($LASTEXITCODE -ne 0) { throw 'Explicit owner comment did not pass the default-branch guard.' }
    $receipt = Get-Content -LiteralPath $receiptFile -Raw | ConvertFrom-Json -AsHashtable
    if ($receipt.command -cne $Mode) { throw 'Unexpected authorized command.' }
    $output.request_kind = 'owner-comment'
    $output.source_commit = RequireMatch $receipt.sourceCommit $sha
    $output.ci_run = RequireMatch $receipt.ciRunId $number
    if ($Mode -eq 'promote') {
        $output.stage_run = RequireMatch $receipt.stageRunId $number
        $output.stage_artifact = RequireMatch $receipt.stageArtifactId $number
        $output.stage_digest = RequireMatch $receipt.stageArtifactDigest $digest
        $output.zip_sha = RequireMatch $receipt.primaryZipSha256 $hash
        $output.retention_control = RequireMatch $receipt.retentionControlCommit $sha
        $output.stage_attempt = RequireMatch $receipt.stageAttempt $number
        if ($receipt.stageEvent -cnotin @('issue_comment','workflow_dispatch','pull_request')) { throw 'Unexpected approved retention event.' }
        $output.stage_event = $receipt.stageEvent
        # The pure guard accepts exactly the fixed public asset set and lowercase SHA-256 values.
        # This is compact JSON from the trusted approval manifest, not from the comment text.
        $output.public_assets = $receipt.publicAssets | ConvertTo-Json -Compress -Depth 3
    }
} else { throw 'Unexpected workflow event.' }
foreach ($key in $output.Keys) {
    if ([string]$output[$key] -match '[\r\n]') { throw 'Unexpected authorization output.' }
    "$key=$($output[$key])" >> $env:GITHUB_OUTPUT
}
