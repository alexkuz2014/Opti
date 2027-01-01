using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Opti.App;
using Opti.Tests;
using Opti.ViewModels;
using Opti.ViewportFixture;
using Opti.Workflow.Reports;

namespace Opti.HomeViewportFixture;

public static partial class Program
{
    // Separate actual compact acceptance at the one proven host dimension.
    // Does not qualify the wider matrix, desktop capture, injected keys or real settings.
    private static int RunCompactWorkspace(FixtureApplication app, HomeViewportOwnedScenario scenario,
        string output, ref FixtureStage stage)
    {
        var rows = new List<CompactRow>();
        foreach (bool dark in new[] { false, true })
        {
            stage = FixtureStage.Theme;
            ApplyTheme(app, dark);
            rows.Add(VerifyCompactWorkspaceTheme(app, scenario, output, dark, ref stage));
        }
        stage = FixtureStage.FinalWitness;
        scenario.VerifyReadOnlyAndPopulated();
        app.VerifyProductionStartupNotEntered();
        Require(rows.Count == 2 && rows[0].HomeResult.Sha256 != rows[1].HomeResult.Sha256 &&
            rows[0].HomeExpanded.Sha256 != rows[1].HomeExpanded.Sha256 &&
            rows[0].Analysis.Sha256 != rows[1].Analysis.Sha256, "Compact theme renders missing or identical.");
        stage = FixtureStage.CompactReceipt;
        var expectedFiles = rows.SelectMany(row => new[] { row.HomeResult.File, row.HomeExpanded.File, row.Analysis.File })
            .ToHashSet(StringComparer.Ordinal);
        var actualFiles = Directory.EnumerateFileSystemEntries(output).Select(Path.GetFileName).ToArray();
        Require(expectedFiles.Count == 6 && actualFiles.Length == 6 && actualFiles.All(n => n is not null && expectedFiles.Contains(n)),
            "Unexpected compact diagnostic output file.");
        var receipt = new
        {
            schema = "opti.radical-home-analysis-1044.v1", syntheticOnly = true,
            productionStartupInvoked = false, interceptedFixtureStartupEvents = app.StartupCalls,
            realWindowsSettingsWritten = false, gameFramesMeasured = false, desktopCapture = false,
            fullVisualMatrixQualified = false, qualifiedViewportWidthDips = 1044, qualifiedViewportHeightDips = 709,
            actualWpfKeyboardFocusChecked = true, initialHomeFitsViewport = true, nativeKeyInjectionOrFullUiAutomationTested = false,
            expandedNoScrollClaim = false, ordinaryNoFixRouteQualified = false,
            resourceProjectionSha256 = FixtureResourceProjection.SourceSha256,
            productAssemblySha256 = HashFile(typeof(MainWindow).Assembly.Location),
            viewModelsAssemblySha256 = HashFile(typeof(MainViewModel).Assembly.Location),
            scenarioAssemblySha256 = HashFile(typeof(HomeViewportOwnedScenario).Assembly.Location),
            fixtureAssemblySha256 = HashFile(typeof(Program).Assembly.Location), rows
        };
        using (var report = new FileStream(Path.Combine(output, "receipt.json"), FileMode.CreateNew, FileAccess.Write))
            JsonSerializer.Serialize(report, receipt, new JsonSerializerOptions { WriteIndented = true });
        Console.WriteLine("OPTI_RADICAL_WORKSPACE_WPF_1044_V1=PASS;themes=2;captures=6;syntheticOnly=true;fullMatrix=false");
        return 0;
    }

