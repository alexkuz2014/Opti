"""Compile-proof-only PE and embedded manifest audit. Reads bytes, never loads/executes a PE.

This policy intentionally rejects unknown imports instead of treating OS DLL names as permission.
Static CRT support imports do not prove all transitive/dynamic behavior; the exact guarded source
and the prohibition on launching the native bootstrapper remain separate prerequisites.
"""
from __future__ import annotations

import hashlib
import json
import re
import struct
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

MAX_PE = 16 * 1024 * 1024
MAX_MANIFEST = 64 * 1024
MAX_IMPORTS = 512
# Fixed native GUI and statically linked MSVC/UCRT startup support. No network, shell,
# registry/service, process-creation or managed-runtime loader DLL. Generic CRT I/O/lookup
# primitives are not themselves a proof of runtime side effects or any right to execute.
CORE = frozenset('''
AcquireSRWLockExclusive AcquireSRWLockShared ReleaseSRWLockExclusive ReleaseSRWLockShared
InitializeSRWLock SleepConditionVariableSRW WakeConditionVariable WakeAllConditionVariable
InitializeCriticalSection InitializeCriticalSectionEx InitializeCriticalSectionAndSpinCount
EnterCriticalSection LeaveCriticalSection DeleteCriticalSection TryEnterCriticalSection
InitOnceBeginInitialize InitOnceComplete InitOnceExecuteOnce
GetCurrentProcess GetCurrentProcessId GetCurrentThread GetCurrentThreadId TerminateProcess ExitProcess
GetCurrentProcessorNumber GetActiveProcessorCount
QueryPerformanceCounter QueryPerformanceFrequency GetTickCount GetTickCount64 GetSystemTimeAsFileTime
GetSystemTimePreciseAsFileTime GetLocalTime GetSystemTime GetTimeZoneInformation FileTimeToSystemTime
GetSystemInfo GetNativeSystemInfo IsProcessorFeaturePresent IsDebuggerPresent IsThreadAFiber
RtlCaptureContext RtlLookupFunctionEntry RtlVirtualUnwind RtlUnwindEx RtlPcToFileHeader
UnhandledExceptionFilter SetUnhandledExceptionFilter RaiseException RaiseFailFastException
InitializeSListHead InterlockedFlushSList TlsAlloc TlsFree TlsGetValue TlsSetValue
FlsAlloc FlsFree FlsGetValue FlsSetValue EncodePointer DecodePointer
HeapAlloc HeapFree HeapReAlloc HeapSize HeapValidate GetProcessHeap
VirtualAlloc VirtualFree VirtualProtect VirtualQuery
GetModuleHandleA GetModuleHandleW GetModuleHandleExA GetModuleHandleExW GetModuleFileNameA GetModuleFileNameW
GetProcAddress LoadLibraryExW FreeLibrary
GetStartupInfoW GetStartupInfoA GetCommandLineA GetCommandLineW
GetEnvironmentStringsW GetEnvironmentStringsA FreeEnvironmentStringsW FreeEnvironmentStringsA
GetEnvironmentVariableW GetEnvironmentVariableA GetLastError SetLastError
GetCurrentDirectoryW GetCurrentDirectoryA GetFullPathNameW GetFullPathNameA
GetACP GetOEMCP GetCPInfo GetCPInfoExW IsValidCodePage MultiByteToWideChar WideCharToMultiByte
GetStringTypeW LCMapStringW LCMapStringEx CompareStringW CompareStringEx GetLocaleInfoW GetLocaleInfoEx
GetUserDefaultLCID GetUserDefaultLocaleName GetSystemDefaultLCID GetSystemDefaultLocaleName
GetThreadLocale SetThreadLocale IsValidLocale IsValidLocaleName EnumSystemLocalesW EnumSystemLocalesEx
LocaleNameToLCID LCIDToLocaleName GetDateFormatW GetTimeFormatW GetDateFormatEx GetTimeFormatEx
GetStdHandle GetFileType GetConsoleMode GetConsoleOutputCP SetStdHandle WriteConsoleW WriteConsoleA
ReadConsoleW ReadConsoleA ReadFile WriteFile FlushFileBuffers CloseHandle CreateFileW CreateFileA
SetFilePointerEx GetFileSizeEx GetFileInformationByHandle GetFileAttributesW GetFileAttributesExW
GetConsoleCP GetConsoleScreenBufferInfo
CreateEventW CreateEventExW SetEvent ResetEvent WaitForSingleObject WaitForSingleObjectEx
WaitForMultipleObjectsEx Sleep SleepEx SwitchToThread OutputDebugStringW OutputDebugStringA
'''.split())
DLL_IMPORTS = {
    'kernel32.dll': CORE,
    'kernelbase.dll': CORE,
    'ntdll.dll': frozenset(('RtlCaptureContext', 'RtlLookupFunctionEntry', 'RtlVirtualUnwind', 'RtlUnwindEx', 'RtlPcToFileHeader')),
    'user32.dll': frozenset(('MessageBoxW', 'MessageBoxA', 'SendMessageW')),
    'comctl32.dll': frozenset(('InitCommonControlsEx', 'TaskDialog', 'TaskDialogIndirect')),
}
REQUIRED_DIALOG = frozenset(('InitCommonControlsEx', 'TaskDialog'))


