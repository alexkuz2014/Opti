# Pure synthetic stable child receipt tests; no Windows/native child, process policy, network, CI or user data.
$ErrorActionPreference='Stop'; Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'windows-stable-owned-ecoqos-proof-receipt.ps1')
$root=Join-Path ([IO.Path]::GetTempPath()) ('opti-stable-ecoqos-receipt-'+[guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($root)|Out-Null
$path=Join-Path $root 'proof.trx'
$fqn='Opti.Tests.BrainOwnedTrialLifecycleTests.ActualHostedWindowsStableOwnedChildCoordinatorRoundTrip'
$prefix='OPTI_BRAIN_STABLE_OWNED_CHILD_COORDINATOR_RECEIPT_V1='
$heldPrefix='OPTI_BRAIN_STABLE_OWNED_CHILD_COORDINATOR_HELD_WITNESS_V1='
$marker='OPTI_BRAIN_STABLE_OWNED_CHILD_COORDINATOR_ECOQOS_RESTORE_POSITIVE'
$notRunMarker='OPTI_BRAIN_STABLE_OWNED_CHILD_COORDINATOR_NOT_RUN'
$ns='http://microsoft.com/schemas/VisualStudio/TeamTest/2010'
$defaultProgress='0,0,u,u,u,u,u,0,0,0,0,u,u,0,0,0,0,u,u,u,u,u'
$script:passedCases=0
function Make-Receipt([string]$Gate='passed',[string]$Outcome='passed',[hashtable]$Override=@{}) {
    $v=[ordered]@{schema='opti.ecoqos.owned-child.coordinator.v1';gate=$Gate;outcome=$Outcome;lastEntered='close-fixture-handles';
        firstFailure='none';firstCheck='none';shutdown='confirmed';retire='confirmed';cleanup='confirmed';
        applyAttempts=1;restoreAttempts=1;policyReadbacks=8;journalFiles=4;journalReadbacks=4;
        journaldiag='none';journalcleanup='none';journalprogress='1,3,1,1,1,2,1,5,8,5,1024,1,1,0,0,0,0,u,1,u,u,u';
        childdiag='none';childcleanup='none';childprogress='1,0,u,u,u,u,u,0,0,0,0,u,u,8,1,1,1,1,1,1,1,00000001-00000000-00000000'}
    if ($Gate -cne 'passed') {
        $v.lastEntered='gate';$v.shutdown='notReached';$v.retire='notReached';$v.cleanup='notReached'
        foreach($key in @('applyAttempts','restoreAttempts','policyReadbacks','journalFiles','journalReadbacks')){$v[$key]=$null}
        $v.journalprogress=$defaultProgress;$v.childprogress=$defaultProgress
        if ($Gate -ceq 'denied') {$v.firstFailure='gate';$v.firstCheck='authorize'}
    }
    foreach($key in $Override.Keys){$v[$key]=$Override[$key]}
    return ($v | ConvertTo-Json -Compress -Depth 3)
}
function Make-Held([AllowNull()][object]$Checks=8,[AllowNull()][object]$Mask=0,[hashtable]$Override=@{}) {
    $v=[ordered]@{checks=$Checks;mask=$Mask;syntheticHeldLifetimeOnly=$true;canPublishDurable=$false;namespaceCrashDurability=$false}
    foreach($key in $Override.Keys){$v[$key]=$Override[$key]}
    return ($v | ConvertTo-Json -Compress -Depth 3)
}
function Make-Output([AllowNull()][object]$Json,[AllowNull()][object]$Held,[bool]$Positive=$true,[bool]$NotRun=$false) {
    return "test-only noise`r`n"+$(if($null -ne $Json){"    $prefix$Json`r`n"}else{''})+
        $(if($null -ne $Held){"    $heldPrefix$Held`r`n"}else{''})+
        $(if($Positive){"    $marker`r`n"}else{''})+$(if($NotRun){"    $notRunMarker`r`n"}else{''})
}
function Escape-Xml([string]$Text) { return [Security.SecurityElement]::Escape($Text) }
function Make-Trx([string]$StdOut,[string]$Outcome='Passed',[string]$Name=$fqn,[string]$ExtraRow='',
    [string]$ExtraOutput='', [string]$AfterResults='') {
    $escaped=Escape-Xml $StdOut
    return "<?xml version=`"1.0`" encoding=`"utf-8`"?><TestRun xmlns=`"$ns`"><Results><UnitTestResult testName=`"$Name`" outcome=`"$Outcome`"><Output><StdOut>$escaped</StdOut>$ExtraOutput</Output></UnitTestResult>$ExtraRow</Results>$AfterResults</TestRun>"
}
function Check-Trx([string]$Name,[string]$Xml,[AllowNull()][Nullable[int]]$Exit,[string]$Expected,
    [string]$ExpectedOutcome='unknown',[bool]$WithReceipt=$false,[bool]$WithHeld=$false) {
    [IO.File]::WriteAllText($path,$Xml,[Text.UTF8Encoding]::new($false))
    $actual=Read-StableOwnedEcoQosProofTrx $path $Exit
    if ($null -eq $actual -or $actual.status -cne $Expected -or $actual.trxOutcome -cne $ExpectedOutcome -or
        $actual.passed -ne ($Expected -ceq 'passed') -or ($null -ne $actual.receipt) -ne $WithReceipt -or
        ($null -ne $actual.heldWitness) -ne $WithHeld -or $actual.nativeExitCode -ne $Exit) {
        throw "Synthetic case $Name disposition differs (status=$($actual.status), outcome=$($actual.trxOutcome))."
    }
    $encoded=$actual|ConvertTo-Json -Depth 5 -Compress
    if ($encoded -match 'test-only noise|PRIVATE_TEST_STRING|secret-user-path|EXTERNAL_DTD_TEST|evil.example') { throw 'Raw fixture text escaped safe projection.' }
    $script:passedCases++
    return $actual
}
try {
    $good=Make-Receipt; $held=Make-Held; $emptyHeld=Make-Held $null $null
    $body=Make-Output $good $held
    $pass=Check-Trx 'positive exact both receipts' (Make-Trx $body) 0 passed Passed $true $true
    if ($pass.heldWitness.checks -ne 8 -or $pass.heldWitness.mask -ne 0 -or -not $pass.heldWitness.syntheticHeldLifetimeOnly -or
        $pass.heldWitness.canPublishDurable -or $pass.heldWitness.namespaceCrashDurability) { throw 'Positive witness fields differ.' }
    $pass=Check-Trx 'positive witnessed ChangeTime-only mask' (Make-Trx (Make-Output $good (Make-Held 9 4096))) 0 passed Passed $true $true
    if ($pass.heldWitness.mask -ne 4096) { throw 'ChangeTime-only mask lost.' }
    $null=Check-Trx 'positive max checks' (Make-Trx (Make-Output $good (Make-Held 4096 4096))) 0 passed Passed $true $true
    foreach($exit in @(1,$null)) { $null=Check-Trx 'positive nonzero/missing exit' (Make-Trx $body) $exit outcomeMismatch Passed $true $true }
    $null=Check-Trx 'positive failed TRX' (Make-Trx $body 'Failed') 1 outcomeMismatch Failed $true $true
    $null=Check-Trx 'positive missing positive marker' (Make-Trx (Make-Output $good $held $false)) 0 positiveMarkerMissingOrInvalid Passed $true $true
    $null=Check-Trx 'duplicate positive marker' (Make-Trx ($body+"`n$marker")) 0 positiveMarkerMissingOrInvalid Passed $true $true
    $null=Check-Trx 'duplicate wrong-case positive marker' (Make-Trx ($body+"`n$($marker.ToLowerInvariant())")) 0 positiveMarkerMissingOrInvalid Passed $true $true
    $null=Check-Trx 'malformed positive marker' (Make-Trx ((Make-Output $good $held $false)+"prefix $marker")) 0 positiveMarkerMissingOrInvalid Passed $true $true
    $null=Check-Trx 'missing child receipt' (Make-Trx ($body.Replace("$prefix$good",''))) 0 missingReceipt Passed
    $null=Check-Trx 'duplicate malformed child receipt' (Make-Trx ($body+"`n${prefix}garbage")) 0 multipleReceipts Passed
    $null=Check-Trx 'duplicate case child receipt' (Make-Trx ($body+"`n$($prefix.ToLowerInvariant())garbage")) 0 multipleReceipts Passed
    $null=Check-Trx 'embedded child receipt' (Make-Trx ($body.Replace($prefix,('prefix '+$prefix)))) 0 malformedReceipt Passed
    $null=Check-Trx 'wrong case child receipt' (Make-Trx ($body.Replace($prefix,$prefix.ToLowerInvariant()))) 0 malformedReceipt Passed
    $null=Check-Trx 'unknown child field' (Make-Trx (Make-Output (Make-Receipt -Override @{raw='secret-user-path'}) $held)) 0 malformedReceipt Passed
    $null=Check-Trx 'missing held witness' (Make-Trx ($body.Replace("$heldPrefix$held",''))) 0 missingHeldWitness Passed $true
    $null=Check-Trx 'duplicate held witness' (Make-Trx ($body+"`n$heldPrefix$held")) 0 multipleHeldWitnesses Passed $true
    $null=Check-Trx 'duplicate malformed held witness' (Make-Trx ($body+"`n$($heldPrefix.ToLowerInvariant())garbage")) 0 multipleHeldWitnesses Passed $true
    $null=Check-Trx 'embedded held witness' (Make-Trx ($body.Replace($heldPrefix,('prefix '+$heldPrefix)))) 0 malformedHeldWitness Passed $true
    $null=Check-Trx 'wrong-case held witness' (Make-Trx ($body.Replace($heldPrefix,$heldPrefix.ToLowerInvariant()))) 0 malformedHeldWitness Passed $true
    $null=Check-Trx 'extra held field' (Make-Trx (Make-Output $good (Make-Held -Override @{raw='secret-user-path'}))) 0 malformedHeldWitness Passed $true
    $null=Check-Trx 'duplicate held field' (Make-Trx (Make-Output $good ($held.TrimEnd('}')+',"mask":0}'))) 0 malformedHeldWitness Passed $true
    $null=Check-Trx 'case-alias held field' (Make-Trx (Make-Output $good ($held.TrimEnd('}')+',"Mask":0}'))) 0 malformedHeldWitness Passed $true
    $null=Check-Trx 'missing held field' (Make-Trx (Make-Output $good ($held.Replace(',"mask":0','')))) 0 malformedHeldWitness Passed $true
    foreach($bad in @(
        (Make-Held '8' 0),(Make-Held -1 0),(Make-Held 4097 0),(Make-Held 8 '0'),(Make-Held 8 2048),(Make-Held 8 6144),(Make-Held 8 1),
        (Make-Held 8 -1),(Make-Held 8 $null),(Make-Held $null 0),(Make-Held 0 0),($held.Replace('"checks":8','"checks":8.0')),
        ($held.Replace('"mask":0','"mask":0e0')),($held.Replace('"mask":0','"mask":false')),($held.Replace('"checks":8','"checks":"over"')),
        (Make-Held -Override @{syntheticHeldLifetimeOnly=$false}),(Make-Held -Override @{canPublishDurable=$true}),
        (Make-Held -Override @{namespaceCrashDurability=$true}),(Make-Held -Override @{syntheticHeldLifetimeOnly='true'}),
        (Make-Held -Override @{canPublishDurable=0}),(Make-Held -Override @{namespaceCrashDurability=$null}),
        '{bad}',($held.TrimEnd('}')+',}'),($held.Replace('"mask":0','"mask":/*x*/0')))) {
        $null=Check-Trx 'invalid witness vocabulary or shape' (Make-Trx (Make-Output $good $bad)) 0 malformedHeldWitness Passed $true
    }
    foreach($bad in @((Make-Held 7 0),(Make-Held 1 4096),(Make-Held 0 $null),$emptyHeld)) {
        $null=Check-Trx 'valid shape but impossible positive counts' (Make-Trx (Make-Output $good $bad)) 0 heldWitnessMismatch Passed $true $true
    }
    # Every journal and child field must corroborate its source-specific role.
    $canonical=$good|ConvertFrom-Json
    foreach($which in @('journalprogress','childprogress')) {
        $parts=$canonical.$which.Split(',')
        for($index=0;$index -lt 22;$index++) {
            $mutated=$parts.Clone()
            $mutated[$index]=switch ($parts[$index]) {
                '0' {'1'} 'u' {if($index -eq 21){'00000001-00000000-00000000'}else{'0'}}
                '00000001-00000000-00000000' {'00000001-00000004-00000004'}
                default {'0'}
            }
            $override=@{};$override[$which]=($mutated -join ',')
            $null=Check-Trx "positive contradictory ${which} field $index" (Make-Trx (Make-Output (Make-Receipt -Override $override) $held)) 0 positiveProgressMismatch Passed $true $true
        }
    }
    $null=Check-Trx 'positive native reads below logical reads but nonzero' (Make-Trx (Make-Output (Make-Receipt -Override @{policyReadbacks=9}) $held)) 0 positiveProgressMismatch Passed $true $true
    $null=Check-Trx 'positive extra actual native reads' (Make-Trx (Make-Output (Make-Receipt -Override @{policyReadbacks=5}) $held)) 0 passed Passed $true $true
    $null=Check-Trx 'positive cleanup failure' (Make-Trx (Make-Output (Make-Receipt -Override @{cleanup='failed'}) $held)) 0 malformedReceipt Passed
    $null=Check-Trx 'positive failed restore' (Make-Trx (Make-Output (Make-Receipt -Override @{restoreAttempts=0}) $held)) 0 malformedReceipt Passed
    $null=Check-Trx 'positive explicit overflow' (Make-Trx (Make-Output (Make-Receipt -Override @{childprogress='0,0,u,u,u,u,u,0,0,0,0,u,u,8,over,1,1,1,1,1,1,00000001-00000000-00000000'}) $held)) 0 malformedReceipt Passed
    $null=Check-Trx 'other proof child marker' (Make-Trx ($body+"`nOPTI_BRAIN_OWNED_CHILD_COORDINATOR_ECOQOS_RESTORE_POSITIVE")) 0 unexpectedOtherProofMarker Passed
    $null=Check-Trx 'other proof journal marker' (Make-Trx ($body+"`nopti_ecoqos_journal_witness_only_not_run")) 0 unexpectedOtherProofMarker Passed
    $null=Check-Trx 'positive unexpected notRun' (Make-Trx ($body+"`n$notRunMarker")) 0 unexpectedNotRunMarker Passed $true $true

    $denied=Make-Receipt 'denied' 'failed'
    $gate=Check-Trx 'gate denied canonical' (Make-Trx (Make-Output $denied $emptyHeld $false) 'Failed') 1 gateDenied Failed $true $true
    if ($null -ne $gate.heldWitness.checks -or $null -ne $gate.heldWitness.mask) { throw 'Gate invented witness counts.' }
    $null=Check-Trx 'denied invented counts' (Make-Trx (Make-Output $denied (Make-Held 0 $null) $false) 'Failed') 1 heldWitnessMismatch Failed $true $true
    $null=Check-Trx 'denied false positive' (Make-Trx (Make-Output $denied $emptyHeld) 'Failed') 1 unexpectedPositiveMarker Failed $true $true
    $null=Check-Trx 'denied reported passed' (Make-Trx (Make-Output $denied $emptyHeld $false)) 0 outcomeMismatch Passed $true $true
    $notRun=Make-Receipt 'notRequested' 'notRun'
    $null=Check-Trx 'not requested canonical' (Make-Trx (Make-Output $notRun $emptyHeld $false $true)) 0 notRun Passed $true $true
    $null=Check-Trx 'not requested missing marker' (Make-Trx (Make-Output $notRun $emptyHeld $false)) 0 notRunMarkerMissingOrInvalid Passed $true $true
    $null=Check-Trx 'not requested duplicate marker' (Make-Trx ((Make-Output $notRun $emptyHeld $false $true)+"`n$notRunMarker")) 0 notRunMarkerMissingOrInvalid Passed $true $true
    $null=Check-Trx 'not requested failure' (Make-Trx (Make-Output $notRun $emptyHeld $false $true) 'Failed') 1 outcomeMismatch Failed $true $true
    $failure=Make-Receipt -Outcome 'failed' -Override @{firstFailure='apply-comparison-restore';firstCheck='result';
        shutdown='failed';retire='confirmed';cleanup='confirmed';applyAttempts=1;restoreAttempts=0;policyReadbacks=4;journalFiles=2;journalReadbacks=1;
        journaldiag='Journal.FileMetadataWitnessComparison.Value.00000800.u.u'}
    $failed=Check-Trx 'partial after apply before restore' (Make-Trx (Make-Output $failure (Make-Held 5 4096) $false) 'Failed') 1 fixtureFailed Failed $true $true
    if ($failed.receipt.applyAttempts -ne 1 -or $failed.receipt.restoreAttempts -ne 0 -or $failed.heldWitness.checks -ne 5 -or
        $failed.receipt.journaldiag -cne 'Journal.FileMetadataWitnessComparison.Value.00000800.u.u' -or $failed.receipt.shutdown -cne 'failed' -or
        $failed.receipt.retire -cne 'confirmed') { throw 'Actual counts/independent cleanup semantics lost.' }
    $null=Check-Trx 'failed impossible two confirmations' (Make-Trx (Make-Output $failure (Make-Held 1 4096) $false) 'Failed') 1 heldWitnessMismatch Failed $true $true
    $null=Check-Trx 'failed missing witness counts despite returned fixture' (Make-Trx (Make-Output $failure $emptyHeld $false) 'Failed') 1 heldWitnessMismatch Failed $true $true
    $null=Check-Trx 'failed missing witness receipt preserves safe old receipt' (Make-Trx (Make-Output $failure $null $false) 'Failed') 1 missingHeldWitness Failed $true
    $null=Check-Trx 'failed unexpected positive' (Make-Trx (Make-Output $failure (Make-Held 5 4096)) 'Failed') 1 unexpectedPositiveMarker Failed $true $true
    $null=Check-Trx 'failed unexpected notRun' (Make-Trx (Make-Output $failure (Make-Held 5 4096) $false $true) 'Failed') 1 unexpectedNotRunMarker Failed $true $true
    $null=Check-Trx 'failed receipt reported successful' (Make-Trx (Make-Output $failure (Make-Held 5 4096) $false)) 0 outcomeMismatch Passed $true $true
    $before=Make-Receipt -Outcome 'failed' -Override @{firstFailure='journal-preflight';firstCheck='create-journal';
        shutdown='notReached';retire='notReached';cleanup='confirmed';applyAttempts=$null;restoreAttempts=$null;policyReadbacks=$null;journalFiles=$null;journalReadbacks=$null;
        journaldiag='Journal.RootMetadata.Check.u.u.u';childprogress=$defaultProgress}
    $null=Check-Trx 'preflight fail before returned object' (Make-Trx (Make-Output $before $emptyHeld $false) 'Failed') 1 fixtureFailed Failed $true $true

    $null=Check-Trx 'no discovery' "<TestRun xmlns=`"$ns`"><Results/></TestRun>" 1 noDiscovery
    $null=Check-Trx 'wrong FQN prior child' (Make-Trx $body 'Passed' 'Opti.Tests.BrainOwnedTrialLifecycleTests.ActualHostedWindowsOwnedChildCoordinatorRoundTrip') 0 wrongTest
    $null=Check-Trx 'multiple rows' (Make-Trx $body 'Passed' $fqn '<UnitTestResult testName="Other.Test" outcome="Failed" />') 1 multipleTestResults
    $null=Check-Trx 'wrong namespace' ((Make-Trx $body).Replace($ns,'urn:other')) 0 trxMalformed
    $null=Check-Trx 'unknown outcome' (Make-Trx $body 'PRIVATE_TEST_STRING') 0 trxInvalidOutcome
    $null=Check-Trx 'missing stdout' "<TestRun xmlns=`"$ns`"><Results><UnitTestResult testName=`"$fqn`" outcome=`"Failed`"><Output/></UnitTestResult></Results></TestRun>" 1 missingStdOut Failed
    $null=Check-Trx 'multiple stdout' (Make-Trx $body 'Passed' $fqn '' '<StdOut>PRIVATE_TEST_STRING</StdOut>') 0 multipleStdOut Passed
    $null=Check-Trx 'nested stdout spoof' ((Make-Trx $body).Replace('<StdOut>','<StdOut><Injected>').Replace('</StdOut>','</Injected></StdOut>')) 0 invalidStdOut Passed
    $null=Check-Trx 'oversized stdout' (Make-Trx ('X'*65537)) 1 invalidStdOut Passed
    $null=Check-Trx 'witness outside exact stdout' (Make-Trx (Make-Output $good $null) 'Passed' $fqn '' "<ErrorInfo><Message>$(Escape-Xml ($heldPrefix+$held))</Message></ErrorInfo>") 0 missingHeldWitness Passed $true
    $null=Check-Trx 'invalid DTD prohibited' "<!DOCTYPE TestRun [<!ENTITY x 'EXTERNAL_DTD_TEST'>]><TestRun xmlns=`"$ns`"><Results>&x;</Results></TestRun>" 1 trxMalformed
    $null=Check-Trx 'external resolver prohibited' "<!DOCTYPE TestRun SYSTEM 'https://evil.example/EXTERNAL_DTD_TEST'><TestRun xmlns=`"$ns`"><Results/></TestRun>" 1 trxMalformed
    $null=Check-Trx 'bad XML' '<TestRun' 1 trxMalformed
    $null=Check-Trx 'oversized TRX' ('X'*2097153) 1 trxUnsafeOrOversized
    $null=Check-Trx 'empty TRX' '' 1 trxUnsafeOrOversized
    $missing=Read-StableOwnedEcoQosProofTrx (Join-Path $root 'missing.trx') 1
    if ($missing.status -cne 'trxMissing' -or $missing.passed) { throw 'Missing TRX disposition differs.' };$script:passedCases++
    if (-not $IsWindows) {
        [IO.File]::WriteAllText($path,(Make-Trx $body),[Text.UTF8Encoding]::new($false))
        $link=Join-Path $root 'linked.trx';[IO.File]::CreateSymbolicLink($link,$path)|Out-Null
        $linked=Read-StableOwnedEcoQosProofTrx $link 0
        if ($linked.status -cne 'trxUnsafeOrOversized' -or $linked.passed) { throw 'Linked TRX was accepted.' };$script:passedCases++
        $nested=Join-Path $root 'ordinary';[IO.Directory]::CreateDirectory((Join-Path $nested 'nested'))|Out-Null
        [IO.File]::WriteAllText((Join-Path $nested 'nested/proof.trx'),(Make-Trx $body),[Text.UTF8Encoding]::new($false))
        $parentLink=Join-Path $root 'parent-link';[IO.Directory]::CreateSymbolicLink($parentLink,$nested)|Out-Null
        $linkedParent=Read-StableOwnedEcoQosProofTrx (Join-Path $parentLink 'nested/proof.trx') 0
        if ($linkedParent.status -cne 'trxUnsafeOrOversized' -or $linkedParent.passed) { throw 'Linked TRX ancestor was accepted.' };$script:passedCases++
    }
    Write-Output "PASS: $script:passedCases synthetic exact stable child TRX/receipt cases; no native child or policy operation."
} finally { Remove-Item -LiteralPath $root -Recurse -Force }