    private static CompactRow VerifyCompactWorkspaceTheme(FixtureApplication app, HomeViewportOwnedScenario scenario,
        string output, bool dark, ref FixtureStage stage)
    {
        const int width = 1044, height = 709;
        stage = FixtureStage.CompactHome;
        scenario.VerifyReadOnlyAndPopulated();
        var owner = scenario.Main.Session ?? throw new FixtureInvariantException("Expected current synthetic owner.");
        var window = CreateFixtureWindow(scenario, width, height);
        window.ShowActivated = true; // test-only window; actual focus gate below may be unavailable on a hosted runner.
        try
        {
            window.Show();
            Require(window.Content is FrameworkElement, "Compact workspace root unavailable.");
            var root = (FrameworkElement)window.Content;
            Layout(window);
            var facts = ObserveViewport(scenario, window, root, width, height);
            Require(facts.DimensionsMatch && facts.IsOwnedVisibleRoot, "Exact 1044 client or owned visible root unavailable.");
            var main = scenario.Main;
            Require(ReferenceEquals(main.Session, owner), "Synthetic owner changed before compact capture.");
            var primary = One<Button>(root, PrimaryId);
            var hint = One<TextBlock>(root, "HomePrimaryHint");
            Require(Equals(primary.Content, "Улучшить ПК") && hint.Text == "Посмотрите исправления перед применением.",
                "Expected compact immutable primary hint missing.");
            var railViewer = Ancestor<ScrollViewer>(primary) ?? throw new FixtureInvariantException("Home viewport missing.");
            Require(railViewer.VerticalOffset <= Epsilon && railViewer.HorizontalOffset <= Epsilon,
                "Compact Home was not at initial top.");
            VerifyCompactOwner(app, window, root, main, owner, main.Home);
            Require(railViewer.ScrollableHeight <= Epsilon && railViewer.ExtentHeight <= railViewer.ViewportHeight + Epsilon,
                "Initial Home content does not fit its actual viewport.");
            double initialViewportHeight = railViewer.ViewportHeight;
            var homeResult = Inspect(scenario, root, dark, width, height, output, "result");
            VerifyCompactOwner(app, window, root, main, owner, main.Home);
            var list = One<ItemsControl>(root, "BrainResolvedChoices");
            var items = list.Items.Cast<PracticalResolutionCard>().ToArray();
            Require(items.Length == 3 && items.SequenceEqual(main.QuickMonitor.HomeBriefCards),
                "Compact cards are not the current accepted projection.");
            var reading = Descendants(root).OfType<TextBlock>().Single(t => t.Name == "MonitorResultReading" && t.IsVisible);
            Require(reading.Text == main.QuickMonitor.HomeObservationSummary && reading.Text == "Проверка завершена." &&
                main.QuickMonitor.ResultText!.Contains(main.QuickMonitor.BrainObservationText!, StringComparison.Ordinal),
                "Compact accepted summary or full original result missing.");
            var full = One<Expander>(root, "MonitorDetails");
            Require(!full.IsExpanded && Equals(full.Header, "Подробнее") &&
                !string.IsNullOrWhiteSpace(AutomationProperties.GetHelpText(full)) &&
                Descendants(railViewer).OfType<Expander>().Count(e => e.IsVisible) == 1,
                "Home must expose one initially folded disclosure.");
            Require(!Descendants(root).OfType<FrameworkElement>().Any(e => e.IsVisible &&
                AutomationProperties.GetAutomationId(e) == "BrainFullResolutionList"), "Full details visible before disclosure.");
            var hero = One<FrameworkElement>(root, "HomeLaunch");
            var primaryCard = main.Home.PrimaryAction ?? throw new FixtureInvariantException("Expected current Home action.");
            var heroGlyph = Descendants(hero).OfType<TextBlock>().Single(t=>t.IsVisible &&
                ReferenceEquals(t.DataContext,primaryCard) && HasTextPath(t,"StateGlyph"));
            Require(heroGlyph.Text == primaryCard.StateGlyph && Contains(ClipFor(heroGlyph,root),Bounds(heroGlyph,root)),
                "Actual immutable Home neutral state cue missing.");
            Require(IsWithin(primary, hero) && Descendants(hero).OfType<TextBlock>().Any(t => t.IsVisible &&
                ReferenceEquals(t.DataContext, primaryCard) && HasTextPath(t, "Heading") && t.Text == primaryCard.Heading),
                "Actual immutable hero heading missing.");
            var headings = new List<CardHeading>();
            for (int i = 0; i < items.Length; i++)
            {
                var card = items[i];
                var container = list.ItemContainerGenerator.ContainerFromIndex(i) ?? throw new FixtureInvariantException("Brief row unavailable.");
                Require(ReferenceEquals(list.ItemContainerGenerator.ItemFromContainer(container),card), "Brief card identity drifted.");
                var title = BoundCardText(container, card, "Title", card.Title);
                var value = card.BriefObserved ?? throw new FixtureInvariantException("Expected qualified synthetic brief fact.");
                var fact = BoundCardText(container, card, "BriefObserved", value);
                Require(AutomationProperties.GetHelpText(title) == card.CompactNextStep &&
                    Contains(ClipFor(title, root), Bounds(title, root)) && Contains(ClipFor(fact, root), Bounds(fact, root)),
                    "Brief heading or exact observed fact does not fit the initial viewport.");
                Require(!Descendants(container).OfType<TextBlock>().Any(t => t.IsVisible && ReferenceEquals(t.DataContext,card) &&
                    new[] { "Observed", "NextTest", "CheckResult", "Tradeoff", "CompactNextStep" }.Any(path => HasTextPath(t,path))),
                    "Full technical text leaked into initial brief row.");
                headings.Add(new(i,Box.Of(Bounds(title,root)),Box.Of(Bounds(fact,root)),true));
            }
            Require(items.Select(c => c.BriefObserved).SequenceEqual(new[] { "≥90% лимита выделяемой памяти", "≥20 мс", "ЦП ≥40%" }),
                "Expected synthetic typed threshold set missing.");
            Require(Contains(ClipFor(full,root),Bounds(full,root)), "Initial Details disclosure is clipped.");
            stage = FixtureStage.CompactFocus;
            Require(window.Activate() && ReferenceEquals(Keyboard.Focus(primary), primary) && window.IsKeyboardFocusWithin,
                "Actual interactive WPF focus unavailable on this runner.");
            FocusReachable(window,root,primary);
            Require(railViewer.VerticalOffset <= Epsilon, "Home primary needed scrolling after focus.");
            var header = HeaderToggle(full);
            FocusReachable(window,root,header);
            Require(railViewer.VerticalOffset <= Epsilon, "Initial Details needed scrolling to focus.");
            full.IsExpanded = true; Layout(window);
            Require(full.IsExpanded && ReferenceEquals(Keyboard.FocusedElement,header), "Disclosure lost focus.");
            stage = FixtureStage.CompactDetails;
            var detailed = One<ItemsControl>(root,"BrainFullResolutionList");
            var fullCards = detailed.Items.Cast<PracticalResolutionCard>().ToArray();
            Require(fullCards.SequenceEqual(main.QuickMonitor.BrainResolutionCards), "Full original accepted cards missing.");
            int focusedDetails = 0;
            for (int i=0;i<fullCards.Length;i++)
            {
                var card = fullCards[i];
                var container = detailed.ItemContainerGenerator.ContainerFromIndex(i) ?? throw new FixtureInvariantException("Detailed card unavailable.");
                foreach (var (path, value) in new[] { ("Observed", card.Observed), ("NextTest", card.NextTest), ("CheckResult", card.CheckResult), ("Tradeoff", card.Tradeoff) })
                {
                    var detail = BoundCardText(container,card,path,value);
                    FocusReachable(window,root,detail);
                    VerifyCompactOwner(app,window,root,main,owner,main.Home);
                    focusedDetails++;
                }
            }
            Require(focusedDetails == fullCards.Length*4, "Full original detail/focus matrix incomplete.");
            FocusReachable(window, root, primary); railViewer.ScrollToTop(); Layout(window);
            VerifyCompactOwner(app, window, root, main, owner, main.Home);
            var homeExpanded = Inspect(scenario, root, dark, width, height, output, "expanded");
            VerifyCompactOwner(app, window, root, main, owner, main.Home);
            Require(homeExpanded.ScrollExtent > homeResult.ScrollExtent + Epsilon,
                "Expanded details did not add actual scroll extent.");
            scenario.VerifyReadOnlyAndPopulated(); app.VerifyProductionStartupNotEntered();

            stage = FixtureStage.CompactAnalysis;
            RouteNav(main, root, main.Analysis); Layout(window);
            Require(ReferenceEquals(main.CurrentPage, main.Analysis) && ReferenceEquals(main.Session, owner), "Analysis route changed owner.");
            var review = One<Button>(root, "AnalysisPrimaryAction");
            VerifyRadicalAnalysisSurface(root, main, review, true);
            var reviewCard = main.Analysis.AnalysisPrimaryAction ?? throw new FixtureInvariantException("Expected current positive Analysis action.");
            Require(reviewCard.IsReview && reviewCard.Title == "Посмотреть исправления" && Equals(review.Content, reviewCard.Title) &&
                ReferenceEquals(review.Command, main.Analysis.ExecuteAnalysisPrimaryCommand) && ReferenceEquals(review.CommandParameter, reviewCard) &&
                AutomationProperties.GetName(review) == reviewCard.Title && AutomationProperties.GetHelpText(review) == reviewCard.Hint && !string.IsNullOrWhiteSpace(reviewCard.Hint) &&
                review.IsEnabled && review.Command.CanExecute(reviewCard) &&
                ReferenceEquals(review.Style, app.Resources["AccentButton"]) && Ancestor<ScrollViewer>(review) is not null &&
                Descendants(root).OfType<Button>().Count(b => b.IsVisible && ReferenceEquals(b.Style, review.Style)) == 1,
                "Analysis primary review is not the sole actual enabled inline action.");
            Require(Contains(ClipFor(review, root), Bounds(review, root)), "Inline Analysis review outside actual viewport.");
            var reviewBounds = Bounds(review, root); var reviewClip = ClipFor(review, root);
            var center = new Point(reviewBounds.X + reviewBounds.Width / 2, reviewBounds.Y + reviewBounds.Height / 2);
            Require(IsWithin(root.InputHitTest(center) as DependencyObject, review), "Inline review center obscured.");
            FocusReachable(window, root, review);
            VerifyCompactOwner(app, window, root, main, owner, main.Analysis);
            reviewBounds = Bounds(review, root); reviewClip = ClipFor(review, root);
            center = new Point(reviewBounds.X + reviewBounds.Width / 2, reviewBounds.Y + reviewBounds.Height / 2);
            Require(Contains(reviewClip, reviewBounds) && IsWithin(root.InputHitTest(center) as DependencyObject, review),
                "Analysis capture geometry changed after focus.");
            var analysis = SaveCompactAnalysis(root, output, dark, reviewBounds, reviewClip);
            VerifyCompactOwner(app, window, root, main, owner, main.Analysis);

            stage = FixtureStage.CompactOptional;
            var optional = One<Expander>(root, "AnalysisDetails");
            Require(!optional.IsExpanded, "Optional Analysis routes must start collapsed.");
            var optionalHeader = HeaderToggle(optional); FocusReachable(window, root, optionalHeader);
            optional.IsExpanded = true; Layout(window);
            Require(optional.IsExpanded && ReferenceEquals(Keyboard.FocusedElement, optionalHeader) &&
                ReferenceEquals(main.Session, owner) && ReferenceEquals(main.CurrentPage, main.Analysis), "Optional routes lost header focus or owner.");
            var optionalRoutes = One<FrameworkElement>(root, "AnalysisOptionalReviewRoutes");
            Require(IsWithin(optionalRoutes,optional),"Optional review routes outside Details.");
            var measure = Descendants(optionalRoutes).OfType<Button>().Single(b => ReferenceEquals(b.Command, main.Analysis.MeasureBeforeCommand));
            var auto = Descendants(optionalRoutes).OfType<Button>().Single(b => ReferenceEquals(b.Command, main.Analysis.AutoFixCommand));
            Require(measure.IsEnabled && measure.Command.CanExecute(measure.CommandParameter), "Optional manual measure not reachable.");
            FocusReachable(window, root, measure);
            // This actual fixture is an accepted monitoring-review owner, not an ordinary automatic plan.
            Require(!auto.IsEnabled && !auto.Command.CanExecute(auto.CommandParameter) && auto.IsLoaded && auto.IsVisible,
                "Automatic plan unexpectedly enabled for monitoring review.");
            auto.BringIntoView(); Layout(window);
            Require(Contains(ClipFor(auto, root), Bounds(auto, root)), "Disabled optional auto-plan not reachable for reading.");
            FocusReachable(window, root, optionalHeader); optional.IsExpanded = false; Layout(window);
            FocusReachable(window, root, review);

            stage = FixtureStage.CompactReview;
            // Execute only the existing read-only review navigation, not MeasureBefore, AutoFix or Apply.
            Require(ReferenceEquals(main.Session, owner) && ReferenceEquals(main.Analysis.AnalysisPrimaryAction, reviewCard) &&
                ReferenceEquals(review.Command, main.Analysis.ExecuteAnalysisPrimaryCommand) && ReferenceEquals(review.CommandParameter, reviewCard) &&
                review.Command.CanExecute(reviewCard), "Review context drifted.");
            review.Command.Execute(review.CommandParameter); Layout(window);
            Require(ReferenceEquals(main.CurrentPage, main.Strategy) && ReferenceEquals(main.Session, owner), "Primary review did not reach exact Strategy owner.");
            RouteNav(main, root, main.Home); Layout(window);
            scenario.VerifyReadOnlyAndPopulated(); app.VerifyProductionStartupNotEntered();
            Require(ReferenceEquals(main.Session, owner), "Owner changed on return to Home.");
            return new(dark, homeResult, homeExpanded, analysis, headings, initialViewportHeight, 1, focusedDetails,
                true, true, true, true); // actual assertions above only; no fallback to source or simulated output.
        }
        finally { window.Close(); }
    }

