# Read-only engineering receipt parser. No native calls, provider selection, log upload or authorization.
# Only the fixed exact TRX result's structured stdout is accepted; never inspect raw console/errors.
function Test-OwnedEcoQosBoundedDecimal([string]$Value,[int]$Maximum) {
    return $Value -cmatch '\A(?:0|[1-9][0-9]{0,7})\z' -and [long]$Value -le $Maximum
}

function Test-OwnedEcoQosFaultToken([string]$Value) {
    if ($Value -ceq 'none') { return $true }
    if ($Value.Length -gt 160) { return $false }
    $parts=$Value.Split('.')
    if ($parts.Length -ne 6) { return $false }
    $stages=@('Gate','Path','Image','Journal','Acl','Directory','Child','Apply','Restore','Cleanup')
    $checks=@('Gate','PathShape','PathCanonical','DriveType','AncestorOpen','AncestorMetadata','AncestorIdentity','VolumeInfo','Ntfs',
        'HandleClosed','HandleFlags','HandleInherited','FileId','FileIdUnknown','AttributeTag','StandardInfo','BasicInfo',
        'MetadataShape','FinalPathApi','FinalPathShape','FinalPathMatch','ImageOpen','ImageMetadata','ImageRead','ImageDigest',
        'JournalOwner','RootMetadata','RootIdentity','EmptyJournal','JournalRead','JournalCount','JournalPolicy',
        'RelativeName','AclConvert','RelativeCreate','RelativeCreateIo','RelativeCreateInformation',
        'AclQuery','AclSize','AclDecode','AclOwner','AclPresent','AclProtected','AclCount','AclAce','AclPrincipals',
        'DirectoryQuery','DirectoryExtent','DirectoryIo','DirectoryEnd','DirectoryAbi','DirectoryDots','DirectoryMatch',
        'FileMetadata','FileMetadataWitnessComparison','FileWrite','FileFlush','FileRead','FileReadback','FileRename','FileRenameIo','JournalWitness','JournalMemory',
        'ParentPid','ParentBirth','ParentSession','ParentAccount','JobCreate','JobLimits','AttributeSize','AttributeInit',
        'AttributeUpdate','StartupAbi','ProcessCreate','ChildHandle','ChildPid','ChildBirth','ChildLifetime','ChildJob',
        'ChildWait','ChildSession','ChildToken','ChildAccount','ChildImage','ChildContext','PowerRead','PowerTuple',
        'TransitionState','PowerWrite','Terminate','ExitWait','ExitCode','Managed')
    $kinds=@('Check','Win32','NtStatus','Win32Status','Wait','Value','Managed')
    if ($parts[0] -cnotin $stages -or $parts[1] -cnotin $checks -or $parts[2] -cnotin $kinds) { return $false }
    # New fixed journal metadata-witness mismatch mask. It is not a raw native code:
    # exactly thirteen known predicates, at least one set, no returned IO fields.
    # Reject every other stage/kind or unknown bit before the generic Value-code path.
    if ($parts[1] -ceq 'FileMetadataWitnessComparison') {
        if ($parts[0] -cne 'Journal' -or $parts[2] -cne 'Value' -or $parts[3] -cnotmatch '\A[0-9a-f]{8}\z' -or
            $parts[4] -cne 'u' -or $parts[5] -cne 'u') { return $false }
        $mask=[Convert]::ToUInt32($parts[3],16)
        return $mask -ge 1 -and $mask -le 0x1fff
    }
    if ($parts[2] -cin @('Check','Managed')) { if ($parts[3] -cne 'u') { return $false } }
    elseif ($parts[3] -cnotmatch '\A[0-9a-f]{8}\z') { return $false }
    if ($parts[4] -cnotmatch '\A(?:u|[0-9a-f]{8})\z' -or
        ($parts[5] -cnotin @('u','over') -and -not (Test-OwnedEcoQosBoundedDecimal $parts[5] 65536))) { return $false }
    # Only a successful NT call may expose its independently returned IO_STATUS_BLOCK details.
    if (($parts[4] -cne 'u' -or $parts[5] -cne 'u') -and ($parts[2] -cne 'NtStatus' -or $parts[3] -cne '00000000')) { return $false }
    return $true
}