class AuditError(ValueError):
    pass


def require(condition: bool, message: str) -> None:
    if not condition:
        raise AuditError(message)


def audit_pe(data: bytes) -> dict:
    require(0x200 <= len(data) <= MAX_PE, 'PE size outside proof bounds')

    def read(fmt: str, offset: int) -> tuple:
        size = struct.calcsize(fmt)
        require(0 <= offset <= len(data) - size, 'PE field outside file')
        return struct.unpack_from(fmt, data, offset)

    def u16(o: int) -> int:
        return read('<H', o)[0]

    def u32(o: int) -> int:
        return read('<I', o)[0]

    def u64(o: int) -> int:
        return read('<Q', o)[0]

    require(data[:2] == b'MZ', 'missing DOS signature')
    pe = u32(0x3c)
    require(0x40 <= pe <= len(data) - 264 and data[pe:pe + 4] == b'PE\0\0', 'missing PE signature')
    coff = pe + 4
    machine, count = read('<HH', coff)
    optsize, flags = read('<HH', coff + 16)
    require(machine == 0x8664 and 1 <= count <= 32 and (flags & 2) != 0 and (flags & 0x2000) == 0,
            'expected native x64 executable, not a DLL')
    opt = coff + 20
    require(optsize >= 240 and u16(opt) == 0x20b and u16(opt + 68) == 2,
            'expected GUI PE32+ optional header')
    require(u32(opt + 108) == 16, 'unexpected PE data-directory count')
    require((u16(opt + 70) & 0x4160) == 0x4160, 'expected ASLR/high-entropy/NX/CFG flags')
    start = opt + optsize
    header_bytes = u32(opt + 60)
    image_bytes = u32(opt + 56)
    require(start + count * 40 <= header_bytes <= len(data) and image_bytes > header_bytes, 'section table or image header outside bounds')
    sections: list[tuple[int, int, int, int, int]] = []
    for i in range(count):
        s = start + i * 40
        virtual, rva, raw_size, raw = read('<IIII', s + 8)
        characteristics = u32(s + 36)
        require(raw_size == 0 or (raw >= header_bytes and raw <= len(data) - raw_size), 'section bytes outside file or overlap PE header')
        require(rva < image_bytes and virtual <= image_bytes - rva and raw_size <= image_bytes - rva, 'section address outside image')
        if raw_size:
            require(virtual > 0 and rva > 0, 'invalid file-backed section')
            sections.append((rva, min(raw_size, virtual), raw, raw_size, characteristics))
    for i, a in enumerate(sections):
        for b in sections[i + 1:]:
            require(a[0] + a[1] <= b[0] or b[0] + b[1] <= a[0], 'overlapping virtual section ranges')
            require(a[2] + a[3] <= b[2] or b[2] + b[3] <= a[2], 'overlapping file section ranges')

    def mapped(rva: int, amount: int) -> tuple[int, int]:
        require(rva > 0 and amount > 0 and rva <= 0xffffffff - amount, 'invalid PE RVA')
        matches = [(s[2] + rva - s[0], s[1] - (rva - s[0])) for s in sections
                   if s[0] <= rva and rva + amount <= s[0] + s[1]]
        require(len(matches) == 1, 'RVA is not a unique file-backed section range')
        return matches[0]

    entry = u32(opt + 16)
    mapped(entry, 1)
    require(any(s[0] <= entry < s[0] + s[1] and s[4] & 0x20000000 for s in sections),
            'entry point not in executable section')

    def directory(index: int) -> tuple[int, int]:
        return read('<II', opt + 112 + index * 8)

    require(directory(0) == (0, 0), 'unexpected export table')
    require(directory(11) == (0, 0), 'bound imports not accepted')
    require(directory(13) == (0, 0), 'delay imports not accepted')
    require(directory(14) == (0, 0), 'managed CLR header not accepted')
    imp_rva, imp_size = directory(1)
    require(40 <= imp_size <= 16 * 1024, 'invalid import directory size')
    imp, _ = mapped(imp_rva, imp_size)

    def name(rva: int) -> str:
        offset, remaining = mapped(rva, 1)
        used = data.find(b'\0', offset, offset + min(remaining, 129))
        require(used > offset and used - offset <= 128, 'unterminated or empty import name')
        raw = data[offset:used]
        require(re.fullmatch(rb'[A-Za-z0-9_.$?@-]+', raw) is not None, 'invalid import name characters')
        return raw.decode('ascii')

    dlls: dict[str, list[str]] = {}
    total = 0
    terminal = False
    for pos in range(0, imp_size - 19, 20):
        ilt, stamp, chain, name_rva, iat = read('<IIIII', imp + pos)
        if (ilt, stamp, chain, name_rva, iat) == (0, 0, 0, 0, 0):
            terminal = True
            break
        require(len(dlls) < len(DLL_IMPORTS) and ilt > 0 and iat > 0 and stamp == 0 and chain == 0,
                'unexpected import descriptor shape')
        dll = name(name_rva).lower()
        require(dll in DLL_IMPORTS and dll not in dlls, f'unapproved or duplicate native import DLL: {dll}')
        symbols: list[str] = []
        for i in range(MAX_IMPORTS + 1):
            lookup = u64(mapped(ilt + i * 8, 8)[0])
            target = u64(mapped(iat + i * 8, 8)[0])
            require(lookup == target, 'unexpected bound or mismatched import thunk')
            if lookup == 0:
                break
            require(0 < lookup <= 0xffffffff - 2, 'ordinal/invalid import not accepted')
            mapped(lookup, 3)  # hint and at least one name byte
            symbol = name(lookup + 2)
            require(symbol in DLL_IMPORTS[dll] and symbol not in symbols,
                    f'unapproved or duplicate named import: {dll}!{symbol}')
            symbols.append(symbol)
            total += 1
            require(total <= MAX_IMPORTS, 'too many imports')
        else:
            raise AuditError('unterminated import thunk array')
        require(bool(symbols), 'import DLL contains no named imports')
        dlls[dll] = sorted(symbols)
    require(terminal and bool(dlls), 'missing import terminator')
    require(REQUIRED_DIALOG <= set(dlls.get('comctl32.dll', ())) and
            bool(set(dlls) & {'kernel32.dll', 'kernelbase.dll'}), 'missing expected native TaskDialog/startup imports')
    return {'machine': 'AMD64', 'format': 'PE32+', 'subsystem': 'WindowsGui', 'clr': False,
            'delayImports': False, 'boundImports': False, 'exports': False, 'directImports': dict(sorted(dlls.items())),
            'importCount': total, 'sha256': hashlib.sha256(data).hexdigest(), 'byteCount': len(data)}


