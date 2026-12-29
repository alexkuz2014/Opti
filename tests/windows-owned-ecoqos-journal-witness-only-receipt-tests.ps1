# Inert synthetic TRX and receipt fixtures only; no native journal/child/policy or external operations.
$ErrorActionPreference='Stop';Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'windows-owned-ecoqos-journal-witness-only-receipt.ps1')
$root=Join-Path ([IO.Path]::GetTempPath()) ('opti-journal-only-receipt-'+[guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($root)|Out-Null
$path=Join-Path $root 'proof.trx'
$fqn='Opti.Tests.WindowsOwnedEcoQosJournalWitnessNativeTests.ActualHostedWindowsJournalWitnessOnly'
$oldFqn='Opti.Tests.BrainOwnedTrialLifecycleTests.ActualHostedWindowsOwnedChildCoordinatorRoundTrip'
$prefix='OPTI_ECOQOS_JOURNAL_WITNESS_ONLY_RECEIPT_V1='
$notRun='OPTI_ECOQOS_JOURNAL_WITNESS_ONLY_NOT_RUN'
$ns='http://microsoft.com/schemas/VisualStudio/TeamTest/2010'
$defaultProgress='0,0,u,u,u,u,u,0,0,0,0,u,u,0,0,0,0,u,u,u,u,u'
$stableProgress='3,4,1,1,1,2,1,2,8,7,1024,1,1,0,0,0,0,u,1,u,u,u'
$script:cases=0
function Make-Receipt([hashtable]$Override=@{}) {
    $v=[ordered]@{gate='passed';outcome='passed';status='StableCurrentBytes';freshness='CrossViewMatched';refusal='None';records='1';
        lastWrite='1';change='1';comparisonMask='00000000';canPublish='0';namespaceCrashDurability='0';diag='none';cleanup='none';progress=$stableProgress}
    foreach($key in $Override.Keys){$v[$key]=$Override[$key]}
    return ($v.Keys | ForEach-Object { "${_}:$($v[$_])" }) -join ';'
}
function Refused-Receipt([string]$Refusal,[hashtable]$Override=@{}) {
    $v=@{outcome='failed';status='Refused';freshness='Unknown';refusal=$Refusal;records='u';lastWrite='u';change='u';comparisonMask='u';progress=$defaultProgress}
    foreach($key in $Override.Keys){$v[$key]=$Override[$key]};return Make-Receipt $v
}
function Output-Receipt([string]$Receipt){return "inert synthetic noise`r`n    $prefix$Receipt`r`n"}
function Make-Trx([string]$StdOut,[string]$Outcome='Passed',[string]$Name=$fqn,[string]$ExtraRow='', [string]$ExtraOutput='', [string]$AfterResults='') {
    $escaped=[Security.SecurityElement]::Escape($StdOut)
    return "<?xml version=`"1.0`" encoding=`"utf-8`"?><TestRun xmlns=`"$ns`"><Results><UnitTestResult testName=`"$Name`" outcome=`"$Outcome`"><Output><StdOut>$escaped</StdOut>$ExtraOutput</Output></UnitTestResult>$ExtraRow</Results>$AfterResults</TestRun>"
}
function Check-Trx([string]$Name,[string]$Xml,[AllowNull()][Nullable[int]]$Exit,[string]$Expected,[string]$ExpectedOutcome='unknown',[bool]$WithReceipt=$false) {
    [IO.File]::WriteAllText($path,$Xml,[Text.UTF8Encoding]::new($false))
    $actual=Read-OwnedEcoQosJournalWitnessOnlyTrx $path $Exit
    if ($null -eq $actual -or $actual.status -cne $Expected -or $actual.trxOutcome -cne $ExpectedOutcome -or
        $actual.passed -ne ($Expected -ceq 'passed') -or ($null -ne $actual.receipt) -ne $WithReceipt -or $actual.nativeExitCode -ne $Exit) {
        throw "Synthetic case $Name disposition differs (status=$($actual.status), outcome=$($actual.trxOutcome))."
    }
    if ($null -ne $actual.receipt -and ($actual.receipt.canPublish -ne 0 -or $actual.receipt.namespaceCrashDurability -ne 0)) { throw 'Authority invented by parser.' }
    $encoded=$actual|ConvertTo-Json -Depth 4 -Compress
    if ($encoded -match 'inert synthetic noise|PRIVATE_TEST_STRING|secret-user-path|EXTERNAL_DTD_TEST|evil.example') { throw 'Raw fixture text escaped safe projection.' }
    $script:cases++;return $actual
}
function Check-Payload([string]$Name,[string]$Payload,[int]$Exit,[string]$Status,[string]$Outcome='Failed',[bool]$WithReceipt=$false) {
    return Check-Trx $Name (Make-Trx (Output-Receipt $Payload) $Outcome) $Exit $Status $Outcome $WithReceipt
}
try {
    $positive=Make-Receipt;$body=Output-Receipt $positive
    $p=Check-Payload 'matched stable current bytes' $positive 0 passed Passed $true
    if ($p.receipt.records -ne 1 -or $p.receipt.lastWrite -ne 1 -or $p.receipt.change -ne 1 -or $p.receipt.comparisonMask -cne '00000000' -or $p.receipt.freshness -cne 'CrossViewMatched') { throw 'Matched receipt facts lost.' }
    foreach($pair in @(@('0','1'),@('1','0'),@('0','0'))) {
        $mask=0; if($pair[0] -ceq '0'){$mask=$mask -bor 0x0800}; if($pair[1] -ceq '0'){$mask=$mask -bor 0x1000}
        $hex=$mask.ToString('x8',[Globalization.CultureInfo]::InvariantCulture)
        $unknown=Make-Receipt @{lastWrite=$pair[0];change=$pair[1];freshness='CrossViewTimestampFreshnessUnknown';comparisonMask=$hex}
        $r=Check-Payload "timestamp freshness unknown $($pair -join '/')" $unknown 0 passed Passed $true
        if ($r.receipt.freshness -cne 'CrossViewTimestampFreshnessUnknown' -or $r.receipt.records -ne 1 -or
            $r.receipt.lastWrite -ne [int]$pair[0] -or $r.receipt.change -ne [int]$pair[1] -or $r.receipt.comparisonMask -cne $hex) { throw 'Stable bytes were mislabeled as matched freshness.' }
    }
    $null=Check-Payload 'nonzero despite claimed positive' $positive 1 outcomeMismatch Passed $true
    $null=Check-Payload 'failed TRX despite claimed positive' $positive 1 outcomeMismatch Failed $true
    $null=Check-Trx 'uncaptured native exit' (Make-Trx $body) $null outcomeMismatch Passed $true
    $null=Check-Trx 'not executed despite claimed positive' (Make-Trx $body 'NotExecuted') 1 outcomeMismatch NotExecuted $true
    $null=Check-Trx 'native not requested' (Make-Trx "    $notRun`r`n") 0 notRun Passed
    $null=Check-Trx 'opt-out with failed exit' (Make-Trx $notRun 'Failed') 1 outcomeMismatch Failed
    $null=Check-Trx 'duplicate opt-out' (Make-Trx "$notRun`n$notRun") 0 invalidNotRunMarker Passed
    $null=Check-Trx 'malformed opt-out case' (Make-Trx ($notRun.ToLowerInvariant())) 0 invalidNotRunMarker Passed
    $null=Check-Trx 'opt-out conflicts with receipt' (Make-Trx ($body+"`n$notRun")) 0 unexpectedNotRunMarker Passed
    $null=Check-Trx 'old coordinator marker cannot join journal proof' (Make-Trx ($body+"`nOPTI_BRAIN_OWNED_CHILD_COORDINATOR_ECOQOS_RESTORE_POSITIVE")) 0 unexpectedOwnedChildMarker Passed
    $denied=Refused-Receipt 'Unavailable' @{gate='denied';diag='Gate.Gate.Check.u.u.u'}
    $r=Check-Payload 'gate denied canonical' $denied 1 gateDenied Failed $true
    if ($null -ne $r.receipt.records -or $null -ne $r.receipt.lastWrite -or $null -ne $r.receipt.change -or $null -ne $r.receipt.comparisonMask -or $r.receipt.gate -cne 'denied') { throw 'Unknown gate values became measured zero.' }
    foreach($bad in @(@{diag='none'},@{cleanup='Cleanup.HandleClosed.Check.u.u.u'},@{refusal='RootUnconfirmed'},@{progress=$stableProgress},@{outcome='passed'},@{records='1'},@{comparisonMask='00000001'})) {
        $base=@{gate='denied';diag='Gate.Gate.Check.u.u.u'};foreach($k in $bad.Keys){$base[$k]=$bad[$k]}
        $null=Check-Payload 'denied canonical shape enforced' (Refused-Receipt 'Unavailable' $base) 1 malformedReceipt
    }
    foreach($refusal in @('Unavailable','RootUnconfirmed','RecordSet','InventoryIncomplete','DirectoryDrift','DirectoryBinding','HeldMetadataUnconfirmed','HeldMetadataDrift','AclUnconfirmed','ExpectedBytesMismatch','PriorSealDrift','ObservationFailed')) {
        $r=Check-Payload "refusal $refusal" (Refused-Receipt $refusal) 1 fixtureFailed Failed $true
        if ($r.receipt.refusal -cne $refusal -or $null -ne $r.receipt.records -or $null -ne $r.receipt.comparisonMask) { throw 'Refusal evidence altered.' }
    }
    foreach($bit in 0..10) {
        $hex=([uint32](1 -shl $bit)).ToString('x8',[Globalization.CultureInfo]::InvariantCulture)
        $r=Check-Payload "DirectoryBinding known non-time bit $bit" (Refused-Receipt 'DirectoryBinding' @{comparisonMask=$hex}) 1 fixtureFailed Failed $true
        if ($r.receipt.comparisonMask -cne $hex -or $r.receipt.freshness -cne 'Unknown') { throw 'Known refusal mask altered.' }
    }
    foreach($hex in @('00001fff','00000801','00001002','00001804')) {
        $r=Check-Payload "DirectoryBinding combined known mask $hex" (Refused-Receipt 'DirectoryBinding' @{comparisonMask=$hex}) 1 fixtureFailed Failed $true
        if ($r.receipt.comparisonMask -cne $hex) { throw 'Combined refusal mask altered.' }
    }
    foreach($hex in @('00000000','00000800','00001000','00001800','00002000','00002001','ffffffff','00001FFF','1fff','PRIVATE_TEST_STRING','secret-user-path')) {
        $null=Check-Payload 'invalid DirectoryBinding mask' (Refused-Receipt 'DirectoryBinding' @{comparisonMask=$hex}) 1 malformedReceipt
    }
    foreach($refusal in @('Unavailable','RootUnconfirmed','RecordSet','HeldMetadataDrift','AclUnconfirmed','ExpectedBytesMismatch')) {
        $null=Check-Payload 'known mismatch cannot label other refusal' (Refused-Receipt $refusal @{comparisonMask='00000001'}) 1 malformedReceipt
    }
    foreach($bad in @(@{comparisonMask='u'},@{comparisonMask='00000001'},@{comparisonMask='00000800'},@{comparisonMask='00001000'},@{comparisonMask='00001800'},
        @{comparisonMask='00002000'},@{comparisonMask='00001FFF'},@{comparisonMask='0'},@{comparisonMask='PRIVATE_TEST_STRING'},
        @{lastWrite='0';freshness='CrossViewTimestampFreshnessUnknown';comparisonMask='00001000'},
        @{lastWrite='0';freshness='CrossViewTimestampFreshnessUnknown';comparisonMask='00000801'},
        @{change='0';freshness='CrossViewTimestampFreshnessUnknown';comparisonMask='00000800'},
        @{lastWrite='0';change='0';freshness='CrossViewTimestampFreshnessUnknown';comparisonMask='00001000'})) {
        $null=Check-Payload 'stable comparison mask inconsistent with flags' (Make-Receipt $bad) 0 malformedReceipt Passed
    }
    $null=Check-Payload 'None cannot be refusal' (Refused-Receipt 'None') 1 malformedReceipt
    $null=Check-Payload 'refusal with matched freshness' (Refused-Receipt 'Unavailable' @{freshness='CrossViewMatched'}) 1 malformedReceipt
    $null=Check-Payload 'refusal with measured comparison' (Refused-Receipt 'Unavailable' @{lastWrite='0'}) 1 malformedReceipt
    $null=Check-Payload 'refusal with measured record' (Refused-Receipt 'Unavailable' @{records='1'}) 1 malformedReceipt
    $null=Check-Payload 'refused but claims pass' (Refused-Receipt 'Unavailable' @{outcome='passed'}) 0 malformedReceipt Passed
    $null=Check-Payload 'refused marked passing TRX and zero exit' (Refused-Receipt 'Unavailable') 0 outcomeMismatch Passed $true
    foreach($bad in @(@{canPublish='1'},@{namespaceCrashDurability='1'},@{records='u'},@{records='2'},@{lastWrite='u'},@{change='u'},
        @{freshness='Unknown'},@{freshness='CrossViewTimestampFreshnessUnknown'},@{lastWrite='0'},@{change='0'},@{refusal='Unavailable'},@{gate='denied'},
        @{outcome='failed'},@{diag='Journal.FileMetadata.Check.u.u.u'},@{cleanup='Cleanup.HandleClosed.Check.u.u.u'},
        @{diag='Journal.FileMetadataWitnessComparison.Value.00000000.u.u'},@{diag='Journal.FileMetadataWitnessComparison.Value.00002000.u.u'},
        @{diag='Journal.PRIVATE_TEST_STRING.Check.u.u.u'},@{refusal='secret-user-path'},@{canPublish='false'},@{namespaceCrashDurability='false'})) {
        $null=Check-Payload 'contradictory stable receipt rejected' (Make-Receipt $bad) 0 malformedReceipt Passed
    }
    # Valid stable bytes before a later cleanup/fault/overflow do not become a positive receipt.
    foreach($bad in @(@{diag='Journal.FileMetadataWitnessComparison.Value.00001000.u.u'},@{cleanup='Cleanup.HandleClosed.Check.u.u.u'})) {
        $bad.outcome='failed';$r=Check-Payload 'stable bytes with fault remains failed' (Make-Receipt $bad) 1 fixtureFailed Failed $true
        if ($r.receipt.status -cne 'StableCurrentBytes') { throw 'Separate current-bytes observation was lost.' }
    }
    $slots=@{0='0';1='0';2='u';3='0';4='0';5='3';6='u';7='1';8='0';9='0';10='0';11='0';12='u';13='1';14='1';15='1';16='1';17='1';18='0';19='1';20='0';21='00000001-00000000-00000000'}
    foreach($i in $slots.Keys) {
        $p=$stableProgress.Split(',');$p[$i]=$slots[$i];$badProgress=$p -join ','
        $null=Check-Payload "journal-only progress slot $i must match" (Make-Receipt @{progress=$badProgress}) 0 malformedReceipt Passed
        $null=Check-Payload "failed progress slot $i preserved" (Make-Receipt @{progress=$badProgress;outcome='failed'}) 1 fixtureFailed Failed $true
    }
    foreach($i in @(0,1,5,7,8,9,10,13,14,15,16)) {
        $p=$stableProgress.Split(',');$p[$i]='over';$over=$p -join ','
        $null=Check-Payload "positive overflow $i denied" (Make-Receipt @{progress=$over}) 0 malformedReceipt Passed
        $null=Check-Payload "failed overflow $i preserved" (Make-Receipt @{progress=$over;outcome='failed'}) 1 fixtureFailed Failed $true
    }
    $null=Check-Payload 'numeric above known cap denied' (Make-Receipt @{progress='1025,4,1,1,1,2,1,2,8,7,1024,1,1,0,0,0,0,u,1,u,u,u';outcome='failed'}) 1 malformedReceipt
    $null=Check-Payload 'extra key rejected' ($positive+';raw:secret-user-path') 0 malformedReceipt Passed
    $null=Check-Payload 'duplicate key rejected' ($positive+';gate:passed') 0 malformedReceipt Passed
    $null=Check-Payload 'case alias key rejected' ($positive.Replace('gate:','Gate:')) 0 malformedReceipt Passed
    $null=Check-Payload 'missing key rejected' ($positive.Replace(';canPublish:0','')) 0 malformedReceipt Passed
    $null=Check-Payload 'reordered keys rejected' ($positive.Replace('gate:passed;outcome:passed','outcome:passed;gate:passed')) 0 malformedReceipt Passed
    $null=Check-Payload 'whitespace in payload rejected' ($positive.Replace('gate:passed','gate: passed')) 0 malformedReceipt Passed
    $null=Check-Trx 'duplicate receipt marker same line' (Make-Trx ($body+"$prefix$positive")) 0 multipleReceipts Passed
    $null=Check-Trx 'case-varied duplicate receipt marker' (Make-Trx ($body+"`n$($prefix.ToLowerInvariant())garbage")) 0 multipleReceipts Passed
    $null=Check-Trx 'wrong-case receipt marker' (Make-Trx "$($prefix.ToLowerInvariant())$positive") 0 malformedReceipt Passed
    $null=Check-Trx 'embedded receipt spoof' (Make-Trx "prefix $prefix$positive") 0 malformedReceipt Passed
    $null=Check-Trx 'receipt in error XML not stdout' (Make-Trx 'PRIVATE_TEST_STRING' 'Failed' $fqn '' "<ErrorInfo><Message>$([Security.SecurityElement]::Escape($body))</Message></ErrorInfo>") 1 missingReceipt Failed
    $null=Check-Trx 'missing receipt' (Make-Trx 'PRIVATE_TEST_STRING' 'Failed') 1 missingReceipt Failed
    $null=Check-Trx 'wrong coordinator FQN' (Make-Trx $body 'Passed' $oldFqn) 0 wrongTest
    $null=Check-Trx 'multiple rows' (Make-Trx $body 'Passed' $fqn '<UnitTestResult testName="Other.Test" outcome="Failed" />') 1 multipleTestResults
    $null=Check-Trx 'no discovery' "<TestRun xmlns=`"$ns`"><Results/></TestRun>" 1 noDiscovery
    $null=Check-Trx 'nested spoof row' "<TestRun xmlns=`"$ns`"><Other><UnitTestResult testName=`"$fqn`" outcome=`"Passed`" /></Other></TestRun>" 0 trxMalformed
    $null=Check-Trx 'wrong namespace' ((Make-Trx $body).Replace($ns,'urn:other')) 0 trxMalformed
    $null=Check-Trx 'unknown raw outcome' (Make-Trx $body 'PRIVATE_TEST_STRING') 0 trxInvalidOutcome
    $null=Check-Trx 'missing stdout' "<TestRun xmlns=`"$ns`"><Results><UnitTestResult testName=`"$fqn`" outcome=`"Failed`"><Output><ErrorInfo><Message>PRIVATE_TEST_STRING</Message></ErrorInfo></Output></UnitTestResult></Results></TestRun>" 1 missingStdOut Failed
    $null=Check-Trx 'multiple stdout' (Make-Trx $body 'Passed' $fqn '' '<StdOut>PRIVATE_TEST_STRING</StdOut>') 0 multipleStdOut Passed
    $null=Check-Trx 'nested markup stdout spoof' ((Make-Trx $body).Replace('<StdOut>','<StdOut><Injected>').Replace('</StdOut>','</Injected></StdOut>')) 0 invalidStdOut Passed
    $null=Check-Trx 'oversized stdout' (Make-Trx ('X'*65537)) 1 invalidStdOut Passed
    $null=Check-Trx 'DTD prohibited' "<!DOCTYPE TestRun [<!ENTITY x 'EXTERNAL_DTD_TEST'>]><TestRun xmlns=`"$ns`"><Results>&x;</Results></TestRun>" 1 trxMalformed
    $null=Check-Trx 'external resolver prohibited' "<!DOCTYPE TestRun SYSTEM 'https://evil.example/EXTERNAL_DTD_TEST'><TestRun xmlns=`"$ns`"><Results/></TestRun>" 1 trxMalformed
    $null=Check-Trx 'malformed XML' '<TestRun' 1 trxMalformed
    $null=Check-Trx 'oversized TRX' ('X'*2097153) 1 trxUnsafeOrOversized
    $null=Check-Trx 'empty TRX' '' 1 trxUnsafeOrOversized
    $missing=Read-OwnedEcoQosJournalWitnessOnlyTrx (Join-Path $root 'missing.trx') 1
    if ($missing.status -cne 'trxMissing' -or $missing.passed) { throw 'Missing TRX disposition differs.' };$script:cases++
    # Exact separate FQN means the older coordinator parser cannot accept this journal-only receipt.
    [IO.File]::WriteAllText($path,(Make-Trx $body),[Text.UTF8Encoding]::new($false))
    $old=Read-OwnedEcoQosProofTrx $path 0
    if ($old.status -cne 'wrongTest' -or $old.passed) { throw 'Journal witness was accepted as coordinator proof.' };$script:cases++
    if (-not $IsWindows) {
        $link=Join-Path $root 'linked.trx';[IO.File]::CreateSymbolicLink($link,$path)|Out-Null
        $linked=Read-OwnedEcoQosJournalWitnessOnlyTrx $link 0
        if ($linked.status -cne 'trxUnsafeOrOversized' -or $linked.passed) { throw 'Linked TRX was accepted.' };$script:cases++
        $nested=Join-Path $root 'ordinary';[IO.Directory]::CreateDirectory((Join-Path $nested 'nested'))|Out-Null
        [IO.File]::WriteAllText((Join-Path $nested 'nested/proof.trx'),(Make-Trx $body),[Text.UTF8Encoding]::new($false))
        $parentLink=Join-Path $root 'parent-link';[IO.Directory]::CreateSymbolicLink($parentLink,$nested)|Out-Null
        $linkedParent=Read-OwnedEcoQosJournalWitnessOnlyTrx (Join-Path $parentLink 'nested/proof.trx') 0
        if ($linkedParent.status -cne 'trxUnsafeOrOversized' -or $linkedParent.passed) { throw 'Linked TRX ancestor was accepted.' };$script:cases++
    }
    Write-Output "PASS: $script:cases synthetic journal-only TRX/receipt cases; no native journal, child, policy or authority."
} finally { Remove-Item -LiteralPath $root -Recurse -Force }
