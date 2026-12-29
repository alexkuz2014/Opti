# Separate, read-only engineering parser for the fixed journal witness only.
# No child, process policy, native calls, authority, publication or raw log output.
# Reuse the unchanged closed fault/progress vocabulary from the prior owned proof.
. (Join-Path $PSScriptRoot 'windows-owned-ecoqos-proof-receipt.ps1')

function Test-OwnedEcoQosJournalOnlyStableProgress([string]$Progress) {
    if (-not (Test-OwnedEcoQosProgressToken $Progress)) { return $false }
    $p=$Progress.Split(',')
    if ($p -ccontains 'over') { return $false }
    # Exact fixed journal-only route: one private root and one fixed stage, no child/policy path.
    return [int]$p[0] -gt 0 -and [int]$p[1] -gt 0 -and
        $p[2] -ceq '1' -and $p[3] -ceq '1' -and $p[4] -ceq '1' -and $p[5] -ceq '2' -and $p[6] -ceq '1' -and
        $p[7] -ceq '2' -and [int]$p[8] -gt 0 -and [int]$p[9] -gt 0 -and [int]$p[10] -gt 0 -and
        $p[11] -ceq '1' -and $p[12] -ceq '1' -and
        $p[13] -ceq '0' -and $p[14] -ceq '0' -and $p[15] -ceq '0' -and $p[16] -ceq '0' -and
        $p[17] -ceq 'u' -and $p[18] -ceq '1' -and $p[19] -ceq 'u' -and $p[20] -ceq 'u' -and $p[21] -ceq 'u'
}

function ConvertFrom-OwnedEcoQosJournalWitnessOnlyReceipt([string]$Payload) {
    if ($Payload.Length -le 0 -or $Payload.Length -gt 2048 -or $Payload -cmatch '[^\x21-\x7e]') { return $null }
    $keys=@('gate','outcome','status','freshness','refusal','records','lastWrite','change','comparisonMask','canPublish','namespaceCrashDurability','diag','cleanup','progress')
    $parts=$Payload.Split(';')
    if ($parts.Length -ne $keys.Count) { return $null }
    $v=[ordered]@{}
    for($i=0;$i -lt $keys.Count;$i++) {
        $prefix=$keys[$i]+':'
        if (-not $parts[$i].StartsWith($prefix,[StringComparison]::Ordinal)) { return $null }
        $v[$keys[$i]]=$parts[$i].Substring($prefix.Length)
    }
    $refusals=@('None','Unavailable','RootUnconfirmed','RecordSet','InventoryIncomplete','DirectoryDrift','DirectoryBinding',
        'HeldMetadataUnconfirmed','HeldMetadataDrift','AclUnconfirmed','ExpectedBytesMismatch','PriorSealDrift','ObservationFailed')
    if ($v.gate -cnotin @('denied','passed') -or $v.outcome -cnotin @('failed','passed') -or
        $v.status -cnotin @('Refused','StableCurrentBytes') -or
        $v.freshness -cnotin @('Unknown','CrossViewMatched','CrossViewTimestampFreshnessUnknown') -or $v.refusal -cnotin $refusals -or
        $v.records -cnotin @('u','1') -or $v.lastWrite -cnotin @('u','0','1') -or $v.change -cnotin @('u','0','1') -or
        $v.comparisonMask -cnotmatch '\A(?:u|[0-9a-f]{8})\z' -or $v.canPublish -cne '0' -or $v.namespaceCrashDurability -cne '0' -or
        -not (Test-OwnedEcoQosFaultToken $v.diag) -or -not (Test-OwnedEcoQosFaultToken $v.cleanup) -or
        -not (Test-OwnedEcoQosProgressToken $v.progress)) { return $null }
    # Fixed predicate mask only: thirteen known bits, no native/raw metadata values.
    $mask=$null
    if ($v.comparisonMask -cne 'u') {
        $mask=[Convert]::ToUInt32($v.comparisonMask,16)
        if ($mask -gt 0x1fff) { return $null }
    }
    if ($v.status -ceq 'Refused') {
        if ($v.freshness -cne 'Unknown' -or $v.refusal -ceq 'None' -or $v.records -cne 'u' -or
            $v.lastWrite -cne 'u' -or $v.change -cne 'u') { return $null }
        # A known refusal mask describes only DirectoryBinding and must contain at least one
        # non-time predicate: time-only differences are not a refused current-bytes witness.
        if ($null -ne $mask -and ($v.refusal -cne 'DirectoryBinding' -or $mask -eq 0 -or ($mask -band 0x07ff) -eq 0)) { return $null }
    } else {
        if ($v.gate -cne 'passed' -or $v.records -cne '1' -or $v.refusal -cne 'None' -or
            $v.lastWrite -cnotin @('0','1') -or $v.change -cnotin @('0','1')) { return $null }
        $expectedFreshness=if($v.lastWrite -ceq '1' -and $v.change -ceq '1'){'CrossViewMatched'}else{'CrossViewTimestampFreshnessUnknown'}
        $expectedMask=0
        if ($v.lastWrite -ceq '0') { $expectedMask=$expectedMask -bor 0x0800 }
        if ($v.change -ceq '0') { $expectedMask=$expectedMask -bor 0x1000 }
        if ($v.freshness -cne $expectedFreshness -or $null -eq $mask -or $mask -ne $expectedMask) { return $null }
    }
    if ($v.gate -ceq 'denied') {
        # Explicit gate refusal never creates a journal or touches a child. Do not invent counts.
        $defaultProgress='0,0,u,u,u,u,u,0,0,0,0,u,u,0,0,0,0,u,u,u,u,u'
        if ($v.outcome -cne 'failed' -or $v.status -cne 'Refused' -or $v.refusal -cne 'Unavailable' -or $null -ne $mask -or
            $v.diag -cne 'Gate.Gate.Check.u.u.u' -or $v.cleanup -cne 'none' -or $v.progress -cne $defaultProgress) { return $null }
    }
    $qualifies=$v.gate -ceq 'passed' -and $v.status -ceq 'StableCurrentBytes' -and $v.diag -ceq 'none' -and
        $v.cleanup -ceq 'none' -and (Test-OwnedEcoQosJournalOnlyStableProgress $v.progress)
    if (($v.outcome -ceq 'passed') -ne $qualifies) { return $null }
    # A stable current-bytes witness (even matched timestamps) grants neither publication authority
    # nor crash durability. Unknown comparisons are null, never inferred false or zero.
    return [pscustomobject][ordered]@{gate=$v.gate;outcome=$v.outcome;status=$v.status;freshness=$v.freshness;refusal=$v.refusal;
        records=$(if($v.records -ceq 'u'){$null}else{[int]$v.records});
        lastWrite=$(if($v.lastWrite -ceq 'u'){$null}else{[int]$v.lastWrite});
        change=$(if($v.change -ceq 'u'){$null}else{[int]$v.change});
        comparisonMask=$(if($null -eq $mask){$null}else{$v.comparisonMask});
        canPublish=0;namespaceCrashDurability=0;diag=$v.diag;cleanup=$v.cleanup;progress=$v.progress}
}

