# Pure synthetic receipt tests; no Windows/native child, process policy, network, CI or user data.
$ErrorActionPreference='Stop'; Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'windows-owned-ecoqos-proof-receipt.ps1')
$root=Join-Path ([IO.Path]::GetTempPath()) ('opti-ecoqos-receipt-'+[guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($root)|Out-Null
$path=Join-Path $root 'proof.trx'
$fqn='Opti.Tests.BrainOwnedTrialLifecycleTests.ActualHostedWindowsOwnedChildCoordinatorRoundTrip'
$prefix='OPTI_BRAIN_OWNED_CHILD_COORDINATOR_RECEIPT_V1='
$marker='OPTI_BRAIN_OWNED_CHILD_COORDINATOR_ECOQOS_RESTORE_POSITIVE'
$ns='http://microsoft.com/schemas/VisualStudio/TeamTest/2010'
$defaultProgress='0,0,u,u,u,u,u,0,0,0,0,u,u,0,0,0,0,u,u,u,u,u'
$script:passedCases=0
function Make-Receipt([string]$Gate='passed',[string]$Outcome='passed',[hashtable]$Override=@{}) {
    $v=[ordered]@{schema='opti.ecoqos.owned-child.coordinator.v1';gate=$Gate;outcome=$Outcome;lastEntered='close-fixture-handles';
        firstFailure='none';firstCheck='none';shutdown='confirmed';retire='confirmed';cleanup='confirmed';
        applyAttempts=1;restoreAttempts=1;policyReadbacks=8;journalFiles=4;journalReadbacks=4;
        journaldiag='none';journalcleanup='none';journalprogress='1,3,1,1,1,2,1,5,8,5,1024,1,1,0,0,0,0,u,1,u,u,u';
        childdiag='none';childcleanup='none';childprogress='0,0,u,u,u,u,u,0,0,0,0,u,u,8,1,1,1,1,1,1,1,00000001-00000000-00000000'}
    if ($Gate -cne 'passed') {
        $v.lastEntered='gate';$v.shutdown='notReached';$v.retire='notReached';$v.cleanup='notReached'
        foreach($key in @('applyAttempts','restoreAttempts','policyReadbacks','journalFiles','journalReadbacks')){$v[$key]=$null}
        $v.journalprogress=$defaultProgress;$v.childprogress=$defaultProgress
        if ($Gate -ceq 'denied') {$v.firstFailure='gate';$v.firstCheck='authorize'}
    }
    foreach($key in $Override.Keys){$v[$key]=$Override[$key]}
    return ($v | ConvertTo-Json -Compress -Depth 3)
}
function Make-Output([string]$Json,[bool]$Positive=$true) {
    return "test-only noise`r`n    $prefix$Json`r`n"+$(if($Positive){"    $marker`r`n"}else{''})
}
function Escape-Xml([string]$Text) { return [Security.SecurityElement]::Escape($Text) }
function Make-Trx([string]$StdOut,[string]$Outcome='Passed',[string]$Name=$fqn,[string]$ExtraRow='',
    [string]$ExtraOutput='', [string]$AfterResults='') {
    $escaped=Escape-Xml $StdOut
    return "<?xml version=`"1.0`" encoding=`"utf-8`"?><TestRun xmlns=`"$ns`"><Results><UnitTestResult testName=`"$Name`" outcome=`"$Outcome`"><Output><StdOut>$escaped</StdOut>$ExtraOutput</Output></UnitTestResult>$ExtraRow</Results>$AfterResults</TestRun>"
}
function Check-Trx([string]$Name,[string]$Xml,[AllowNull()][Nullable[int]]$Exit,[string]$Expected,[string]$ExpectedOutcome='unknown',
    [bool]$WithReceipt=$false) {
    [IO.File]::WriteAllText($path,$Xml,[Text.UTF8Encoding]::new($false))
    $actual=Read-OwnedEcoQosProofTrx $path $Exit
    if ($null -eq $actual -or $actual.status -cne $Expected -or $actual.trxOutcome -cne $ExpectedOutcome -or
        $actual.passed -ne ($Expected -ceq 'passed') -or ($null -ne $actual.receipt) -ne $WithReceipt -or $actual.nativeExitCode -ne $Exit) {
        throw "Synthetic case $Name disposition differs (status=$($actual.status), outcome=$($actual.trxOutcome))."
    }
    $encoded=$actual|ConvertTo-Json -Depth 4 -Compress
    if ($encoded -match 'test-only noise|PRIVATE_TEST_STRING|secret-user-path|EXTERNAL_DTD_TEST|evil.example') { throw 'Raw fixture text escaped safe projection.' }
    $script:passedCases++
    return $actual
}
try {
    $positive=Make-Receipt
    $body=Make-Output $positive
    $pass=Check-Trx 'positive exact row' (Make-Trx $body) 0 passed Passed $true
    if ($pass.receipt.firstFailure -cne 'none' -or $pass.receipt.cleanup -cne 'confirmed') { throw 'Positive receipt fields differ.' }
    $null=Check-Trx 'positive receipt nonzero' (Make-Trx $body) 1 outcomeMismatch Passed $true
    $null=Check-Trx 'positive receipt missing exit' (Make-Trx $body) $null outcomeMismatch Passed $true
    $null=Check-Trx 'positive receipt failed TRX' (Make-Trx $body 'Failed') 1 outcomeMismatch Failed $true
    $null=Check-Trx 'positive receipt failed TRX zero' (Make-Trx $body 'Failed') 0 outcomeMismatch Failed $true
    $null=Check-Trx 'missing positive marker' (Make-Trx (Make-Output $positive $false)) 0 positiveMarkerMissingOrInvalid Passed $true
    $null=Check-Trx 'duplicate positive marker' (Make-Trx ($body+"`n$marker")) 0 positiveMarkerMissingOrInvalid Passed $true
    $null=Check-Trx 'malformed positive marker' (Make-Trx ((Make-Output $positive $false)+"prefix $marker")) 0 positiveMarkerMissingOrInvalid Passed $true
    $null=Check-Trx 'positive marker only other row field' (Make-Trx (Make-Output $positive $false) 'Passed' $fqn '' "<ErrorInfo><Message>$marker</Message></ErrorInfo>") 0 positiveMarkerMissingOrInvalid Passed $true
    $null=Check-Trx 'no discovery' "<TestRun xmlns=`"$ns`"><Results/></TestRun>" 1 noDiscovery
    $null=Check-Trx 'wrong test' (Make-Trx $body 'Passed' 'Other.Test') 0 wrongTest
    $extra='<UnitTestResult testName="Other.Test" outcome="Failed" />'
    $null=Check-Trx 'multiple rows' (Make-Trx $body 'Passed' $fqn $extra) 1 multipleTestResults
    $null=Check-Trx 'nested spoof row' "<TestRun xmlns=`"$ns`"><Other><UnitTestResult testName=`"$fqn`" outcome=`"Passed`" /></Other></TestRun>" 0 trxMalformed
    $null=Check-Trx 'wrong namespace' ((Make-Trx $body).Replace($ns,'urn:other')) 0 trxMalformed
    $null=Check-Trx 'unknown outcome' (Make-Trx $body 'PRIVATE_TEST_STRING') 0 trxInvalidOutcome
    $null=Check-Trx 'missing stdout' "<TestRun xmlns=`"$ns`"><Results><UnitTestResult testName=`"$fqn`" outcome=`"Failed`"><Output><ErrorInfo><Message>PRIVATE_TEST_STRING</Message></ErrorInfo></Output></UnitTestResult></Results></TestRun>" 1 missingStdOut Failed
    $null=Check-Trx 'multiple stdout' (Make-Trx $body 'Passed' $fqn '' '<StdOut>PRIVATE_TEST_STRING</StdOut>') 0 multipleStdOut Passed
    $null=Check-Trx 'nested stdout spoof' ((Make-Trx $body).Replace('<StdOut>','<StdOut><Injected>').Replace('</StdOut>','</Injected></StdOut>')) 0 invalidStdOut Passed
    $null=Check-Trx 'oversized stdout' (Make-Trx ('X'*65537)) 1 invalidStdOut Passed
    $null=Check-Trx 'missing structured receipt' (Make-Trx 'OPTI_BRAIN_OWNED_CHILD_COORDINATOR_FAILED_PHASE=review' 'Failed') 1 missingReceipt Failed
    $null=Check-Trx 'receipt outside exact stdout' (Make-Trx 'PRIVATE_TEST_STRING' 'Failed' $fqn '' "<ErrorInfo><Message>$(Escape-Xml $body)</Message></ErrorInfo>") 1 missingReceipt Failed
    $null=Check-Trx 'duplicate even malformed' (Make-Trx ($body+"`n${prefix}garbage") 'Failed') 1 multipleReceipts Failed
    $null=Check-Trx 'duplicate case variation' (Make-Trx ($body+"`n$($prefix.ToLowerInvariant())garbage")) 0 multipleReceipts Passed
    $null=Check-Trx 'embedded receipt spoof' (Make-Trx ("prefix $prefix$positive")) 0 malformedReceipt Passed
    $null=Check-Trx 'wrong case receipt' (Make-Trx ("$($prefix.ToLowerInvariant())$positive")) 0 malformedReceipt Passed
    $null=Check-Trx 'broken JSON' (Make-Trx ("${prefix}{garbage}")) 0 malformedReceipt Passed
    $null=Check-Trx 'extra JSON field' (Make-Trx (Make-Output (Make-Receipt -Override @{raw='secret-user-path'}))) 0 malformedReceipt Passed
    $null=Check-Trx 'duplicate JSON key' (Make-Trx (Make-Output ($positive.TrimEnd('}')+',"gate":"passed"}'))) 0 malformedReceipt Passed
    $null=Check-Trx 'case-alias JSON key' (Make-Trx (Make-Output ($positive.TrimEnd('}')+',"Gate":"passed"}'))) 0 malformedReceipt Passed
    $null=Check-Trx 'wrong JSON count type' (Make-Trx (Make-Output (Make-Receipt -Override @{applyAttempts='1'}))) 0 malformedReceipt Passed
    $null=Check-Trx 'negative count' (Make-Trx (Make-Output (Make-Receipt -Override @{journalFiles=-1}))) 0 malformedReceipt Passed
    $null=Check-Trx 'out-of-bounds count' (Make-Trx (Make-Output (Make-Receipt -Override @{policyReadbacks=257}))) 0 malformedReceipt Passed
    $null=Check-Trx 'noncanonical number' (Make-Trx (Make-Output ($positive.Replace('"policyReadbacks":8','"policyReadbacks":8e0')))) 0 malformedReceipt Passed
    $null=Check-Trx 'positive cleanup unknown' (Make-Trx (Make-Output (Make-Receipt -Override @{retire='notReached'}))) 0 malformedReceipt Passed
    $null=Check-Trx 'positive explicit adapter failure' (Make-Trx (Make-Output (Make-Receipt -Override @{childdiag='Child.PowerRead.Win32.00000005.u.u'}))) 0 malformedReceipt Passed
    $denied=Make-Receipt 'denied' 'failed'
    $gate=Check-Trx 'gate denied' (Make-Trx (Make-Output $denied $false) 'Failed') 1 gateDenied Failed $true
    if ($gate.receipt.gate -cne 'denied' -or $gate.receipt.firstFailure -cne 'gate' -or $null -ne $gate.receipt.applyAttempts) { throw 'Gate receipt invented measurements.' }
    $null=Check-Trx 'denied with fake count' (Make-Trx (Make-Output (Make-Receipt 'denied' 'failed' @{applyAttempts=0}) $false) 'Failed') 1 malformedReceipt Failed
    $notRun=Make-Receipt 'notRequested' 'notRun'
    $null=Check-Trx 'not requested' (Make-Trx (Make-Output $notRun $false)) 0 notRun Passed $true
    $null=Check-Trx 'not requested positive spoof' (Make-Trx (Make-Output $notRun)) 0 unexpectedPositiveMarker Passed $true
    $failure=Make-Receipt -Outcome 'failed' -Override @{lastEntered='close-fixture-handles';firstFailure='journal-preflight';firstCheck='journal-custody';
        shutdown='notReached';retire='notReached';cleanup='failed';applyAttempts=$null;restoreAttempts=$null;policyReadbacks=$null;journalFiles=$null;journalReadbacks=$null;
        journaldiag='Acl.AclOwner.Win32.00000005.u.u';journalcleanup='Cleanup.HandleClosed.Check.u.u.u';childprogress=$defaultProgress}
    $failed=Check-Trx 'sticky primary separate cleanup' (Make-Trx (Make-Output $failure $false) 'Failed') 1 fixtureFailed Failed $true
    if ($failed.receipt.firstFailure -cne 'journal-preflight' -or $failed.receipt.firstCheck -cne 'journal-custody' -or $failed.receipt.cleanup -cne 'failed' -or
        $failed.receipt.journaldiag -cne 'Acl.AclOwner.Win32.00000005.u.u' -or $failed.receipt.journalcleanup -cne 'Cleanup.HandleClosed.Check.u.u.u') { throw 'Independent diagnostic fields lost.' }
    $null=Check-Trx 'failed receipt reported successful' (Make-Trx (Make-Output $failure $false)) 0 outcomeMismatch Passed $true
    $null=Check-Trx 'failed receipt with positive marker' (Make-Trx (Make-Output $failure) 'Failed') 1 unexpectedPositiveMarker Failed $true
    $null=Check-Trx 'invalid phase/check pair' (Make-Trx (Make-Output ($failure.Replace('"firstCheck":"journal-custody"','"firstCheck":"original-policy"')) $false) 'Failed') 1 malformedReceipt Failed
    $null=Check-Trx 'valid NtStatus success IO detail' (Make-Trx (Make-Output ($failure.Replace('Acl.AclOwner.Win32.00000005.u.u','Journal.RelativeCreateInformation.NtStatus.00000000.00000000.65536')) $false) 'Failed') 1 fixtureFailed Failed $true
    $null=Check-Trx 'invalid NtStatus failed IO detail' (Make-Trx (Make-Output ($failure.Replace('Acl.AclOwner.Win32.00000005.u.u','Journal.RelativeCreateInformation.NtStatus.c0000001.00000000.1')) $false) 'Failed') 1 malformedReceipt Failed
    $null=Check-Trx 'invalid managed code' (Make-Trx (Make-Output ($failure.Replace('Acl.AclOwner.Win32.00000005.u.u','Acl.AclOwner.Managed.00000005.u.u')) $false) 'Failed') 1 malformedReceipt Failed
    $null=Check-Trx 'invalid unknown check' (Make-Trx (Make-Output ($failure.Replace('Acl.AclOwner.Win32.00000005.u.u','Acl.PRIVATE_TEST_STRING.Win32.00000005.u.u')) $false) 'Failed') 1 malformedReceipt Failed
    # The preceding native receipt only identified the old aggregate metadata predicate.
    # These are inert exact-format masks, not a reconstruction of any actual failed field.
    $oldMetadata='Journal.FileMetadata.Check.u.u.u'
    $oldReport=Check-Trx 'legacy aggregate metadata check preserved' (Make-Trx (Make-Output ($failure.Replace('Acl.AclOwner.Win32.00000005.u.u',$oldMetadata)) $false) 'Failed') 1 fixtureFailed Failed $true
    if ($oldReport.receipt.journaldiag -cne $oldMetadata) { throw 'Legacy aggregate metadata check was changed.' }
    foreach($bit in 0..12) {
        $hex=([uint32](1 -shl $bit)).ToString('x8',[Globalization.CultureInfo]::InvariantCulture)
        $token="Journal.FileMetadataWitnessComparison.Value.$hex.u.u"
        $report=Check-Trx "known witness mask bit $bit preserved" (Make-Trx (Make-Output ($failure.Replace('Acl.AclOwner.Win32.00000005.u.u',$token)) $false) 'Failed') 1 fixtureFailed Failed $true
        if ($report.receipt.journaldiag -cne $token) { throw 'Known fixed predicate mask was lost.' }
    }
    foreach($hex in @('00001fff','00001001','00000142')) {
        $token="Journal.FileMetadataWitnessComparison.Value.$hex.u.u"
        $report=Check-Trx "known combined witness mask $hex preserved" (Make-Trx (Make-Output ($failure.Replace('Acl.AclOwner.Win32.00000005.u.u',$token)) $false) 'Failed') 1 fixtureFailed Failed $true
        if ($report.receipt.journaldiag -cne $token) { throw 'Known combined predicate mask was lost.' }
    }
    $invalidMasks=@(
        'Journal.FileMetadataWitnessComparison.Value.00000000.u.u',
        'Journal.FileMetadataWitnessComparison.Value.00002000.u.u',
        'Journal.FileMetadataWitnessComparison.Value.00002001.u.u',
        'Journal.FileMetadataWitnessComparison.Value.ffffffff.u.u',
        'Journal.FileMetadataWitnessComparison.Value.00001FFF.u.u',
        'Journal.FileMetadataWitnessComparison.Value.1fff.u.u',
        'Journal.FileMetadataWitnessComparison.Value.u.u.u',
        'Journal.FileMetadataWitnessComparison.Value.00000001.00000000.u',
        'Journal.FileMetadataWitnessComparison.Value.00000001.u.1',
        'Journal.FileMetadataWitnessComparison.Value.00000001.u.over',
        'Journal.FileMetadataWitnessComparison.Check.u.u.u',
        'Journal.FileMetadataWitnessComparison.Managed.u.u.u',
        'Journal.FileMetadataWitnessComparison.Win32.00000001.u.u',
        'Journal.FileMetadataWitnessComparison.NtStatus.00000000.00000000.1',
        'Journal.FileMetadataWitnessComparison.Wait.00000001.u.u',
        'Child.FileMetadataWitnessComparison.Value.00000001.u.u',
        'Acl.FileMetadataWitnessComparison.Value.00000001.u.u',
        'Journal.fileMetadataWitnessComparison.Value.00000001.u.u',
        'Journal.FileMetadataWitnessComparison.Value.PRIVATE_TEST_STRING.u.u',
        'Journal.FileMetadataWitnessComparison.Value.00000001.u.u.secret-user-path'
    )
    $case=0
    foreach($token in $invalidMasks) {
        $null=Check-Trx "invalid witness mask shape $case" (Make-Trx (Make-Output ($failure.Replace('Acl.AclOwner.Win32.00000005.u.u',$token)) $false) 'Failed') 1 malformedReceipt Failed
        $case++
    }
    foreach($field in @('journaldiag','journalcleanup','childdiag','childcleanup')) {
        $override=@{}; $override[$field]='Journal.FileMetadataWitnessComparison.Value.00000001.u.u'
        $null=Check-Trx "positive with witness failure $field denied" (Make-Trx (Make-Output (Make-Receipt -Override $override))) 0 malformedReceipt Passed
    }
    $overProgress='0,0,u,u,u,u,u,0,0,0,0,u,u,8,over,1,1,1,1,1,1,00000001-00000000-00000000'
    $overflow=Make-Receipt -Outcome 'failed' -Override @{firstFailure='apply-comparison-restore';firstCheck='result';childprogress=$overProgress}
    $reportedOver=Check-Trx 'failed explicit over counter preserved' (Make-Trx (Make-Output $overflow $false) 'Failed') 1 fixtureFailed Failed $true
    if ($reportedOver.receipt.childprogress -cne $overProgress) { throw 'Overflow evidence lost.' }
    $null=Check-Trx 'positive explicit over counter denied' (Make-Trx (Make-Output (Make-Receipt -Override @{childprogress=$overProgress}))) 0 malformedReceipt Passed
    $null=Check-Trx 'positive ACL over denied' (Make-Trx (Make-Output (Make-Receipt -Override @{journalprogress='1,3,1,1,1,over,1,5,8,5,1024,1,1,0,0,0,0,u,1,u,u,u'}))) 0 malformedReceipt Passed
    $null=Check-Trx 'invalid progress cap' (Make-Trx (Make-Output (Make-Receipt -Override @{journalprogress='1025,0,u,u,u,u,u,0,0,0,0,u,u,0,0,0,0,u,u,u,u,u'}))) 0 malformedReceipt Passed
    $null=Check-Trx 'invalid progress shape' (Make-Trx (Make-Output (Make-Receipt -Override @{childprogress=$defaultProgress+',u'}))) 0 malformedReceipt Passed
    $null=Check-Trx 'malformed power progress' (Make-Trx (Make-Output (Make-Receipt -Override @{childprogress=$defaultProgress.Substring(0,$defaultProgress.Length-1)+'01234567-secret-user-path-00000000'}))) 0 malformedReceipt Passed
    $null=Check-Trx 'invalid IO information > bound' (Make-Trx (Make-Output ($failure.Replace('Acl.AclOwner.Win32.00000005.u.u','Journal.RelativeCreateInformation.NtStatus.00000000.00000000.65537')) $false) 'Failed') 1 malformedReceipt Failed
    $null=Check-Trx 'invalid DTD prohibited' "<!DOCTYPE TestRun [<!ENTITY x 'EXTERNAL_DTD_TEST'>]><TestRun xmlns=`"$ns`"><Results>&x;</Results></TestRun>" 1 trxMalformed
    $null=Check-Trx 'external resolver prohibited' "<!DOCTYPE TestRun SYSTEM 'https://evil.example/EXTERNAL_DTD_TEST'><TestRun xmlns=`"$ns`"><Results/></TestRun>" 1 trxMalformed
    $null=Check-Trx 'bad XML' '<TestRun' 1 trxMalformed
    $null=Check-Trx 'oversized TRX' ('X'*2097153) 1 trxUnsafeOrOversized
    $null=Check-Trx 'empty TRX' '' 1 trxUnsafeOrOversized
    $missing=Read-OwnedEcoQosProofTrx (Join-Path $root 'missing.trx') 1
    if ($missing.status -cne 'trxMissing' -or $missing.passed) { throw 'Missing TRX disposition differs.' };$script:passedCases++
    # Use only an own temporary link if this host supports creating it. Never traverse the target.
    if (-not $IsWindows) {
        [IO.File]::WriteAllText($path,(Make-Trx $body),[Text.UTF8Encoding]::new($false))
        $link=Join-Path $root 'linked.trx';[IO.File]::CreateSymbolicLink($link,$path)|Out-Null
        $linked=Read-OwnedEcoQosProofTrx $link 0
        if ($linked.status -cne 'trxUnsafeOrOversized' -or $linked.passed) { throw 'Linked TRX was accepted.' };$script:passedCases++
        $nested=Join-Path $root 'ordinary';[IO.Directory]::CreateDirectory((Join-Path $nested 'nested'))|Out-Null
        [IO.File]::WriteAllText((Join-Path $nested 'nested/proof.trx'),(Make-Trx $body),[Text.UTF8Encoding]::new($false))
        $parentLink=Join-Path $root 'parent-link';[IO.Directory]::CreateSymbolicLink($parentLink,$nested)|Out-Null
        $linkedParent=Read-OwnedEcoQosProofTrx (Join-Path $parentLink 'nested/proof.trx') 0
        if ($linkedParent.status -cne 'trxUnsafeOrOversized' -or $linkedParent.passed) { throw 'Linked TRX ancestor was accepted.' };$script:passedCases++

    }
    Write-Output "PASS: $script:passedCases synthetic exact TRX/receipt cases; no native child or policy operation."
} finally { Remove-Item -LiteralPath $root -Recurse -Force }