function Test-OwnedEcoQosProgressToken([string]$Value) {
    if ($Value.Length -gt 256) { return $false }
    $parts=$Value.Split(',')
    if ($parts.Length -ne 22) { return $false }
    # Exact fixed source order; never accept arbitrary names or unbounded values.
    $counts=@{0=1024;1=4096;7=5;8=4096;9=4096;10=16777216;13=4096;14=1;15=1;16=1}
    foreach($index in $counts.Keys) { if ($parts[$index] -cne 'over' -and -not (Test-OwnedEcoQosBoundedDecimal $parts[$index] $counts[$index])) { return $false } }
    foreach($index in @(2,3,4,6,11,12,17,18,19,20)) { if ($parts[$index] -cnotin @('u','0','1')) { return $false } }
    if ($parts[5] -cnotin @('u','over') -and -not (Test-OwnedEcoQosBoundedDecimal $parts[5] 32)) { return $false }
    return $parts[21] -cmatch '\A(?:u|[0-9a-f]{8}-[0-9a-f]{8}-[0-9a-f]{8})\z'
}

function ConvertFrom-OwnedEcoQosFixedReceipt([string]$Json) {
    if ($Json.Length -le 0 -or $Json.Length -gt 4096 -or $Json -cmatch '[^\x20-\x7e]') { return $null }
    $document=$null
    try {
        $options=[System.Text.Json.JsonDocumentOptions]::new()
        $options.AllowTrailingCommas=$false
        $options.CommentHandling=[System.Text.Json.JsonCommentHandling]::Disallow
        $options.MaxDepth=4
        $document=[System.Text.Json.JsonDocument]::Parse($Json,$options)
        $root=$document.RootElement
        if ($root.ValueKind -ne [System.Text.Json.JsonValueKind]::Object) { return $null }
        $strings=@('schema','gate','outcome','lastEntered','firstFailure','firstCheck','shutdown','retire','cleanup',
            'journaldiag','journalcleanup','journalprogress','childdiag','childcleanup','childprogress')
        $counts=@{applyAttempts=1;restoreAttempts=1;policyReadbacks=256;journalFiles=4;journalReadbacks=4}
        $seen=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        $value=[ordered]@{}
        foreach($property in $root.EnumerateObject()) {
            $key=$property.Name
            if (-not $seen.Add($key)) { return $null }
            $item=$property.Value
            if ($key -cin $strings) {
                if ($item.ValueKind -ne [System.Text.Json.JsonValueKind]::String) { return $null }
                $value[$key]=$item.GetString()
            } elseif ($key -cin @($counts.Keys)) {
                if ($item.ValueKind -eq [System.Text.Json.JsonValueKind]::Null) { $value[$key]=$null }
                elseif ($item.ValueKind -eq [System.Text.Json.JsonValueKind]::Number -and
                    (Test-OwnedEcoQosBoundedDecimal $item.GetRawText() $counts[$key])) { $value[$key]=$item.GetInt32() }
                else { return $null }
            } else { return $null }
        }
        if ($seen.Count -ne ($strings.Count+$counts.Count)) { return $null }
        $phaseChecks=@{
            'none'=@('none'); 'gate'=@('request','authorize'); 'production-off'=@('production-disabled');
            'journal-preflight'=@('create-journal','journal-custody','journal-empty','journal-byte-witness');
            'child-create'=@('create-child','compose'); 'original-read'=@('original-policy');
            'review'=@('admission','offer','pre-approval-zero');
            'apply-comparison-restore'=@('approve','result','actual-readback','evidence-order');
            'terminal-witness'=@('terminal-witness','terminal-journal','offer-reuse');
            'shutdown'=@('shutdown'); 'child-retire'=@('retire'); 'close-fixture-handles'=@('close-handles','receipt-invariants')
        }
        if ($value.schema -cne 'opti.ecoqos.owned-child.coordinator.v1' -or
            $value.gate -cnotin @('passed','denied','notRequested') -or $value.outcome -cnotin @('passed','failed','notRun') -or
            $value.lastEntered -cnotin @($phaseChecks.Keys) -or $value.firstFailure -cnotin @($phaseChecks.Keys) -or
            $value.firstCheck -cnotin $phaseChecks[$value.firstFailure] -or
            $value.shutdown -cnotin @('notReached','confirmed','failed') -or $value.retire -cnotin @('notReached','confirmed','failed') -or
            $value.cleanup -cnotin @('notReached','confirmed','failed')) { return $null }
        foreach($key in @('journaldiag','journalcleanup','childdiag','childcleanup')) { if (-not (Test-OwnedEcoQosFaultToken $value[$key])) { return $null } }
        foreach($key in @('journalprogress','childprogress')) { if (-not (Test-OwnedEcoQosProgressToken $value[$key])) { return $null } }
        $faultFree=$value.journaldiag -ceq 'none' -and $value.journalcleanup -ceq 'none' -and $value.childdiag -ceq 'none' -and $value.childcleanup -ceq 'none'
        if ($value.gate -cne 'passed') {
            # Canonical gate-only dispositions cannot report child/journal activity or inferred zeroes.
            $defaultProgress='0,0,u,u,u,u,u,0,0,0,0,u,u,0,0,0,0,u,u,u,u,u'
            if ($value.lastEntered -cne 'gate' -or $value.shutdown -cne 'notReached' -or $value.retire -cne 'notReached' -or $value.cleanup -cne 'notReached' -or
                -not $faultFree -or $value.journalprogress -cne $defaultProgress -or $value.childprogress -cne $defaultProgress) { return $null }
            foreach($key in $counts.Keys) { if ($null -ne $value[$key]) { return $null } }
            if ($value.gate -ceq 'notRequested') {
                if ($value.outcome -cne 'notRun' -or $value.firstFailure -cne 'none' -or $value.firstCheck -cne 'none') { return $null }
            } elseif ($value.outcome -cne 'failed' -or $value.firstFailure -cne 'gate') { return $null }
        } elseif ($value.outcome -ceq 'passed') {
            if ($value.firstFailure -cne 'none' -or $value.firstCheck -cne 'none' -or $value.lastEntered -cne 'close-fixture-handles' -or
                $value.shutdown -cne 'confirmed' -or $value.retire -cne 'confirmed' -or $value.cleanup -cne 'confirmed' -or
                $value.applyAttempts -ne 1 -or $value.restoreAttempts -ne 1 -or $null -eq $value.policyReadbacks -or $value.policyReadbacks -lt 5 -or
                $value.journalFiles -ne 4 -or $value.journalReadbacks -ne 4 -or -not $faultFree -or
                $value.journalprogress.Split(',') -ccontains 'over' -or $value.childprogress.Split(',') -ccontains 'over') { return $null }
        } elseif ($value.outcome -cne 'failed' -or $value.firstFailure -ceq 'none' -or $value.firstCheck -ceq 'none' -or $value.lastEntered -ceq 'none') { return $null }
        # Only known validated ASCII enums, bounded numbers (or null), and fixed diagnostic tokens leave this function.
        return [pscustomobject]$value
    } catch { return $null }
    finally { if ($null -ne $document) { $document.Dispose() } }
}

