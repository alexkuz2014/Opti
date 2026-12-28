# Engineering-only PresentData parser linkage / synthetic receipt proof

**Not Opti 2.3.5 product capture.** Isolated branch from exact `#15` GitHub commit
`3bab992f2ceacfae00c67a5c2372aabb780b49cc`, tree `c4a30e0da08f6ad5fedc79524c672538612fb055`, independently verified to match local checkpoint
`11dbabc8a84a7490cd77bbe7bf15449ab90337a1` byte-for-byte.
Latest reviewed PresentMon v2.6.1 exact commit `95d0312ab564d89f4b98278a3501ba347259f6cb`, tree
`88504671cba4be84da821bf0648c63b11f0366c1`. Upstream root MIT and exact pertinent notices preserved. No upstream implementation is committed. Actual source is retrieved as exact locked raw files only in private hosted scratch. Repository visibility is public; this stacked engineering source PR exposes only our fixture source, official public hash-lock manifests and notices. No upstream implementation, private data, native binaries or artifacts are published. No user PC/game, external service, provider/session control, binary upload, app link or release change.

## Why a narrow direct build, not the upstream projects

Review found that stock PresentMon service stops existing session names on collision
(`IntelPresentMon/PresentMonService/RealtimePresentMonSession.cpp:179–190`), broad stock
`PresentData/PresentMonTraceSession.cpp:275–289,598–642,876–878` enables/disables legacy
and other providers and drops some terminal statuses. A unique name does not make
classic providers shareable ([Microsoft EnableTraceEx2](https://learn.microsoft.com/en-us/windows/win32/api/evntrace/nf-evntrace-enabletraceex2)).
The stock CommonUtilities project also compiles `ref/GeneratedReflection.cpp` at line
182; `ref/gen/GeneratedReflection.h:13–16` includes ControlLib IGCL/vendor SDKs with
separate express license wording in `IntelPresentMon/ControlLib/igcl/igcl_api.h:2–9`.
That full project route is **not executed**. No vendor headers or generated vendor
reflection are materialized by this workflow.

The explicit conservative include/TU closure contains 7 actual PresentData parser
translation units (no `PresentMonTraceSession`) plus 25 CommonUtilities logging/hash/
metadata/support translation units. Source lock 32 translation units + 63 headers +
2 root notices = 97 files, verified both SHA256, exact Git blob digest and byte size
against detached upstream source. The only `PresentMonAPI2` file is the separately
MIT `PresentMonAPI.h`, needed by `CommonUtilities/Exception.h` for error-status enum
and declarations; no SDK implementation, DLL, service or loader. No actual link
proof yet; any missing symbol or forbidden import **fails** rather than stubbing or
silently broadening this closure.

The conservative complete upstream CommonUtilities manifest had CLI11, cereal,
concurrentqueue, Boost.Asio (54 non-host source-port closure); reviewing all pinned
vcpkg portfiles and 9 patch texts showed only MPL patch modifies ordinary headers.
Those broad projects/CLI/Boost/Pipe/NamedPipe/GeneratedReflection TUs are excluded
here. The selected direct source include graph uses only cereal and concurrentqueue.
See source/header locks, build manifest, and `notices/NOTICE-SOURCES.md` for exact
official references. Cereal and concurrentqueue are header-only in pinned portfiles
at vcpkg baseline `120deac3062162151622ca4860575a33844ba10b`; the port SHA512 values
pin source archives, not executable scripts. Here no vcpkg, CLI11, Boost, CMake,
bootstrap, package manager or external build script is downloaded/executed.
If the actual native link exposes another dependency, stop and review exact necessity,
license and pin separately; do not restore the full solution.

## Actual CI scope and gates

`.github/workflows/presentdata-parser-engineering.yml` only recognizes the dedicated
same-repository stacked PR: repository id `1449877776` (`alexkuz2014/Opti`), head
`dots/opti-2.3.5-presentdata-parser-proof-20261228`, base
`dots/opti-2.3.5-framelab-proof-20261228` at exact #15 SHA. No `pull_request_target`,
no permissions other than contents read, pinned checkout with no persisted credentials,
no artifact upload. Runtime verifies clean exact head, ancestry, base and changed path
scope; hosted Windows 2022 x64 only. It uses preinstalled VS2022 v143 and complete
Windows SDK x64 (exact installed versions and image printed), no installer/update.

`hydrate_verified_sources.py` verifies exact tag via caller and raw pinned commit
file SHA256s/Git blob digests, bounded exact archive sizes/SHA512/SHA256 and selected
regular header member hashes. It refuses extra/missing paths, duplicates, unsafe
paths or links, any restricted source and non-matching bytes. Neither archive's
scripts/tools are extracted; only the 92 locked headers/nested notices. Actual
remote and local hydration and re-verification already passed on Linux Dot cloud.
Then the dedicated local MSBuild projects compile exactly the audited TUs and C ABI
adapter; no upstream project reference, package restore or dependency installation.
Static PE import, map and four explicit export checks must pass before any test.
No stock session/provider registration or writes/foreign-process/elevation control imports in adapter; no
third-party service/runtime DLL. Build/test binaries stay only in disposable runner
scratch; no upload or reuse in product.

## Fixture protocol and result interpretation

C ABI v1 receives synchronous trusted fixture `EVENT_RECORD` and held exact child
handle, never opens by numeric PID. Exact minimal duplicate, creation FILETIME and
liveness checked through finish/drain. Only synthetic source accepted; actual owned
receipt mode is literally hard-closed in `opti_pm_fixture.cpp`. Future owned
terminal contract requires explicit confirmed provider, exact current owned lease,
independent count, query/stop/close, consumer termination/drain and separate known
loss counters. Synthetic terminal instead explicitly uses UNKNOWN (not fabricated
zero) for native status/loss. Exact pinned DXGI Start=42 and Stop=43 schema,
installed TDH field names/types/counts/widths, descriptor, QPC, one stream/thread,
non-overlapping Start/Stop, flags zero and `Result=0`; independent TDH scalar crosscheck
before the actual pinned `PMTraceConsumer::HandleDXGIEvent`/dequeue. Explicit warmup;
only first documented parser startup omission allowed, no measured loss/failed/
duplicated/extra/unmatched pairs. Fixture bound <=4096 pairs and <=120 s. No raw
identities, paths, payloads, swapchain addresses or frame timings in output. In
pinned source `PresentResult::Presented` without display tracking means submission
completion, not display proof. All native capture/display/rendered/action flags are
always false.

Actual linked Windows test has one inert same-executable own child kept alive by
explicit inherited event (no game or provider), invents exact-width synthetic records
only according to installed Start AND Stop TDH schema. It validates ABI/refusal,
creation binding, two warmup/four measured invented completed calls, wrong-swapchain
refusal and synthetic terminal that attempts to fabricate native zero loss. Exit 77
is **unverified not pass**, no live-provider test or performance claim. The earlier
own WARP fixture verified Start metadata and real own submission cadence; it is NOT
proof of Stop metadata or this third-party linked parser. No general capture is
qualified even if this synthetic cross-check passes.

## Executed verification and remaining blockers

Actual public remote hydration: 97/97 exact selected files, two source archives
verifying published port SHA512 and measured byte size, 92/92 selected archive header
members; repeat exact local tree verification PASS. Local offline hydration and repeat
verification also PASS. Portable C and C++ ABI layout check PASS, project XML and
JSON exact source-set check PASS. Static source call audit found no adapter provider
control or OpenProcess; actual PE audit is planned in Windows script, **not run**.
No MSVC/msbuild/SDK/TDH on Linux Dot, so no native link/build/test claim. Hosted result
is still needed. If installed Stop schema is unavailable or actual compile/link fails,
report the exact failure, not a synthetic pass or idle-time performance inference.
Nothing here changes the existing delivered preview. Separate permissions, toolchain/
SDK redistribution rights, actual link/header notices and protected native packaging
remain release gates; source MIT is not complete distribution clearance.