function Get-OwnedEcoQosJournalWitnessOnlyMarker([string]$Text) {
    $token='OPTI_ECOQOS_JOURNAL_WITNESS_ONLY_RECEIPT_V1'
    $needle=[regex]::Escape($token)
    $opts=[Text.RegularExpressions.RegexOptions]::CultureInvariant
    # Count malformed/case-varied occurrences too; one valid receipt cannot hide duplicates.
    $hits=[regex]::Matches($Text,$needle,($opts -bor [Text.RegularExpressions.RegexOptions]::IgnoreCase)).Count
    if ($hits -eq 0) { return [pscustomobject]@{Status='missing';Payload=$null} }
    if ($hits -ne 1) { return [pscustomobject]@{Status='multiple';Payload=$null} }
    $match=[regex]::Match($Text,('^[ \t]*'+$needle+'=(?<payload>[\x21-\x7e]+)[ \t]*\r?$'),($opts -bor [Text.RegularExpressions.RegexOptions]::Multiline))
    if (-not $match.Success) { return [pscustomobject]@{Status='malformed';Payload=$null} }
    return [pscustomobject]@{Status='exact';Payload=$match.Groups['payload'].Value}
}

function New-OwnedEcoQosJournalWitnessOnlyDisposition([string]$Status,[AllowNull()][Nullable[int]]$NativeExitCode,
    [string]$TrxOutcome='unknown',[string]$NotRunMarker='unknown',[AllowNull()][object]$Receipt=$null) {
    # Fixed validated semantics only; no raw stdout/XML/path/native identities.
    return [pscustomobject][ordered]@{schema='opti.ecoqos.journal-witness-only.proof-disposition.v1';status=$Status;
        nativeExitCode=$NativeExitCode;trxOutcome=$TrxOutcome;notRunMarker=$NotRunMarker;receipt=$Receipt;passed=($Status -ceq 'passed')}
}

