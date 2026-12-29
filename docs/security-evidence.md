# Opti Brain: local read-only security evidence (source only)

The optional completed-window observation is separate from idle resource evidence.
A process consuming CPU/GPU while idle is **not** a malware finding. No AV scanning,
quarantine, deletion, Defender settings or exemptions, external uploads, or process
inspection is performed by this source. The UI must report unknown separately from
zero and never present the absence of observed records as a clean-PC verdict.

- **Windows Security Center:** the supported
  [WscGetSecurityProviderHealth](https://learn.microsoft.com/en-us/windows/desktop/api/wscapi/nf-wscapi-wscgetsecurityproviderhealth)
  API returns aggregate antivirus category health, not a particular product's
  identity or a threat verdict. Only S_OK plus a documented enum value is accepted.
  Microsoft documents S_FALSE + POOR when the service is not running; this is
  unavailable here, not evidence that an antivirus is actually in a poor state.
- **Defender (current):** reuse the existing bounded
  [MSFT_MpComputerStatus](https://learn.microsoft.com/en-us/previous-versions/windows/desktop/defender/msft-mpcomputerstatus)
  and [MSFT_MpThreat](https://learn.microsoft.com/en-us/previous-versions/windows/desktop/defender/msft-mpthreat)
  aggregate collector, sharing its single-flight lease with the manual recent
  activity route. No detection history is queried for the Brain current receipt.
  ActiveTypes counts distinct active threat types, not infected files or unique
  cases. It is an existing provider finding, not Opti detecting malware.
- **Defender Operational retained events:** the fixed local channel and provider
  are documented by Microsoft's [Defender log troubleshooting](https://learn.microsoft.com/en-us/defender-endpoint/troubleshoot-mdav-scan-issues)
  and [event IDs](https://learn.microsoft.com/en-us/defender-endpoint/troubleshoot-microsoft-defender-antivirus).
  1116 means a detection record; 1117 records an action (including Allow, not
  automatically successful remediation); 1118 and 1119 record action failure.
  Only fixed event ID/provider/timestamp metadata is inspected, never raw event
  details, names, paths, threat IDs or messages in this channel. The bounded
  [EventLogReader](https://learn.microsoft.com/en-us/dotnet/api/system.diagnostics.eventing.reader.eventlogreader.readevent?view=windowsdesktop-10.0)
  counts records in an exact UTC 24-hour window. A complete retained query does
  not establish that the lifetime log covers the whole window or was never cleared.
  Incomplete coverage may retain positive lower-bound counts but not exact zero.
- Two independent source waits (Defender WMI 4 seconds; Center + EventLog 5 seconds)
  can be abandoned on cancellation. A synchronous native call may outlive that
  wait; the associated lease stays held until its worker returns. No repeated
  background requests while a provider is blocked.

Use the public ISecurityEvidenceService only once after a completed Brain window,
not on every polling tick. Source-only at this checkpoint; local synthetic tests
do not establish Windows availability, actual detection, or remediation.
