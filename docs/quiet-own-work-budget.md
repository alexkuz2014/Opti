# Quiet Budget: background security follow-up

Actual integration: the existing automatic security summary after a completed
five-minute startup passive window is now gated. Passive counters still use
their existing lifecycle. Opti requests one read-only foreground category at
admission, before starting its optional expensive security read, during that read
(at most one check every two seconds), and before accepting its output. The
category is transient, not saved or exported. Only the already foreground
window's query-limited handle is read; no process writes, hooks, focus changes,
or raw name/path/PID output. Recognition is the existing fixed game-name list;
a non-match is **not** proof no game is running, protected-app quality or FPS.

If the category is a recognized game, unavailable, stale or uncertain, the
optional background security follow-up is deferred. After a recognized game,
15 seconds must elapse before a fresh nonmatching observation permits the next
attempt; no old-window result, replay or queue. During a read a known-game or
uncertain category requests cooperative cancellation and discards the result.
Native provider cancellation may not stop a blocked query. The own-work lease
therefore remains occupied until actual Security Center/EventLog and Defender
WMI worker drain; their existing internal leases remain in effect. An unavailable
drain never grants a replacement job. Window coverage still comes from actual
passive counters; an omitted security summary is explicitly deferred rather
than an observed healthy/dirty state.

Explicit user Brain analysis and its existing provider guards remain available;
the new scheduler does not intercept its manual launch. No foreign process is
paused or tuned. The existing UI-owned session, monitor, security source,
foreground source and clock must still be identical after every awaited
foreground read, immediately before starting the callback and before
accepting the result. A clock replacement never discards an occupied old
budget; the next window may rebind only after actual drain. This source implements an own-job admission policy with kind
slots for passive counters/deep work/report publication/downloads and update
metadata. The existing startup security follow-up and one optional startup
release-metadata check use the same local scheduler. It does not globally
schedule all existing jobs, user report exports, installers or downloads. No extra background timer is created
when neither optional job is requested. Actual load/FPS benefit requires independent
same-scene measurement and is not established by this feature.

## Optional release metadata

The existing startup release lookup is a single GET of GitHub release JSON, only
when the configured public update channel and existing startup preference allow
it. It now shares the same actual-completion budget with the startup security
follow-up. Recognized foreground game, unknown/stale category, or an occupied
budget defers the startup lookup; it is not retried automatically. The Settings
status says what happened; a deferred check does not create an update URL.
The explicit Settings check ignores foreground and preserves the user's channel
choice, but refuses overlap with an already-active own job (including an actual
late metadata worker). It invalidates pending automatic admission. The Windows
metadata implementation receives the cancellation token; cancellation does not
release the lease before its task actually finishes. Local startup/recovery and
passive counters do not wait for a network request. No download, installation,
automatic navigation, or additional network probe is added.