    private static void VerifyRadicalAnalysisSurface(FrameworkElement root, MainViewModel main, Button action, bool review)
    {
        var hero = One<FrameworkElement>(root,"AnalysisHero");
        var heading = One<TextBlock>(root,"AnalysisHeading");
        var glyph = One<TextBlock>(root,"AnalysisStateGlyph");
        var summary = One<TextBlock>(root,"AnalysisCurrentSummary");
        var details = One<Expander>(root,"AnalysisDetails");
        var viewer = Ancestor<ScrollViewer>(action) ?? throw new FixtureInvariantException("Inline Analysis viewer unavailable.");
        Require(IsWithin(action,hero) && IsWithin(heading,hero) && IsWithin(summary,hero) &&
            heading.Text == (review ? "Анализ завершён" : "Нет доступных исправлений") &&
            IsWithin(glyph,hero) && glyph.Text == (review ? "\uE721" : "\uE8A5") &&
            AutomationProperties.GetName(glyph) == (review ? "Анализ" : "Отчёт") &&
            Contains(ClipFor(glyph,root),Bounds(glyph,root)) &&
            summary.Text == (main.Analysis.SimpleAnalysisSummary ?? main.Analysis.Summary) &&
            !details.IsExpanded && Equals(details.Header,"Подробнее") && viewer.VerticalOffset <= Epsilon &&
            Descendants(viewer).OfType<Expander>().Count(e=>e.IsVisible)==1 &&
            Contains(ClipFor(action,root),Bounds(action,root)) && Contains(ClipFor(details,root),Bounds(details,root)),
            "Analysis hero or initial disclosure mismatch.");
        Require(!Descendants(root).OfType<FrameworkElement>().Any(e => e.IsVisible &&
            AutomationProperties.GetAutomationId(e) is "AnalysisOptionalReviewRoutes" or "AnalysisReportTools"),
            "Analysis optional/report controls visible before Details.");
        var fact = main.Analysis.SimpleAnalysisFact;
        if (fact is not null)
        {
            var row = One<FrameworkElement>(root,"AnalysisFactRow");
            var text = Descendants(row).OfType<TextBlock>().Single(t=>t.IsVisible && HasTextPath(t,"SimpleAnalysisFact"));
            Require(text.Text==fact && Contains(ClipFor(text,root),Bounds(text,root)) && !summary.Text.Contains(fact,StringComparison.Ordinal),
                "Analysis measured fact missing, clipped or duplicated.");
        }
        else Require(!Descendants(root).OfType<FrameworkElement>().Any(e => e.IsVisible &&
            AutomationProperties.GetAutomationId(e)=="AnalysisFactRow"), "Unknown Analysis fact rendered a row.");
        Require(fact == "C: свободно 62 ГБ (меньше 10%)", "Expected same accepted positive synthetic low-volume fact missing.");
    }

