# VIS-23-02 — shared visual system, Opti 2.3 candidate

Source baseline: `a392f9321f61a823846066d27d2a059ffc2657ef`, tree `9075bcd094b29bcfe713e6e6ad04aa391c3c7822`. This is a shared WPF resource/style revision, not a screenshot, usability certification, functional redesign, or release. No page commands, bindings, safety guards, settings, backend, route, application state or data changed. Main/Home and individual page/dialog revisions are separate.

## Before → after, observed in source

The baseline consumer inventory is 22 WPF XAML files (shell plus views/panels; excludes App resources and shared dictionary). Reference counts below include BasedOn references, so are code coverage, not a count of rendered controls or unique screens.

| Family | Baseline source | Candidate shared treatment | Baseline consumers |
|---|---|---|---|
| Primary action | Static action/hover gradients, fixed white accent text; separate reviewed-flow template with system Highlight; theme refresh updated accent text only. | One solid dynamic accent pair by theme, matching shared pressed/hover/disabled states and system HC Highlight/HighlightText. Border cue on hover/press even when HC fill stays unchanged. Two-tone keyboard focus; no geometry change on state transition. FlowPrimary inherits the actual AccentButton template. | AccentButton 13 refs / 12 views (including Home local style); FlowPrimaryButton 4 / 3 reviewed-flow views. |
| Workspace surfaces | Blue-tinted rail/workspace/header; 40/28 outer margins, 12/16-radius cards with 18/15 or 20/16 padding. | Neutral rail/workspace/header, separate subtle selected surface and contrast-reviewed selection edge. Page margin 32,24,32,32, action bar 32,12; shared card radius 12 and 16/12 padding or 16 all. Keeps ContentMaxWidth 960 and native page scroll. | Card 46 / 19; WorkspaceSurface 5 / 2; PageMargin 14 / 14; ActionBar 12 / 11. |
| Type and hierarchy | Workspace titles 32, section 15, tag 11.5, mixed spacing. | System Segoe display/text and mono fallback retained, no bundled font or copied game font. Shared page 28, card 18, section 16, body 14, caption/tag/mono 12; 24/8 section rhythm, readable 18-DIP captions. Existing wrapping and heading semantics retained. | PageTitle 14 /14; WorkspacePageTitle 4 /4; SectionTitle 40 /18; Body 136 /22; Secondary 97 /21; Caption 82 /16; TagText 9 /5. |
| Choice and filter | Choice strong selected edge with adjusted inset; stat tile lacked explicit disabled appearance. | Retain non-colour selected edge, same text inset and paired inner focus ring. Quiet selected surface; disabled text remains readable and selected geometry retained. StatTile has compensated 1→2 border inset and explicit disabled surface/cursor. | ChoiceList 5 /4 (Home, AutoSetup, Measure, Settings); StatTile 1 /1 (Analysis filter style). |
| Switch | Gradient track, fixed white thumb, thumb animation, entire disabled control at opacity 0.4. | Actual CheckBox with fixed 44×24 track/16 thumb, min 32 target; geometry left/right distinguishes off/on, dynamic paired accent and disabled text, no motion or full-opacity fade. Native IsChecked/keyboard/UIA semantics, not an action change. | ToggleSwitch 3 /2 (Game and Tweaks). |
| Secondary and disclosure | CardButton fades on press/disabled; repeated disclosure separately templated. | Quiet pressed surface, disabled background and readable text/cursor; preserve actual Button, Space/Enter and native focus semantics. Both shared Expander header templates retain their IsExpanded binding/header and add explicit disabled cue. No new wrapping global ScrollViewer or table template. | CardButton 4 /1 (Home at baseline); FlowRowDisclosure 4 /3 (Apply, Compare, Strategy). |
| Status tags/callouts | Converter returns old theme brush, soft converter freezes a translucent derived snapshot. | Stable semantic brush instances, mutable Color on existing App resource; paired opaque light/dark/HC surfaces, no converter snapshot/freeze. Existing labels/alerts are unchanged, colour is supplemental. | ToneToSoft backgrounds 19 source references in 10 surfaces; Tag 9 /5, Callout 13 /11. |
| Native controls and tables | Native Fluent ThemeMode.System, custom controls only where already defined. | Preserve native CheckBox/ComboBox/TextBox/Button/scroll/table defaults. No global DataGrid/ScrollViewer template, no new focus traps or Tab stops, no fixed height on long text. Page-specific table reflow belongs to its owning view. | No claim of actual native scroll, DPI, Narrator or row layout acceptance. |

