# Read-only engineering parser for the separate stable owned-child fixture.
# Retain the prior exact receipt vocabulary and bounded marker helper; never modify the
# old child or journal-only parser. This does not authorize or run a native operation.
. (Join-Path $PSScriptRoot 'windows-owned-ecoqos-proof-receipt.ps1')

function ConvertFrom-StableOwnedEcoQosHeldWitness([string]$Json) {
    if ($Json.Length -le 0 -or $Json.Length -gt 1024 -or $Json -cmatch '[^\x20-\x7e]') { return $null }
    $document=$null
    try {
        $options=[System.Text.Json.JsonDocumentOptions]::new()
        $options.AllowTrailingCommas=$false
        $options.CommentHandling=[System.Text.Json.JsonCommentHandling]::Disallow
        $options.MaxDepth=3
        $document=[System.Text.Json.JsonDocument]::Parse($Json,$options)
        $root=$document.RootElement
        if ($root.ValueKind -ne [System.Text.Json.JsonValueKind]::Object) { return $null }
        $seen=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        $v=[ordered]@{}
        foreach($property in $root.EnumerateObject()) {
            $key=$property.Name
            if (-not $seen.Add($key)) { return $null }
            $item=$property.Value
            if ($key -cin @('checks','mask')) {
                if ($item.ValueKind -eq [System.Text.Json.JsonValueKind]::Null) { $v[$key]=$null }
                elseif ($item.ValueKind -eq [System.Text.Json.JsonValueKind]::Number -and
                    (Test-OwnedEcoQosBoundedDecimal $item.GetRawText() 4096)) { $v[$key]=$item.GetInt32() }
                else { return $null }
            } elseif ($key -cin @('syntheticHeldLifetimeOnly','canPublishDurable','namespaceCrashDurability')) {
                if ($item.ValueKind -notin @([System.Text.Json.JsonValueKind]::True,[System.Text.Json.JsonValueKind]::False)) { return $null }
                $v[$key]=$item.GetBoolean()
            } else { return $null }
        }
        if ($seen.Count -ne 5 -or $v.syntheticHeldLifetimeOnly -ne $true -or
            $v.canPublishDurable -ne $false -or $v.namespaceCrashDurability -ne $false) { return $null }
        if ($null -eq $v.checks -or $v.checks -eq 0) {
            if ($null -ne $v.mask) { return $null }
        } elseif ($null -eq $v.mask -or $v.mask -notin @(0,4096)) { return $null }
        # Only known validated bounded numeric/Boolean fields leave this function.
        return [pscustomobject][ordered]@{checks=$v.checks;mask=$v.mask;syntheticHeldLifetimeOnly=$true;
            canPublishDurable=$false;namespaceCrashDurability=$false}
    } catch { return $null }
    finally { if ($null -ne $document) { $document.Dispose() } }
}

function New-StableOwnedEcoQosProofDisposition([string]$Status,[AllowNull()][Nullable[int]]$NativeExitCode,
    [string]$TrxOutcome='unknown',[string]$PositiveMarker='unknown',[AllowNull()][object]$Receipt=$null,
    [AllowNull()][object]$HeldWitness=$null,[string]$NotRunMarker='unknown') {
    # All fields are fixed by the caller or validated closed vocabularies; no raw stdout/XML/path/error/IDs.
    return [pscustomobject][ordered]@{schema='opti.ecoqos.stable-owned-child.proof-disposition.v1';status=$Status;
        nativeExitCode=$NativeExitCode;trxOutcome=$TrxOutcome;positiveMarker=$PositiveMarker;notRunMarker=$NotRunMarker;
        receipt=$Receipt;heldWitness=$HeldWitness;passed=($Status -ceq 'passed')}
}

# The fixed receipt parser already validated exact token lengths, types and bounds.
# A positive composed receipt must also corroborate the actual independent journal
# and child diagnostics; shape-valid zero or unrelated progress is not evidence.
function Test-StableOwnedEcoQosPositiveProgress([object]$Receipt) {
    $journal=$Receipt.journalprogress.Split(',')
    $child=$Receipt.childprogress.Split(',')
    foreach($index in @(0,1,8,9,10)) {
        if ([int]$journal[$index] -le 0) { return $false }
    }
    foreach($index in @(2,3,4,6,11,12,18)) {
        if ($journal[$index] -cne '1') { return $false }
    }
    if ($journal[5] -cne '2' -or $journal[7] -cne '5') { return $false }
    foreach($index in @(13,14,15,16)) {
        if ($journal[$index] -cne '0') { return $false }
    }
    foreach($index in @(17,19,20,21)) {
        if ($journal[$index] -cne 'u') { return $false }
    }
    if ([int]$child[0] -le 0 -or [int]$child[13] -lt $Receipt.policyReadbacks) { return $false }
    foreach($index in @(1,7,8,9,10)) {
        if ($child[$index] -cne '0') { return $false }
    }
    foreach($index in @(2,3,4,5,6,11,12)) {
        if ($child[$index] -cne 'u') { return $false }
    }
    foreach($index in @(14,15,16,17,18,19,20)) {
        if ($child[$index] -cne '1') { return $false }
    }
    return $child[21] -ceq '00000001-00000000-00000000'
}