    private static void VerifyCompactOwner(FixtureApplication app, MainWindow window, FrameworkElement root,
        MainViewModel main, object owner, PageViewModel page)
    {
        app.VerifyProductionStartupNotEntered();
        Require(ReferenceEquals(window.Content, root) && ReferenceEquals(root.DataContext, main) &&
            ReferenceEquals(window.DataContext, main) && ReferenceEquals(main.Session, owner) && ReferenceEquals(main.CurrentPage, page) &&
            root.IsLoaded && root.IsVisible && Math.Abs(root.ActualWidth - 1044) <= 1 && Math.Abs(root.ActualHeight - 709) <= 1,
            "Exact compact capture owner or client changed.");
    }

    private static bool HasTextPath(TextBlock block, string path) =>
        block.GetBindingExpression(TextBlock.TextProperty)?.ParentBinding.Path?.Path == path;

    private static TextBlock BoundCardText(DependencyObject expander, PracticalResolutionCard card, string path, string value)
    {
        var matches = Descendants(expander).OfType<TextBlock>().Where(t => ReferenceEquals(t.DataContext, card) && HasTextPath(t, path)).ToArray();
        Require(matches.Length == 1 && matches[0].IsLoaded && matches[0].IsVisible && matches[0].Text == value,
            "Exact original card field unavailable after disclosure.");
        return matches[0];
    }

