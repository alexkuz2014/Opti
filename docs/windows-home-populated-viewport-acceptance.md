# Home primary placement: populated Windows viewport test design

This is a test-only design, not a result or shipping application feature. Source ordering alone does not establish a rendered WPF viewport, keyboard behavior, or DPI. Existing `--smoke-ui` intentionally measures empty-data-context controls, not this acceptance.

## Exact isolated Windows target

- Verify immutable candidate commit and tree in the runner. Create a test-only WindowsDesktop STA harness referencing the actual app resources and MainWindow. Use existing owned memory service fixtures (`HomeP0ActualRouteSmoke`, `ViewModelTests.FakeServices`) and actual VM commands. Reuse typed monitoring/receipt fixtures that create accepted results; do not fabricate eligibility by flipping UI booleans. Never add native controllers, apply real settings, collect user hardware, launch downloaded software, or run this test on a user's machine.
- Create the actual MainViewModel and Home template with a populated DataContext; bind actual session, receipts and primary object. Include realistic long Russian findings and expanded nested details. Verify ordinary and DEV packages separately where the test path is available; no developer mock in a production package, no new shipping CLI flag.
- Measure at viewport **1164×709 and 1366×768 physical px at 100%**, light/dark. Include 860×600 minimum and 125%/150% DPI. For offscreen approximation use DIP viewport = physical px / (dpi/96), label approximation explicitly rather than claiming real OS scaling. A real Windows visible window/system DPI and UIA keyboard check is separate; if unavailable record unsupported.

## Geometry acceptance for the actual populated view

After template application, Measure/Arrange, UpdateLayout and dispatcher idle, locate the generated visible `HomePrimaryAction` by AutomationId (not caption). When primary route is available:

1. Exactly one primary, binding CommandParameter reference equals current immutable PrimaryAction, expected Title and CanExecute true.
2. Find nearest containing ScrollContentPresenter in actual visual tree. Do not call BringIntoView, ScrollTo*, or fake clipping.
3. At 100% and normal sizes, verify primary bounds are entirely inside the intersection of ScrollContentPresenter and root content, and offset is zero. Assert actual nonzero size, no horizontal overflow and no competing accent primary. Verify both before and after the long result/details appear. If test changes view state, reset only through an explicit fixture new window, not by scrolling primary into view.
4. For small/high-DPI fallback permit normal vertical scrolling, but require every action reachable, no clipped text/horizontal overflow, cancellation and pending recovery accessible through keyboard. No forced auto-focus or keyboard shortcut bypassing confirmation. Confirm Tab navigation in a visible fixture if runner allows it; otherwise distinguish offscreen result.
5. For actual snapshots, encode the root using RenderTargetBitmap(physicalWidth, physicalHeight, dpiX, dpiY, PixelFormats.Pbgra32) and PngBitmapEncoder. Verify nonempty PNG, dimensions, and actual visible user-facing text. Save private PNGs plus receipt: exact commit/tree, test fixture type, physical/DIP sizes, actual DPI if observed, primary title/bounds/viewport/offset, state and theme; no host/user/path/real device data. Inspect resulting image(s), not just an exit code.

Illustrative geometry predicate (test harness only; must first check same tree and a populated, loaded view):
```csharp
static bool FullyInViewport(FrameworkElement button, FrameworkElement viewport,
    FrameworkElement root)
{
    if (!button.IsVisible || button.ActualWidth <= 0 || button.ActualHeight <= 0)
        return false;
    var target = button.TransformToAncestor(root).TransformBounds(
        new Rect(0, 0, button.ActualWidth, button.ActualHeight));
    var clip = viewport.TransformToAncestor(root).TransformBounds(
        new Rect(0, 0, viewport.ActualWidth, viewport.ActualHeight));
    clip.Intersect(new Rect(0, 0, root.ActualWidth, root.ActualHeight));
    if (clip.IsEmpty || target.IsEmpty) return false;
    const double eps = 0.5;
    return target.Left >= clip.Left - eps && target.Top >= clip.Top - eps
        && target.Right <= clip.Right + eps && target.Bottom <= clip.Bottom + eps;
}
```
Also inspect any intermediate clip ancestors; intersection above is necessary, not sufficient for pixel visibility. For actual DPI, record VisualTreeHelper.GetDpi and rendered pixel dimensions.

## State matrix

- Cold ordinary/Brain entry (single available CTA), observation in progress (global stop and meaningful progress; no normal apply), completed long observation with eligible fix (short summary, primary before detail/trial/links; all full details available via scroll), accepted and declined consent on actual owned fixture, applied result with explicit named old/new readback and separate unmeasured FPS, ContinueAnalyze, no qualified fix -> existing report. Partial data/no safe fix route should preserve accessible report and not loop without explicit repeat when that VM change is implemented.
- Recovery/pending restart overrides new optimization; long recovery explanation and actual recovery/cancel commands remain visible and keyboard accessible. Existing test route and safety policies remain unchanged.
- Verify trial approval as independent link after primary; its exact offer token and description-before-approval remain, no actual native trial.
- Assert every visible route sends the actual immutable command object, no game/foreign app manipulation; no newly written system settings or journal writes except explicitly accepted fixture operations in owned memory backend.

The first source patch validates ordering and preserves the existing MonitorResultPanel subtree; the Windows geometry/PNG fixture remains to be implemented and run in the authorized isolated Windows validation environment.