function Read-StableOwnedEcoQosProofTrx([string]$TrxPath,[AllowNull()][Nullable[int]]$NativeExitCode) {
    $stream=$null; $reader=$null
    try {
        $info=Get-Item -LiteralPath $TrxPath -Force -ErrorAction Stop
    } catch { return New-StableOwnedEcoQosProofDisposition 'trxMissing' $NativeExitCode }
    try {
        if ($info -isnot [IO.FileInfo] -or ($info.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 -or
            ($info.Directory.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 -or $info.Length -le 0 -or $info.Length -gt 2097152) {
            return New-StableOwnedEcoQosProofDisposition 'trxUnsafeOrOversized' $NativeExitCode
        }
        # The runner creates this fixed fresh results root. Reject linked ancestors too;
        # this is a bounded local artifact check, not a claim of race-proof native custody.
        for($parent=$info.Directory; $null -ne $parent; $parent=$parent.Parent) {
            if (($parent.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { return New-StableOwnedEcoQosProofDisposition 'trxUnsafeOrOversized' $NativeExitCode }
        }
        $stream=[IO.File]::Open($info.FullName,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
        if ($stream.Length -le 0 -or $stream.Length -gt 2097152) { return New-StableOwnedEcoQosProofDisposition 'trxUnsafeOrOversized' $NativeExitCode }
        $settings=[Xml.XmlReaderSettings]::new()
        $settings.DtdProcessing=[Xml.DtdProcessing]::Prohibit
        $settings.XmlResolver=$null; $settings.MaxCharactersInDocument=2097152; $settings.MaxCharactersFromEntities=0
        $reader=[Xml.XmlReader]::Create($stream,$settings)
        $xml=[Xml.XmlDocument]::new(); $xml.XmlResolver=$null
        $xml.Load($reader)
    } catch { return New-StableOwnedEcoQosProofDisposition 'trxMalformed' $NativeExitCode }
    finally { if ($null -ne $reader) { $reader.Dispose() }; if ($null -ne $stream) { $stream.Dispose() } }
    try {
        $uri='http://microsoft.com/schemas/VisualStudio/TeamTest/2010'
        if ($xml.DocumentElement.LocalName -cne 'TestRun' -or $xml.DocumentElement.NamespaceURI -cne $uri) {
            return New-StableOwnedEcoQosProofDisposition 'trxMalformed' $NativeExitCode
        }
        $ns=[Xml.XmlNamespaceManager]::new($xml.NameTable); $ns.AddNamespace('trx',$uri)
        $all=@($xml.SelectNodes('//*[local-name()="UnitTestResult"]'))
        if ($all.Count -eq 0) { return New-StableOwnedEcoQosProofDisposition 'noDiscovery' $NativeExitCode }
        if ($all.Count -ne 1) { return New-StableOwnedEcoQosProofDisposition 'multipleTestResults' $NativeExitCode }
        $groups=@($xml.SelectNodes('/trx:TestRun/trx:Results',$ns))
        $rows=@($xml.SelectNodes('/trx:TestRun/trx:Results/trx:UnitTestResult',$ns))
        if ($groups.Count -ne 1 -or $rows.Count -ne 1 -or -not [object]::ReferenceEquals($all[0],$rows[0])) {
            return New-StableOwnedEcoQosProofDisposition 'trxMalformed' $NativeExitCode
        }
        $row=$rows[0]
        if ($row.GetAttribute('testName') -cne 'Opti.Tests.BrainOwnedTrialLifecycleTests.ActualHostedWindowsStableOwnedChildCoordinatorRoundTrip') {
            return New-StableOwnedEcoQosProofDisposition 'wrongTest' $NativeExitCode
        }
        $outcome=$row.GetAttribute('outcome')
        if ($outcome -cnotin @('Passed','Failed','NotExecuted','Error','Timeout','Aborted','Inconclusive','NotRunnable','Disconnected','Warning','Completed','PassedButRunAborted','InProgress','Pending','NotFound')) {
            return New-StableOwnedEcoQosProofDisposition 'trxInvalidOutcome' $NativeExitCode
        }
        $outputs=@($row.SelectNodes('trx:Output',$ns)); $stdout=@($row.SelectNodes('trx:Output/trx:StdOut',$ns))
        if ($outputs.Count -gt 1 -or $stdout.Count -gt 1) { return New-StableOwnedEcoQosProofDisposition 'multipleStdOut' $NativeExitCode $outcome }
        if ($stdout.Count -eq 0) { return New-StableOwnedEcoQosProofDisposition 'missingStdOut' $NativeExitCode $outcome }
        foreach($node in $stdout[0].ChildNodes) {
            if ($node.NodeType -notin @([Xml.XmlNodeType]::Text,[Xml.XmlNodeType]::CDATA,[Xml.XmlNodeType]::Whitespace,[Xml.XmlNodeType]::SignificantWhitespace)) {
                return New-StableOwnedEcoQosProofDisposition 'invalidStdOut' $NativeExitCode $outcome
            }
        }
        $text=$stdout[0].InnerText
        if ($text.Length -gt 65536) { return New-StableOwnedEcoQosProofDisposition 'invalidStdOut' $NativeExitCode $outcome }
        if ($text.IndexOf('OPTI_BRAIN_OWNED_CHILD_COORDINATOR_', [StringComparison]::OrdinalIgnoreCase) -ge 0 -or
            $text.IndexOf('OPTI_ECOQOS_JOURNAL_WITNESS_ONLY_', [StringComparison]::OrdinalIgnoreCase) -ge 0) {
            return New-StableOwnedEcoQosProofDisposition 'unexpectedOtherProofMarker' $NativeExitCode $outcome
        }
        $prefix='OPTI_BRAIN_STABLE_OWNED_CHILD_COORDINATOR_'
        $fixed=Get-OwnedEcoQosMarker $text ($prefix+'RECEIPT_V1') $true
        $held=Get-OwnedEcoQosMarker $text ($prefix+'HELD_WITNESS_V1') $true
        $positive=Get-OwnedEcoQosMarker $text ($prefix+'ECOQOS_RESTORE_POSITIVE') $false
        $notRun=Get-OwnedEcoQosMarker $text ($prefix+'NOT_RUN') $false
        if ($fixed.Status -ceq 'missing') { return New-StableOwnedEcoQosProofDisposition 'missingReceipt' $NativeExitCode $outcome $positive.Status $null $null $notRun.Status }
        if ($fixed.Status -ceq 'multiple') { return New-StableOwnedEcoQosProofDisposition 'multipleReceipts' $NativeExitCode $outcome $positive.Status $null $null $notRun.Status }
        if ($fixed.Status -cne 'exact') { return New-StableOwnedEcoQosProofDisposition 'malformedReceipt' $NativeExitCode $outcome $positive.Status $null $null $notRun.Status }
        $receipt=ConvertFrom-OwnedEcoQosFixedReceipt $fixed.Payload
        if ($null -eq $receipt) { return New-StableOwnedEcoQosProofDisposition 'malformedReceipt' $NativeExitCode $outcome $positive.Status $null $null $notRun.Status }
        if ($held.Status -ceq 'missing') { return New-StableOwnedEcoQosProofDisposition 'missingHeldWitness' $NativeExitCode $outcome $positive.Status $receipt $null $notRun.Status }
        if ($held.Status -ceq 'multiple') { return New-StableOwnedEcoQosProofDisposition 'multipleHeldWitnesses' $NativeExitCode $outcome $positive.Status $receipt $null $notRun.Status }
        if ($held.Status -cne 'exact') { return New-StableOwnedEcoQosProofDisposition 'malformedHeldWitness' $NativeExitCode $outcome $positive.Status $receipt $null $notRun.Status }
        $witness=ConvertFrom-StableOwnedEcoQosHeldWitness $held.Payload
        if ($null -eq $witness) { return New-StableOwnedEcoQosProofDisposition 'malformedHeldWitness' $NativeExitCode $outcome $positive.Status $receipt $null $notRun.Status }

        # Counters are from the same returned fixture or absent, never inferred. Each confirmed
        # physical write includes two full current-byte checks (before and after memory publication).
        if (($null -eq $receipt.journalFiles) -ne ($null -eq $witness.checks) -or
            ($null -eq $receipt.journalReadbacks) -ne ($null -eq $witness.checks) -or
            ($null -ne $witness.checks -and ($receipt.journalReadbacks -gt $receipt.journalFiles -or
                ($witness.checks -gt 0 -and $receipt.journalFiles -eq 0) -or
                $witness.checks -lt 2*$receipt.journalReadbacks))) {
            return New-StableOwnedEcoQosProofDisposition 'heldWitnessMismatch' $NativeExitCode $outcome $positive.Status $receipt $witness $notRun.Status
        }
        if ($receipt.gate -cne 'passed' -and ($null -ne $witness.checks -or $null -ne $witness.mask)) {
            return New-StableOwnedEcoQosProofDisposition 'heldWitnessMismatch' $NativeExitCode $outcome $positive.Status $receipt $witness $notRun.Status
        }

        if ($receipt.outcome -ceq 'passed') {
            if ($null -eq $NativeExitCode -or $NativeExitCode -ne 0 -or $outcome -cne 'Passed') {
                return New-StableOwnedEcoQosProofDisposition 'outcomeMismatch' $NativeExitCode $outcome $positive.Status $receipt $witness $notRun.Status
            }
            if ($notRun.Status -cne 'missing') { return New-StableOwnedEcoQosProofDisposition 'unexpectedNotRunMarker' $NativeExitCode $outcome $positive.Status $receipt $witness $notRun.Status }
            if ($positive.Status -cne 'exact') { return New-StableOwnedEcoQosProofDisposition 'positiveMarkerMissingOrInvalid' $NativeExitCode $outcome $positive.Status $receipt $witness $notRun.Status }
            if ($null -eq $witness.checks -or $witness.checks -lt 8 -or $null -eq $witness.mask) {
                return New-StableOwnedEcoQosProofDisposition 'heldWitnessMismatch' $NativeExitCode $outcome $positive.Status $receipt $witness $notRun.Status
            }
            if (-not (Test-StableOwnedEcoQosPositiveProgress $receipt)) {
                return New-StableOwnedEcoQosProofDisposition 'positiveProgressMismatch' $NativeExitCode $outcome $positive.Status $receipt $witness $notRun.Status
            }
            return New-StableOwnedEcoQosProofDisposition 'passed' $NativeExitCode $outcome $positive.Status $receipt $witness $notRun.Status
        }
        if ($positive.Status -cne 'missing') { return New-StableOwnedEcoQosProofDisposition 'unexpectedPositiveMarker' $NativeExitCode $outcome $positive.Status $receipt $witness $notRun.Status }
        if ($receipt.outcome -ceq 'notRun') {
            if ($null -eq $NativeExitCode -or $NativeExitCode -ne 0 -or $outcome -cne 'Passed') {
                return New-StableOwnedEcoQosProofDisposition 'outcomeMismatch' $NativeExitCode $outcome $positive.Status $receipt $witness $notRun.Status
            }
            if ($notRun.Status -cne 'exact') { return New-StableOwnedEcoQosProofDisposition 'notRunMarkerMissingOrInvalid' $NativeExitCode $outcome $positive.Status $receipt $witness $notRun.Status }
            return New-StableOwnedEcoQosProofDisposition 'notRun' $NativeExitCode $outcome $positive.Status $receipt $witness $notRun.Status
        }
        if ($notRun.Status -cne 'missing') { return New-StableOwnedEcoQosProofDisposition 'unexpectedNotRunMarker' $NativeExitCode $outcome $positive.Status $receipt $witness $notRun.Status }
        if (($null -ne $NativeExitCode -and $NativeExitCode -eq 0) -or $outcome -ceq 'Passed' -or $outcome -ceq 'NotExecuted') {
            return New-StableOwnedEcoQosProofDisposition 'outcomeMismatch' $NativeExitCode $outcome $positive.Status $receipt $witness $notRun.Status
        }
        if ($receipt.gate -ceq 'denied') { return New-StableOwnedEcoQosProofDisposition 'gateDenied' $NativeExitCode $outcome $positive.Status $receipt $witness $notRun.Status }
        return New-StableOwnedEcoQosProofDisposition 'fixtureFailed' $NativeExitCode $outcome $positive.Status $receipt $witness $notRun.Status
    } catch { return New-StableOwnedEcoQosProofDisposition 'trxMalformed' $NativeExitCode }
}