    private static ToggleButton HeaderToggle(Expander expander)
    {
        var header = Descendants(expander).OfType<ToggleButton>().Single(t => ReferenceEquals(Ancestor<Expander>(t), expander));
        Require(header.IsEnabled && header.IsLoaded && header.IsVisible, "Actual disclosure header unavailable.");
        return header;
    }

    private static void FocusReachable(Window window, FrameworkElement root, FrameworkElement target)
    {
        Require(target.IsLoaded && target.IsVisible && target.IsEnabled && target.Focusable && KeyboardNavigation.GetIsTabStop(target) &&
            target.FocusVisualStyle is not null, "Expected keyboard-reachable actual control.");
        target.BringIntoView(); Layout(window);
        Require(Contains(ClipFor(target, root), Bounds(target, root)), "Actual focused target outside clipped viewport after presentation scroll.");
        Require(ReferenceEquals(Keyboard.Focus(target), target) && ReferenceEquals(Keyboard.FocusedElement, target) &&
            window.IsKeyboardFocusWithin, "Actual owned WPF keyboard focus not reached.");
        Layout(window);
        Require(ReferenceEquals(Keyboard.FocusedElement, target) && Contains(ClipFor(target, root), Bounds(target, root)),
            "Actual keyboard focus or clipped geometry changed after layout.");
    }