function Get-OwnedEcoQosMarker([string]$Text,[string]$Token,[bool]$Receipt) {
    # Count malformed and case-variant occurrences too; one valid line cannot hide a second marker.
    $needle=[regex]::Escape($Token)
    $opts=[Text.RegularExpressions.RegexOptions]::CultureInvariant
    $hits=[regex]::Matches($Text,$needle,($opts -bor [Text.RegularExpressions.RegexOptions]::IgnoreCase)).Count
    if ($hits -eq 0) { return [pscustomobject]@{Status='missing';Payload=$null} }
    if ($hits -ne 1) { return [pscustomobject]@{Status='multiple';Payload=$null} }
    $suffix=if($Receipt){'=(?<payload>\{[^\r\n]*\})'}else{''}
    $match=[regex]::Match($Text,('^[ \t]*'+$needle+$suffix+'[ \t]*\r?$'),($opts -bor [Text.RegularExpressions.RegexOptions]::Multiline))
    if (-not $match.Success) { return [pscustomobject]@{Status='malformed';Payload=$null} }
    return [pscustomobject]@{Status='exact';Payload=$(if($Receipt){$match.Groups['payload'].Value}else{$null})}
}

function New-OwnedEcoQosProofDisposition([string]$Status,[AllowNull()][Nullable[int]]$NativeExitCode,[string]$TrxOutcome='unknown',
    [string]$Marker='unknown',[AllowNull()][object]$Receipt=$null) {
    # All fields are fixed by the caller or already validated. Never return exception text, paths or stdout.
    return [pscustomobject][ordered]@{schema='opti.ecoqos.owned-child.proof-disposition.v1';status=$Status;
        nativeExitCode=$NativeExitCode;trxOutcome=$TrxOutcome;positiveMarker=$Marker;receipt=$Receipt;passed=($Status -ceq 'passed')}
}