function Read-OwnedEcoQosJournalWitnessOnlyTrx([string]$TrxPath,[AllowNull()][Nullable[int]]$NativeExitCode) {
    $stream=$null; $reader=$null
    try { $info=Get-Item -LiteralPath $TrxPath -Force -ErrorAction Stop }
    catch { return New-OwnedEcoQosJournalWitnessOnlyDisposition 'trxMissing' $NativeExitCode }
    try {
        if ($info -isnot [IO.FileInfo] -or ($info.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 -or
            $info.Length -le 0 -or $info.Length -gt 2097152) { return New-OwnedEcoQosJournalWitnessOnlyDisposition 'trxUnsafeOrOversized' $NativeExitCode }
        for($parent=$info.Directory; $null -ne $parent; $parent=$parent.Parent) {
            if (($parent.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { return New-OwnedEcoQosJournalWitnessOnlyDisposition 'trxUnsafeOrOversized' $NativeExitCode }
        }
        $stream=[IO.File]::Open($info.FullName,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
        if ($stream.Length -le 0 -or $stream.Length -gt 2097152) { return New-OwnedEcoQosJournalWitnessOnlyDisposition 'trxUnsafeOrOversized' $NativeExitCode }
        $settings=[Xml.XmlReaderSettings]::new(); $settings.DtdProcessing=[Xml.DtdProcessing]::Prohibit
        $settings.XmlResolver=$null; $settings.MaxCharactersInDocument=2097152; $settings.MaxCharactersFromEntities=0
        $reader=[Xml.XmlReader]::Create($stream,$settings)
        $xml=[Xml.XmlDocument]::new(); $xml.XmlResolver=$null; $xml.Load($reader)
    } catch { return New-OwnedEcoQosJournalWitnessOnlyDisposition 'trxMalformed' $NativeExitCode }
    finally { if ($null -ne $reader) { $reader.Dispose() }; if ($null -ne $stream) { $stream.Dispose() } }
    try {
        $uri='http://microsoft.com/schemas/VisualStudio/TeamTest/2010'
        if ($xml.DocumentElement.LocalName -cne 'TestRun' -or $xml.DocumentElement.NamespaceURI -cne $uri) { return New-OwnedEcoQosJournalWitnessOnlyDisposition 'trxMalformed' $NativeExitCode }
        $ns=[Xml.XmlNamespaceManager]::new($xml.NameTable); $ns.AddNamespace('trx',$uri)
        $all=@($xml.SelectNodes('//*[local-name()="UnitTestResult"]'))
        if ($all.Count -eq 0) { return New-OwnedEcoQosJournalWitnessOnlyDisposition 'noDiscovery' $NativeExitCode }
        if ($all.Count -ne 1) { return New-OwnedEcoQosJournalWitnessOnlyDisposition 'multipleTestResults' $NativeExitCode }
        $groups=@($xml.SelectNodes('/trx:TestRun/trx:Results',$ns)); $rows=@($xml.SelectNodes('/trx:TestRun/trx:Results/trx:UnitTestResult',$ns))
        if ($groups.Count -ne 1 -or $rows.Count -ne 1 -or -not [object]::ReferenceEquals($all[0],$rows[0])) { return New-OwnedEcoQosJournalWitnessOnlyDisposition 'trxMalformed' $NativeExitCode }
        $row=$rows[0]
        if ($row.GetAttribute('testName') -cne 'Opti.Tests.WindowsOwnedEcoQosJournalWitnessNativeTests.ActualHostedWindowsJournalWitnessOnly') { return New-OwnedEcoQosJournalWitnessOnlyDisposition 'wrongTest' $NativeExitCode }
        $outcome=$row.GetAttribute('outcome')
        if ($outcome -cnotin @('Passed','Failed','NotExecuted','Error','Timeout','Aborted','Inconclusive','NotRunnable','Disconnected','Warning','Completed','PassedButRunAborted','InProgress','Pending','NotFound')) { return New-OwnedEcoQosJournalWitnessOnlyDisposition 'trxInvalidOutcome' $NativeExitCode }
        $outputs=@($row.SelectNodes('trx:Output',$ns)); $stdout=@($row.SelectNodes('trx:Output/trx:StdOut',$ns))
        if ($outputs.Count -gt 1 -or $stdout.Count -gt 1) { return New-OwnedEcoQosJournalWitnessOnlyDisposition 'multipleStdOut' $NativeExitCode $outcome }
        if ($stdout.Count -eq 0) { return New-OwnedEcoQosJournalWitnessOnlyDisposition 'missingStdOut' $NativeExitCode $outcome }
        foreach($node in $stdout[0].ChildNodes) {
            if ($node.NodeType -notin @([Xml.XmlNodeType]::Text,[Xml.XmlNodeType]::CDATA,[Xml.XmlNodeType]::Whitespace,[Xml.XmlNodeType]::SignificantWhitespace)) { return New-OwnedEcoQosJournalWitnessOnlyDisposition 'invalidStdOut' $NativeExitCode $outcome }
        }
        $text=$stdout[0].InnerText
        if ($text.Length -gt 65536) { return New-OwnedEcoQosJournalWitnessOnlyDisposition 'invalidStdOut' $NativeExitCode $outcome }
        if ($text.IndexOf('OPTI_BRAIN_OWNED_CHILD_COORDINATOR_', [StringComparison]::OrdinalIgnoreCase) -ge 0) { return New-OwnedEcoQosJournalWitnessOnlyDisposition 'unexpectedOwnedChildMarker' $NativeExitCode $outcome }
        $fixed=Get-OwnedEcoQosJournalWitnessOnlyMarker $text
        $notRun=Get-OwnedEcoQosMarker $text 'OPTI_ECOQOS_JOURNAL_WITNESS_ONLY_NOT_RUN' $false
        if ($fixed.Status -ceq 'multiple') { return New-OwnedEcoQosJournalWitnessOnlyDisposition 'multipleReceipts' $NativeExitCode $outcome $notRun.Status }
        if ($fixed.Status -ceq 'malformed') { return New-OwnedEcoQosJournalWitnessOnlyDisposition 'malformedReceipt' $NativeExitCode $outcome $notRun.Status }
        if ($fixed.Status -ceq 'missing') {
            if ($notRun.Status -ceq 'exact') {
                if ($null -eq $NativeExitCode -or $NativeExitCode -ne 0 -or $outcome -cne 'Passed') { return New-OwnedEcoQosJournalWitnessOnlyDisposition 'outcomeMismatch' $NativeExitCode $outcome $notRun.Status }
                return New-OwnedEcoQosJournalWitnessOnlyDisposition 'notRun' $NativeExitCode $outcome $notRun.Status
            }
            if ($notRun.Status -cne 'missing') { return New-OwnedEcoQosJournalWitnessOnlyDisposition 'invalidNotRunMarker' $NativeExitCode $outcome $notRun.Status }
            return New-OwnedEcoQosJournalWitnessOnlyDisposition 'missingReceipt' $NativeExitCode $outcome $notRun.Status
        }
        if ($notRun.Status -cne 'missing') { return New-OwnedEcoQosJournalWitnessOnlyDisposition 'unexpectedNotRunMarker' $NativeExitCode $outcome $notRun.Status }
        $receipt=ConvertFrom-OwnedEcoQosJournalWitnessOnlyReceipt $fixed.Payload
        if ($null -eq $receipt) { return New-OwnedEcoQosJournalWitnessOnlyDisposition 'malformedReceipt' $NativeExitCode $outcome $notRun.Status }
        if ($receipt.outcome -ceq 'passed') {
            if ($null -eq $NativeExitCode -or $NativeExitCode -ne 0 -or $outcome -cne 'Passed') { return New-OwnedEcoQosJournalWitnessOnlyDisposition 'outcomeMismatch' $NativeExitCode $outcome $notRun.Status $receipt }
            return New-OwnedEcoQosJournalWitnessOnlyDisposition 'passed' $NativeExitCode $outcome $notRun.Status $receipt
        }
        if (($null -ne $NativeExitCode -and $NativeExitCode -eq 0) -or $outcome -ceq 'Passed' -or $outcome -ceq 'NotExecuted') { return New-OwnedEcoQosJournalWitnessOnlyDisposition 'outcomeMismatch' $NativeExitCode $outcome $notRun.Status $receipt }
        if ($receipt.gate -ceq 'denied') { return New-OwnedEcoQosJournalWitnessOnlyDisposition 'gateDenied' $NativeExitCode $outcome $notRun.Status $receipt }
        return New-OwnedEcoQosJournalWitnessOnlyDisposition 'fixtureFailed' $NativeExitCode $outcome $notRun.Status $receipt
    } catch { return New-OwnedEcoQosJournalWitnessOnlyDisposition 'trxMalformed' $NativeExitCode }
}