    private static void RouteNav(MainViewModel main, FrameworkElement root, PageViewModel page)
    {
        var nav = main.Nav.Single(n => ReferenceEquals(n.Page(), page) && n.IsEnabled);
        var button = Descendants(root).OfType<Button>().Single(b => ReferenceEquals(b.Command, main.NavigateToCommand) &&
            ReferenceEquals(b.CommandParameter, nav) && b.IsLoaded && b.IsVisible);
        Require(button.IsEnabled && button.Command.CanExecute(button.CommandParameter), "Actual bound navigation command unavailable.");
        button.Command.Execute(button.CommandParameter);
    }

    private static Rect ClipFor(FrameworkElement element, FrameworkElement root)
    {
        var clip = new Rect(0, 0, root.ActualWidth, root.ActualHeight);
        for (DependencyObject? node = element; node is Visual v && !ReferenceEquals(node, root); node = VisualTreeHelper.GetParent(node))
        {
            if (v is ScrollContentPresenter presenter) clip.Intersect(Bounds(presenter, root));
            else if (v is FrameworkElement f && f.ClipToBounds) clip.Intersect(Bounds(f, root));
            if (VisualTreeHelper.GetClip(v) is { } geometry)
                clip.Intersect(v.TransformToAncestor(root).TransformBounds(geometry.Bounds));
        }
        return clip;
    }