function Read-OwnedEcoQosProofTrx([string]$TrxPath,[AllowNull()][Nullable[int]]$NativeExitCode) {
    $stream=$null; $reader=$null
    try {
        $info=Get-Item -LiteralPath $TrxPath -Force -ErrorAction Stop
    } catch { return New-OwnedEcoQosProofDisposition 'trxMissing' $NativeExitCode }
    try {
        if ($info -isnot [IO.FileInfo] -or ($info.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 -or
            ($info.Directory.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 -or $info.Length -le 0 -or $info.Length -gt 2097152) {
            return New-OwnedEcoQosProofDisposition 'trxUnsafeOrOversized' $NativeExitCode
        }
        # The runner creates this fixed fresh results root. Reject linked ancestors too;
        # this is a bounded local artifact check, not a claim of race-proof native custody.
        for($parent=$info.Directory; $null -ne $parent; $parent=$parent.Parent) {
            if (($parent.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { return New-OwnedEcoQosProofDisposition 'trxUnsafeOrOversized' $NativeExitCode }
        }
        $stream=[IO.File]::Open($info.FullName,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
        if ($stream.Length -le 0 -or $stream.Length -gt 2097152) { return New-OwnedEcoQosProofDisposition 'trxUnsafeOrOversized' $NativeExitCode }
        $settings=[Xml.XmlReaderSettings]::new()
        $settings.DtdProcessing=[Xml.DtdProcessing]::Prohibit
        $settings.XmlResolver=$null; $settings.MaxCharactersInDocument=2097152; $settings.MaxCharactersFromEntities=0
        $reader=[Xml.XmlReader]::Create($stream,$settings)
        $xml=[Xml.XmlDocument]::new(); $xml.XmlResolver=$null
        $xml.Load($reader)
    } catch { return New-OwnedEcoQosProofDisposition 'trxMalformed' $NativeExitCode }
    finally { if ($null -ne $reader) { $reader.Dispose() }; if ($null -ne $stream) { $stream.Dispose() } }
    try {
        $uri='http://microsoft.com/schemas/VisualStudio/TeamTest/2010'
        if ($xml.DocumentElement.LocalName -cne 'TestRun' -or $xml.DocumentElement.NamespaceURI -cne $uri) {
            return New-OwnedEcoQosProofDisposition 'trxMalformed' $NativeExitCode
        }
        $ns=[Xml.XmlNamespaceManager]::new($xml.NameTable); $ns.AddNamespace('trx',$uri)
        $all=@($xml.SelectNodes('//*[local-name()="UnitTestResult"]'))
        if ($all.Count -eq 0) { return New-OwnedEcoQosProofDisposition 'noDiscovery' $NativeExitCode }
        if ($all.Count -ne 1) { return New-OwnedEcoQosProofDisposition 'multipleTestResults' $NativeExitCode }
        $groups=@($xml.SelectNodes('/trx:TestRun/trx:Results',$ns))
        $rows=@($xml.SelectNodes('/trx:TestRun/trx:Results/trx:UnitTestResult',$ns))
        if ($groups.Count -ne 1 -or $rows.Count -ne 1 -or -not [object]::ReferenceEquals($all[0],$rows[0])) {
            return New-OwnedEcoQosProofDisposition 'trxMalformed' $NativeExitCode
        }
        $row=$rows[0]
        if ($row.GetAttribute('testName') -cne 'Opti.Tests.BrainOwnedTrialLifecycleTests.ActualHostedWindowsOwnedChildCoordinatorRoundTrip') {
            return New-OwnedEcoQosProofDisposition 'wrongTest' $NativeExitCode
        }
        $outcome=$row.GetAttribute('outcome')
        if ($outcome -cnotin @('Passed','Failed','NotExecuted','Error','Timeout','Aborted','Inconclusive','NotRunnable','Disconnected','Warning','Completed','PassedButRunAborted','InProgress','Pending','NotFound')) {
            return New-OwnedEcoQosProofDisposition 'trxInvalidOutcome' $NativeExitCode
        }
        $outputs=@($row.SelectNodes('trx:Output',$ns)); $stdout=@($row.SelectNodes('trx:Output/trx:StdOut',$ns))
        if ($outputs.Count -gt 1 -or $stdout.Count -gt 1) { return New-OwnedEcoQosProofDisposition 'multipleStdOut' $NativeExitCode $outcome }
        if ($stdout.Count -eq 0) { return New-OwnedEcoQosProofDisposition 'missingStdOut' $NativeExitCode $outcome }
        foreach($node in $stdout[0].ChildNodes) {
            if ($node.NodeType -notin @([Xml.XmlNodeType]::Text,[Xml.XmlNodeType]::CDATA,[Xml.XmlNodeType]::Whitespace,[Xml.XmlNodeType]::SignificantWhitespace)) {
                return New-OwnedEcoQosProofDisposition 'invalidStdOut' $NativeExitCode $outcome
            }
        }
        $text=$stdout[0].InnerText
        if ($text.Length -gt 65536) { return New-OwnedEcoQosProofDisposition 'invalidStdOut' $NativeExitCode $outcome }
        $fixed=Get-OwnedEcoQosMarker $text 'OPTI_BRAIN_OWNED_CHILD_COORDINATOR_RECEIPT_V1' $true
        $positive=Get-OwnedEcoQosMarker $text 'OPTI_BRAIN_OWNED_CHILD_COORDINATOR_ECOQOS_RESTORE_POSITIVE' $false
        if ($fixed.Status -ceq 'missing') { return New-OwnedEcoQosProofDisposition 'missingReceipt' $NativeExitCode $outcome $positive.Status }
        if ($fixed.Status -ceq 'multiple') { return New-OwnedEcoQosProofDisposition 'multipleReceipts' $NativeExitCode $outcome $positive.Status }
        if ($fixed.Status -cne 'exact') { return New-OwnedEcoQosProofDisposition 'malformedReceipt' $NativeExitCode $outcome $positive.Status }
        $receipt=ConvertFrom-OwnedEcoQosFixedReceipt $fixed.Payload
        if ($null -eq $receipt) { return New-OwnedEcoQosProofDisposition 'malformedReceipt' $NativeExitCode $outcome $positive.Status }
        # Native failure or an inconsistent TRX/receipt is never made successful by a fixed marker.
        if ($receipt.outcome -ceq 'passed') {
            if ($null -eq $NativeExitCode -or $NativeExitCode -ne 0 -or $outcome -cne 'Passed') { return New-OwnedEcoQosProofDisposition 'outcomeMismatch' $NativeExitCode $outcome $positive.Status $receipt }
            if ($positive.Status -cne 'exact') { return New-OwnedEcoQosProofDisposition 'positiveMarkerMissingOrInvalid' $NativeExitCode $outcome $positive.Status $receipt }
            return New-OwnedEcoQosProofDisposition 'passed' $NativeExitCode $outcome $positive.Status $receipt
        }
        if ($positive.Status -cne 'missing') { return New-OwnedEcoQosProofDisposition 'unexpectedPositiveMarker' $NativeExitCode $outcome $positive.Status $receipt }
        if ($receipt.outcome -ceq 'notRun') { return New-OwnedEcoQosProofDisposition 'notRun' $NativeExitCode $outcome $positive.Status $receipt }
        if (($null -ne $NativeExitCode -and $NativeExitCode -eq 0) -or $outcome -ceq 'Passed') { return New-OwnedEcoQosProofDisposition 'outcomeMismatch' $NativeExitCode $outcome $positive.Status $receipt }
        if ($receipt.gate -ceq 'denied') { return New-OwnedEcoQosProofDisposition 'gateDenied' $NativeExitCode $outcome $positive.Status $receipt }
        return New-OwnedEcoQosProofDisposition 'fixtureFailed' $NativeExitCode $outcome $positive.Status $receipt
    } catch { return New-OwnedEcoQosProofDisposition 'trxMalformed' $NativeExitCode }
}
