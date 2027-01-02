# Synthetic attention-state WPF fixture

New isolated non-shipping fixture. Build from the reviewed exact product and run
`Opti.AttentionViewportFixture.exe --synthetic-attention-viewport` only in an
owned Windows test host; it never invokes production application startup.
The fake journal emulates the reported HAGS mismatch and nine unreadable
settings, not an actual HAGS driver state, FPS cause, or user snapshot.
The actual VM starts its passive provider, then pauses via the exact rendered
button; only a disposable synthetic settings location may be written.

The 1044×709 client viewport is mandatory; 1166×773 is separately qualified
only when actual visible root size matches in both themes. A clamped wider
viewport is reported unavailable, not passed. Each qualified size and theme
requires the actual active and paused UI, same persistent focused background
button, exact immutable «Ускорить» primary command, visible secondary warning
and history command, no initial scroll required for primary and background,
and actual clipped bounds/center-hit testing. This is not a full keyboard
injection/UIA test. Managed tests cover the actual analysis click separately.

The source-only resource projection is copied byte-for-byte from prior
actual proven RC fixture commit 1318b272efd17d69558aa0b70b45ca152e11772c,
`tests/Opti.HomeViewportFixture/FixtureResourceProjection.cs` blob
7d8ff2dc64fb19841396326a7aa84606c36843d0.
It requires the exact pinned App.xaml graph, rather than the broken
cross-assembly Application.InitializeComponent BAML method.

Output only fresh local `attention-viewport-results`: explicit synthetic
PNG names and receipt, no desktop screenshots, raw paths, logs or host data.
The closed expected marker is OPTI_ATTENTION_VIEWPORT_WPF_V1. Wider unavailable
does not qualify the full matrix. No public run or upload is authorized by this
fixture itself.