    private static AnalysisCapture SaveCompactAnalysis(FrameworkElement root, string output, bool dark, Rect primary, Rect clip, bool noFix = false)
    {
        const int w = 1044, h = 709;
        Require(root.IsLoaded && root.IsVisible && Math.Abs(root.ActualWidth-w) <= 1 && Math.Abs(root.ActualHeight-h) <= 1,
            "Analysis root no longer exact compact client.");
        var name = $"analysis-{(dark ? "dark" : "light")}-1044x709-{(noFix ? "nofix" : "review")}.png";
        var path = Path.Combine(output, name);
        var image = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32); image.Render(root);
        var pixels = new byte[checked(w*h*4)]; image.CopyPixels(pixels, checked(w*4), 0);
        var colors = new HashSet<uint>();
        for (int i=0;i<pixels.Length && colors.Count<32;i+=4) colors.Add(BitConverter.ToUInt32(pixels,i));
        Require(colors.Count >= 32, "Analysis render blank.");
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image));
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write)) encoder.Save(stream);
        Require(new FileInfo(path).Length is >4096 and <=16777216, "Analysis PNG size invalid.");
        using (var stream = File.OpenRead(path))
        {
            var decoded = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            Require(decoded.Frames.Count == 1 && decoded.Frames[0].PixelWidth == w && decoded.Frames[0].PixelHeight == h, "Analysis PNG decode invalid.");
        }
        var dpi = VisualTreeHelper.GetDpi(root);
        Require(double.IsFinite(dpi.DpiScaleX) && double.IsFinite(dpi.DpiScaleY) && dpi.DpiScaleX > 0 && dpi.DpiScaleY > 0,
            "Analysis DPI unavailable.");
        return new(name, HashFile(path), w, h, dpi.DpiScaleX, dpi.DpiScaleY, Box.Of(primary), Box.Of(clip));
    }

    private static bool FiniteBox(Rect box) => !box.IsEmpty && box.Width > 0 && box.Height > 0 &&
        double.IsFinite(box.X) && double.IsFinite(box.Y) && double.IsFinite(box.Width) && double.IsFinite(box.Height);

    private sealed record CardHeading(int Index, Box HeadingBounds, Box FactBounds, bool InitialVisible);
    private sealed record AnalysisCapture(string File, string Sha256, int Width, int Height,
        double ActualDpiScaleX, double ActualDpiScaleY, Box PrimaryBounds, Box EffectiveClip);
    private sealed record CompactRow(bool Dark, Capture HomeResult, Capture HomeExpanded, AnalysisCapture Analysis,
        IReadOnlyList<CardHeading> Headings, double InitialViewportHeight, int FocusedHeaders, int FocusedDetails,
        bool AnalysisPrimaryFocused, bool OptionalMeasureFocused, bool OptionalAutoFixDisabled, bool PrimaryReviewRouteReached);
}