Three gradient brushes, obsolete brand-only colour keys and unused green brush removed after source reference audit; no remaining app-resource gradient/glow/animation introduced. Existing used resource keys are retained (FlowPrimaryButton moves to App.xaml beside its base). The selected navigation indicator and warning labels remain actual state text; this change does not add permanent readiness/status badges.

## Colour evidence (declared custom pairs only)

The normal palettes are deliberately solid and opaque. Contrast uses sRGB relative luminance ratio for the exact stated pairs, derived from source (not a rendered screenshot or alpha-blend measurement).

| Pair | Light | Dark |
|---|---:|---:|
| Primary foreground / default | 6.25:1 | 7.83:1 |
| Primary foreground / hover | 7.65:1 | 9.76:1 |
| Primary foreground / pressed | 10.01:1 | 6.16:1 |
| Disabled primary text / fill | 5.50:1 | 7.19:1 |
| Status success text / soft fill | 6.39:1 | 7.78:1 |
| Status error text / soft fill | 6.40:1 | 7.59:1 |
| Status warning text / soft fill | 5.95:1 | 9.32:1 |
| Status accent text / soft fill | 5.50:1 | 6.14:1 |
| Status neutral text / soft fill | 6.68:1 | 7.87:1 |
| Selected edge / selected surface | 3.94:1 | 6.03:1 |

Text pairs target at least 4.5:1; selection boundary at least 3:1. Normal fallback XAML corresponds exactly to the 24 declared light brush colours. HC uses the currently selected OS pair rather than applying a fixed brand colour: primary Highlight/HighlightText, disabled Control/GrayText, links HotTrack, ordinary selection Window/WindowText, textual status WindowText/Window. Accent hover uses a paired text-colour border when fill is unchanged. User-customized system contrast is not a numeric property of this source. Native Fluent supplies the other control resources; no blanket replacement of default buttons, table rows or scrollbar templates.

Live resource refresh is designed to modify an existing non-frozen SolidColorBrush rather than replacing it on every OS preference event; pre-window initialization can replace frozen XAML fallbacks. Converter consumers read those same application resources. Actual Windows live-switch behavior must still be validated.

## Acceptance matrix for integrated exact Windows build

- 1180×780 DIP standard layout, 860×600 minimum, 100/125/150/200% DPI, long RU/EN content: readable target sizes, no overlapped focus or button, actual vertical scroll when constrained, no horizontal clipping of essential controls. Main layout/route count is validated by its independent owner.
- Light/dark and actual Windows HC themes, change while a status/callout/disabled selector is visible: text/selection/hover/pressed/focus are distinctly visible; existing tone bindings update without data reload. Compare against OS accessibility resources, not against an HTML screenshot.
- Tab/Shift+Tab/Enter/Space, selected/disabled switch and choice, status and table/list rows, disclosure header/collapsed focus, long content and bottom action. Native TextBlock wrapping and control templates do not prove keyboard behavior or Narrator. Verify ordinary and DEV with identical UI resources and no optimization, external request or settings change at open.
- No decorative glow/frozen accent/extra permanent status/gradient. Warning and irreversible-action confirmation remain readable and explicit. Check actual kind/disabled state, not just hue. Human first-click and screenshot review are separate from compiled XAML.

Verification at this checkpoint is offline cross-build and source-based XML/contrast tests only; exact final integrated Windows visual/runtime and DPI proofs remain pending. No native Windows UI opened and no visual screenshot created.

References: [WPF Fluent theme and system modes](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/whats-new/net90), [WPF Fluent documentation incl. contrast themes](https://github.com/dotnet/wpf/blob/main/Documentation/docs/using-fluent.md), [WCAG contrast (minimum)](https://www.w3.org/WAI/WCAG22/Understanding/contrast-minimum.html), [WCAG non-text contrast](https://www.w3.org/WAI/WCAG22/Understanding/non-text-contrast.html). No third-party visual asset or font added.
