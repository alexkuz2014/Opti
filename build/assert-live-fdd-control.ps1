[CmdletBinding()]
param([Parameter(Mandatory)][ValidateSet('stage','promote')][string]$Mode)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($env:GITHUB_ACTIONS -cne 'true' -or $env:GITHUB_REPOSITORY_ID -cne '1449877776' -or
    $env:GITHUB_REPOSITORY -cne 'alexkuz2014/Opti' -or $env:GITHUB_REF -cne 'refs/heads/main' -or -not $env:GH_TOKEN -or
    $env:GITHUB_SHA -cnotmatch '\A[0-9a-f]{40}\z') { throw 'Trusted main control context required.' }
$live = & gh api 'repos/alexkuz2014/Opti/git/ref/heads/main' --method GET
if ($LASTEXITCODE -ne 0 -or ($live | ConvertFrom-Json).object.sha -cne $env:GITHUB_SHA) { throw 'Live trusted main changed; no retention or promotion.' }

# Recheck deletion/edit after potentially lengthy staging. This read-only guard never acts on
# arbitrary comment text; it compares the literal exact owner command and original receipt.
if ($env:GITHUB_EVENT_NAME -ceq 'issue_comment') {
    if ($env:GITHUB_ACTOR_ID -cne '75032967' -or $env:GITHUB_RUN_ATTEMPT -cne '1') { throw 'Owner creation event required.' }
    $event = Get-Content -LiteralPath $env:GITHUB_EVENT_PATH -Raw | ConvertFrom-Json
    $id = [string]$event.comment.id
    $command = "/opti-$Mode v2.2.0-preview"
    if ($id -cnotmatch '\A[1-9][0-9]{0,18}\z' -or $event.action -cne 'created' -or $event.issue.number -ne 11 -or
        $event.comment.body -cne $command -or $event.comment.user.id -ne 75032967) { throw 'Original owner comment identity differs.' }
    $raw = & gh api "repos/alexkuz2014/Opti/issues/comments/$id" --method GET
    if ($LASTEXITCODE -ne 0) { throw 'Owner command was deleted or could not be rechecked.' }
    $current = $raw | ConvertFrom-Json
    if ([string]$current.id -cne $id -or $current.body -cne $command -or $current.user.id -ne 75032967 -or
        $current.author_association -cne 'OWNER' -or $current.issue_url -cne 'https://api.github.com/repos/alexkuz2014/Opti/issues/11' -or
        $current.created_at -ne $event.comment.created_at -or $current.updated_at -ne $event.comment.updated_at) {
        throw 'Owner command changed before retention or release.'
    }
} elseif ($env:GITHUB_EVENT_NAME -ceq 'workflow_dispatch') {
    # The reviewed CI-manifest fallback still requires the actual owner, not merely a manual event.
    $path = 'build/preview-fdd-promotion-approval.json'
    if ($Mode -eq 'promote' -and (Test-Path -LiteralPath $path -PathType Leaf) -and
        (Get-Content -LiteralPath $path -Raw | ConvertFrom-Json).stageEvent -ceq 'pull_request') {
        if ($env:GITHUB_ACTOR_ID -cne '75032967' -or $env:GITHUB_ACTOR -cne 'alexkuz2014' -or
            $env:GITHUB_TRIGGERING_ACTOR -cne 'alexkuz2014' -or $env:GITHUB_RUN_ATTEMPT -cne '1') { throw 'Owner manual CI release event required.' }
    }
} else { throw 'Unexpected authorization event.' }