def audit_manifest(data: bytes) -> dict:
    require(0 < len(data) <= MAX_MANIFEST, 'embedded manifest size outside proof bounds')
    # No DTD/external entity processing. This is the extracted, exact build output, not a downloaded document.
    try:
        text = data.decode('utf-16' if data.startswith((b'\xff\xfe', b'\xfe\xff')) else 'utf-8-sig')
        require('<!DOCTYPE' not in text.upper() and '<!ENTITY' not in text.upper(), 'unexpected manifest declaration')
        root = ET.fromstring(data)
    except (UnicodeError, ET.ParseError) as exc:
        raise AuditError('invalid embedded manifest XML') from exc
    a1 = '{urn:schemas-microsoft-com:asm.v1}'
    a3 = '{urn:schemas-microsoft-com:asm.v3}'
    comp = '{urn:schemas-microsoft-com:compatibility.v1}'
    require(root.tag == a1 + 'assembly' and root.get('manifestVersion') == '1.0', 'not an application manifest')
    identities = root.findall(a1 + 'assemblyIdentity')
    require(len(identities) == 1 and all(identities[0].get(k) == v for k, v in
            {'name': 'Opti.RuntimeBootstrapper.Experiment', 'version': '0.0.0.0', 'processorArchitecture': 'amd64', 'type': 'win32'}.items()),
            'unexpected bootstrapper assembly identity')
    require(not any(node.tag.rsplit('}', 1)[-1].lower() == 'autoelevate' for node in root.iter()), 'unexpected auto-elevation declaration')
    executions = root.findall('.//' + a3 + 'requestedExecutionLevel')
    require(len(executions) == 1 and executions[0].attrib == {'level': 'asInvoker', 'uiAccess': 'false'},
            'expected one asInvoker manifest without UIAccess')
    dependencies = root.findall('.//' + a1 + 'dependentAssembly')
    require(len(dependencies) == 1, 'unexpected side-by-side dependency')
    deps = dependencies[0].findall(a1 + 'assemblyIdentity')
    require(len(deps) == 1 and all(deps[0].get(k) == v for k, v in
            {'type': 'win32', 'name': 'Microsoft.Windows.Common-Controls', 'version': '6.0.0.0',
             'processorArchitecture': 'amd64', 'publicKeyToken': '6595b64144ccf1df', 'language': '*'}.items()),
            'expected common controls v6 dependency only')
    os_ids = root.findall('.//' + comp + 'supportedOS')
    require(len(os_ids) == 1 and os_ids[0].get('Id', '').lower() == '{8e0f7a12-bfb3-4fe8-b9a5-48fd50a15a9a}',
            'unexpected Windows compatibility declaration')
    dpi = root.findall('.//{http://schemas.microsoft.com/SMI/2005/WindowsSettings}dpiAware')
    dpi2 = root.findall('.//{http://schemas.microsoft.com/SMI/2016/WindowsSettings}dpiAwareness')
    require(len(dpi) == len(dpi2) == 1 and dpi[0].text == 'true/pm' and dpi2[0].text == 'PerMonitorV2',
            'unexpected DPI declaration')
    return {'executionLevel': 'asInvoker', 'uiAccess': False, 'nativeCommonControls': '6.0.0.0',
            'dpiAwareness': 'PerMonitorV2', 'manifestSha256': hashlib.sha256(data).hexdigest()}


def bounded_read(path: Path, limit: int) -> bytes:
    with path.open('rb') as f:
        data = f.read(limit + 1)
    require(len(data) <= limit, 'proof file outside size bound')
    return data


def main(argv: list[str]) -> int:
    if len(argv) != 3:
        return 2
    try:
        report = {'schema': 'opti.runtime-bootstrapper.compile-import-audit.v1',
                  **audit_pe(bounded_read(Path(argv[1]), MAX_PE)),
                  **audit_manifest(bounded_read(Path(argv[2]), MAX_MANIFEST)),
                  'executedNativeBootstrapper': False, 'approvedInstallerOrPayload': False}
    except (OSError, AuditError) as exc:
        print(f'Bootstrapper PE/manifest audit failed: {exc if isinstance(exc, AuditError) else "unreadable proof file"}', file=sys.stderr)
        return 1
    print(json.dumps(report, separators=(',', ':'), sort_keys=True))
    return 0


if __name__ == '__main__':
    sys.exit(main(sys.argv))
