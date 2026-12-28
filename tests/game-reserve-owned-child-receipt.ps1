# Pure bounded receipt validation shared by the independent hosted wrapper and synthetic tests.
# No process, filesystem, native API or external calls in this file.
function Test-QosUInt32([string]$Text) {
    $v=[uint32]0
    return ([uint32]::TryParse($Text,[Globalization.NumberStyles]::None,[Globalization.CultureInfo]::InvariantCulture,[ref]$v) -and
        $Text -ceq $v.ToString([Globalization.CultureInfo]::InvariantCulture))
}
function Test-QosCall([string]$Text) {
    $parts=@($Text.Split(':'))
    if ($parts.Count -ne 3 -or -not (Test-QosUInt32 $parts[0]) -or -not (Test-QosUInt32 $parts[1]) -or -not (Test-QosUInt32 $parts[2])) { return $false }
    $status=[uint32]$parts[0];$attempt=[uint32]$parts[1];$errorCode=[uint32]$parts[2]
    if ($status -gt 6 -or $attempt -gt 1 -or ($attempt -eq 0 -and $errorCode -ne 0)) { return $false }
    switch ($status) {
        0 { return ($attempt -eq 0) }
        1 { return ($attempt -eq 1 -and $errorCode -eq 0) }
        2 { return ($attempt -eq 1 -and $errorCode -in @(1,50,120)) }
        3 { return ($attempt -eq 1 -and $errorCode -in @(5,1314)) }
        4 { return $true } # fixed internal refusal, or native failure; never a success
        5 { return $true } # identity unavailable before or after a call; never a success
        6 { return ($attempt -eq 0) }
    }
    return $false
}
function Get-GameReserveQosReceipt([string]$Line,[int]$ExitCode) {
    $invalid=@{ShapeValid=$false;Passed=$false}
    if ([string]::IsNullOrEmpty($Line) -or $Line.Length -gt 2048) { return $invalid }
    $uint='(?:0|[1-9][0-9]{0,9})';$triple="$uint`:$uint`:$uint";$call="[0-6]:[01]:$uint";$calls="$call(?:,$call){4}"
    $power="(?:-|$triple)";$memory="(?:-|$uint)"
    $pattern='\AGAME-RESERVE-QOS v1 setup=(?<setup>[0-8]) setupError=(?<setupError>'+$uint+') lifetime=(?<lifetime>[01]) cleanup=(?<cleanup>[0-4]) cancelled=(?<cancelled>[01])'+
        ' powerOutcome=(?<powerOutcome>[0-9]) powerOriginal=(?<powerOriginal>'+$power+') powerProposed=(?<powerProposed>'+$power+') powerApplied=(?<powerApplied>'+$power+') powerRestored=(?<powerRestored>'+$power+') powerCalls=(?<powerCalls>'+$calls+')'+
        ' memoryOutcome=(?<memoryOutcome>[0-9]) memoryOriginal=(?<memoryOriginal>'+$memory+') memoryProposed=(?<memoryProposed>'+$memory+') memoryApplied=(?<memoryApplied>'+$memory+') memoryRestored=(?<memoryRestored>'+$memory+') memoryCalls=(?<memoryCalls>'+$calls+') nativeProduct=0 fps=0\z'
    if ($Line -cnotmatch $pattern) { return $invalid }
    $f=$Matches.Clone()
    if (-not (Test-QosUInt32 $f.setupError)) { return $invalid }
    foreach ($field in @('powerOriginal','powerProposed','powerApplied','powerRestored','memoryOriginal','memoryProposed','memoryApplied','memoryRestored')) {
        if ($f[$field] -ceq '-') { continue }
        foreach ($part in $f[$field].Split(':')) { if (-not (Test-QosUInt32 $part)) { return $invalid } }
    }
    foreach ($field in @('powerCalls','memoryCalls')) {
        foreach ($part in $f[$field].Split(',')) { if (-not (Test-QosCall $part)) { return $invalid } }
    }
    # Success is independently checked against all actual values, not the outcome label alone.
    $callsOk='1:1:0,1:1:0,1:1:0,1:1:0,1:1:0'
    $positive=$ExitCode -eq 0 -and $f.setup -ceq '1' -and $f.setupError -ceq '0' -and $f.lifetime -ceq '1' -and
        $f.cleanup -ceq '2' -and $f.cancelled -ceq '0' -and $f.powerOutcome -ceq '1' -and $f.memoryOutcome -ceq '1' -and
        $f.powerCalls -ceq $callsOk -and $f.memoryCalls -ceq $callsOk -and
        $f.memoryOriginal -ceq '5' -and $f.memoryProposed -ceq '4' -and $f.memoryApplied -ceq '4' -and $f.memoryRestored -ceq '5'
    if ($positive -and $f.powerOriginal -cne '-') {
        $parts=@($f.powerOriginal.Split(':'))
        $version=[uint32]$parts[0];$control=[uint32]$parts[1];$state=[uint32]$parts[2]
        if ($version -ne 1 -or $control -notin @(0,1,4,5) -or $state -notin @(0,1,4,5) -or ($state -band $control) -ne $state -or ($state -band 1) -ne 0) { $positive=$false }
        else {
            $exact="1:$($control -bor 1):$($state -bor 1)"
            $positive=$f.powerProposed -ceq $exact -and $f.powerApplied -ceq $exact -and $f.powerRestored -ceq $f.powerOriginal
        }
    } else { $positive=$false }
    return @{ShapeValid=$true;Passed=[bool]$positive}
}
