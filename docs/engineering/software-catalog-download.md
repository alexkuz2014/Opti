# Софт: official pinned releases (2027-01-02)

The catalog preserves all prior official sites and local Visual C++/EXE checks. Four buttons request browser-owned downloads of pinned official x64 releases. A request is not evidence that the file downloaded, passed a checksum/signature/AV check, or installed. No download is triggered automatically. No remote catalog, silent install, execution, or installer bytes are bundled.

Official release metadata (release API asset name, byte size and SHA-256; one HTTPS HEAD redirect host/path only, no signed query retained) was reviewed on 2027-01-02:

- [7-Zip 26.07](https://github.com/ip7z/7zip/releases/tag/26.07), [official site](https://www.7-zip.org/).
- [PowerToys 0.103.3622](https://github.com/microsoft/PowerToys/releases/tag/v0.103.3622), user setup x64.
- [Notepad++ 8.9.9.1](https://github.com/notepad-plus-plus/notepad-plus-plus/releases/tag/v8.9.9.1).
- [OBS Studio 33.1.0](https://github.com/obsproject/obs-studio/releases/tag/33.1.0).

Exact pinned browser asset URLs and published metadata are in SoftwareCatalog.cs. The version is not a runtime latest-version assertion. The browser remains responsible for redirects, user destination, integrity/security treatment, and all later download behavior. The official site remains available on every tile.

## In-app streaming is deliberately not shipped yet

An explicit local download implementation cannot safely publish or clean a pathname after closing its owned file handle: another writer could replace that pathname, even if directory attributes and hash were checked earlier. Reparse checks alone do not prove identity. No in-app streaming writer is present in the shipping source.

Before enabling it, qualify an isolated Windows synthetic fixture (no actual vendor executable):
- user selects an existing local directory. Hold exact directory identities and reject reparses/drift; prefer each component relative to a held directory acquired through documented [NtCreateFile](https://learn.microsoft.com/windows/win32/api/winternl/nf-winternl-ntcreatefile). RootDirectory alone does not establish a no-race reparse guarantee; qualify the precise flags/sharing combination and filesystem before admitting publication. Use only owned single-component names;
- create a unique owned temporary file, hold exact handle identity throughout the bounded stream and readback. Deny concurrent write/rename where needed; confirm source file identity and same destination volume throughout;
- mark Internet origin with Zone.Identifier, verify marker on same held identity. Fail closed on unsupported filesystem or ambiguous stream custody. No unblocking, no claimed Authenticode or malware verdict;
- use documented handle-based rename/disposition ([SetFileInformationByHandle](https://learn.microsoft.com/windows/win32/api/fileapi/nf-fileapi-setfileinformationbyhandle), [FILE_RENAME_INFO](https://learn.microsoft.com/windows/win32/api/winbase/ns-winbase-file_rename_info), [FILE_ID_INFO](https://learn.microsoft.com/windows/win32/api/winbase/ns-winbase-file_id_info)). Never replace an existing destination; cleanup only the exact owned held file. Do not equate any pathname check with atomic compare-and-swap;
- bounded HTTPS responses ([redirect policy](https://learn.microsoft.com/dotnet/api/system.net.http.httpclienthandler.allowautoredirect), [ResponseHeadersRead](https://learn.microsoft.com/dotnet/api/system.net.http.httpcompletionoption)), exact allowlisted host/path chain, no credentials/cookies or retained signed query, exact pinned size+hash, cancellation and header/body deadline, no unbounded retry;
- inject substitution/rename/reparse/ADS/cleanup races, size/hash failure, invalid redirects, cancellation before final commit, collisions, and unsupported filesystem. Verify postcondition from independently retained identity and actual Windows ADS. Keep browser fallback if any qualification fails.

In-app download status: **Unavailable — native file/stream custody not qualified**. Native Windows custody/ADS or actual browser download was not exercised in this iteration. No executable was downloaded or run.
