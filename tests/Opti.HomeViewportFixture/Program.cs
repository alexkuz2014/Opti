using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Markup;
using Opti.ViewportFixture;
using System.Windows.Threading;
using Opti.App;
using OptiApplication = Opti.App.App;
using Opti.Tests;
using Opti.ViewModels;

namespace Opti.HomeViewportFixture;

/// <summary>Native Windows test-only fixture. Not a shipping Opti flag and never
/// starts Opti.App.OnStartup or real WindowsAppServices. Intentional synthetic run only.</summary>
public static partial class Program
{
    private const double Epsilon = 0.75;
    private const string PrimaryId = "HomePrimaryAction";

    [STAThread]
    public static int Main(string[] args)
    {
        // These are isolated test entry points, never product command-line modes.
        bool full = args is ["--synthetic-fixture-only"];
        bool preflight = args is ["--synthetic-host-viewport-preflight"];
        bool lower = args is ["--synthetic-fixture-only-1044"];
        bool compact = args is ["--synthetic-radical-workspace-1044"];
        bool noFixAnalysis = args is ["--synthetic-radical-analysis-nofix-1044"];
        bool? storageCritical = args is ["--synthetic-storage-critical-1044"] ? true :
            args is ["--synthetic-storage-important-1044"] ? false : null;
        if (!OperatingSystem.IsWindows() || !(full || preflight || lower || compact || noFixAnalysis || storageCritical.HasValue))
            return 2;
        FixtureStage stage = FixtureStage.Output;
        try
        {
            var output = Path.Combine(AppContext.BaseDirectory, storageCritical is bool critical ?
                (critical ? "storage-critical-results-1044" : "storage-important-results-1044") : noFixAnalysis ? "radical-analysis-nofix-results-1044" : compact ? "radical-workspace-results-1044" :
                preflight ? "home-viewport-preflight-results" : lower ? "home-viewport-results-1044" : "home-viewport-results");
            if (Directory.Exists(output))
                throw new InvalidOperationException("Use a fresh build output for this test-only capture.");
            Directory.CreateDirectory(output);

            // WPF's Application constructor schedules virtual OnStartup on the Dispatcher
            // even without Application.Run. Use a test-only derived application that
            // deliberately intercepts startup and exit, never production service startup.
            stage = FixtureStage.StartupShell;
            var app = new FixtureApplication();
            stage = FixtureStage.ResourceProjection;
            string projection = FixtureResourceProjection.Read(typeof(Program).Assembly);
            stage = FixtureStage.ResourceLoad;
            app.Resources = XamlReader.Parse(projection, new ParserContext
            {
                BaseUri = new Uri(FixtureResourceProjection.PackBase, UriKind.Absolute)
            }) as ResourceDictionary ?? throw new FixtureInvariantException("Projected resource dictionary missing.");
            Require(app.Resources.Count == FixtureResourceProjection.ResourceCount && app.Resources.Contains("AccentButton") &&
                app.Resources.Contains("StrToVis") && app.Resources.Contains("OptiWorkspaceBrush"), "Projected resource dictionary incomplete.");
            stage = FixtureStage.StartupGuard;
            Require(app.StartupUri is null, "Fixture must not inherit automatic StartupUri navigation.");
            app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            if (noFixAnalysis)
                return RunAnalysisNoFixWorkspace(app, output, ref stage);
            stage = FixtureStage.SyntheticOwner;
            using var scenario = WaitOnSta(HomeViewportOwnedScenario.CreateAsync(storageCritical).WaitAsync(TimeSpan.FromSeconds(20)));
            stage = FixtureStage.StartupWitness;
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
            app.VerifyProductionStartupNotEntered();
            if (storageCritical is bool expectedCritical)
                return RunStorageSeverity(app, scenario, output, expectedCritical, ref stage);
            if (preflight)
                return RunHostViewportPreflight(app, scenario, output, ref stage);
            if (compact)
                return RunCompactWorkspace(app, scenario, output, ref stage);
            var captures = new List<Capture>();
            foreach (bool dark in new[] { false, true })
            {
                stage = FixtureStage.Theme;
                ApplyTheme(app, dark);
                foreach ((int width, int height) in lower ? new[] { (1044, 709) } : new[] { (1164, 709), (1366, 768) })
                    captures.AddRange(Render(scenario, output, dark, width, height, recordLayoutDiagnostic: full, ref stage));
            }
            stage = FixtureStage.FinalWitness;
            scenario.VerifyReadOnlyAndPopulated();
            app.VerifyProductionStartupNotEntered();
            Require(captures.Count == (lower ? 4 : 8), "Incomplete viewport/theme/state matrix.");
            foreach (var light in captures.Where(c => !c.Dark))
            {
                var dark = captures.Single(c => c.Dark && c.Width == light.Width
                    && c.Height == light.Height && c.State == light.State);
                Require(dark.Sha256 != light.Sha256 && dark.PrimaryBackground != light.PrimaryBackground,
                    "Light/dark fixture rendering failed to produce distinct actual theme pixels and CTA brush.");
            }
            stage = FixtureStage.Receipt;
            var receipt = new
            {
                schema = lower ? "opti.home-populated-wpf-fixture.1044.v1" : "opti.home-populated-wpf-fixture.v1",
                syntheticOnly = true,
                productionStartupInvoked = false,
                interceptedFixtureStartupEvents = app.StartupCalls,
                realWindowsSettingsWritten = false,
                gameFramesMeasured = false,
                keyboardUiAutomationTested = false,
                layout = "Actual shown WPF content root, client DIPs, RenderTargetBitmap output at 96dpi; not desktop capture.",
                themeMode = "Explicit WPF Light/Dark plus exact source palette; no OS theme changes.",
                resourceProjectionSha256 = FixtureResourceProjection.SourceSha256,
                resourceProjectionCount = FixtureResourceProjection.ResourceCount,
                resourceProjectionMode = FixtureResourceProjection.Mode,
                productAssemblySha256 = HashFile(typeof(MainWindow).Assembly.Location),
                viewModelsAssemblySha256 = HashFile(typeof(MainViewModel).Assembly.Location),
                scenarioAssemblySha256 = HashFile(typeof(HomeViewportOwnedScenario).Assembly.Location),
                fixtureAssemblySha256 = HashFile(typeof(Program).Assembly.Location),
                captures
            };
            using (var report = new FileStream(Path.Combine(output, "receipt.json"), FileMode.CreateNew, FileAccess.Write))
            {
                var options = new JsonSerializerOptions { WriteIndented = true };
                if (lower)
                {
                    var lowerReceipt = JsonSerializer.SerializeToNode(receipt)!.AsObject();
                    lowerReceipt["fullVisualMatrixQualified"] = false;
                    lowerReceipt["qualifiedViewportWidthDips"] = 1044;
                    lowerReceipt["qualifiedViewportHeightDips"] = 709;
                    JsonSerializer.Serialize(report, lowerReceipt, options);
                }
                else JsonSerializer.Serialize(report, receipt, options); // Original exact schema/keys unchanged.
            }
            if (lower)
                Console.WriteLine("OPTI_POPULATED_HOME_WPF_1044_V1=PASS;captures=4;syntheticOnly=true;fullMatrix=false");
            else
                Console.WriteLine("OPTI_POPULATED_HOME_WPF_V1=PASS;captures=" + captures.Count + ";syntheticOnly=true");
            return 0;
        }
        catch (Exception ex)
        {
            // Fixed synthetic test data only. Do not copy exception paths or host usernames to public output.
            string marker = storageCritical.HasValue ? "OPTI_STORAGE_SEVERITY_WPF_1044_V1" : noFixAnalysis ? "OPTI_ANALYSIS_NOFIX_1044_V1" : compact ? "OPTI_COMPACT_WORKSPACE_WPF_1044_V1" :
                preflight ? "OPTI_HOME_VIEWPORT_PREFLIGHT_V1" : lower ? "OPTI_POPULATED_HOME_WPF_1044_V1" : "OPTI_POPULATED_HOME_WPF_V1";
            Console.Error.WriteLine(marker + "=FAIL;" + FixtureResourceProjection.Kind(ex) + ";stage=" + stage);
            return 1;
        }
    }

    private sealed class FixtureApplication : OptiApplication
    {
        public int StartupCalls { get; private set; }

        protected override void OnStartup(StartupEventArgs e)
        {
            // Intentionally suppress Opti.App.App.OnStartup. WPF calls this
            // override from the constructor's scheduled Dispatcher callback.
            StartupCalls++;
        }

        protected override void OnExit(ExitEventArgs e)
        {
            // Fixture owns its fake services/windows and disposes them explicitly.
            // Never execute the production App.OnExit implementation either.
        }

        public void VerifyProductionStartupNotEntered()
        {
            Require(StartupCalls == 1, "Fixture must intercept exactly one WPF startup callback.");
            foreach (string fieldName in new[] { "_services", "_vm", "_guiInstance", "_powerNotifications" })
            {
                var field = typeof(OptiApplication).GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
                Require(field is not null && field.GetValue(this) is null,
                    "Production application service field missing or initialized; stop fixture.");
            }
            var devShare = typeof(OptiApplication).GetField("_devShare", BindingFlags.Instance | BindingFlags.NonPublic);
            Require(devShare is null || devShare.GetValue(this) is null,
                "Production DEV report startup was entered; stop fixture.");
        }
    }

    private static T WaitOnSta<T>(Task<T> task)
    {
        if (!task.IsCompleted)
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            var frame = new DispatcherFrame();
            _ = task.ContinueWith(_ => dispatcher.BeginInvoke(DispatcherPriority.Send,
                new Action(() => frame.Continue = false)), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            Dispatcher.PushFrame(frame);
        }
        return task.GetAwaiter().GetResult();
    }

    private static void ApplyTheme(OptiApplication app, bool dark)
    {
        app.ThemeMode = dark ? ThemeMode.Dark : ThemeMode.Light;
        using var source = typeof(Program).Assembly.GetManifestResourceStream("Opti.HomeViewportFixture.BrandThemeSource")
            ?? throw new FixtureInvariantException("Brand palette source unavailable.");
        using var reader = new StreamReader(source);
        string text = reader.ReadToEnd();
        var rows = Regex.Matches(text, """Paint\("(?<key>[A-Za-z0-9]+)",\s*"(?<light>#[0-9A-Fa-f]{6})",\s*"(?<dark>#[0-9A-Fa-f]{6})",""");
        Require(rows.Count >= 20, "Brand palette is incomplete; update fixture for actual product theme implementation.");
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match row in rows)
        {
            string key = row.Groups["key"].Value;
            Require(keys.Add(key), "Duplicate brand palette key.");
            Color color = (Color)ColorConverter.ConvertFromString(row.Groups[dark ? "dark" : "light"].Value);
            // Production ApplyBrandTheme updates the same brushes used by converters.
            if (app.Resources[key] is SolidColorBrush existing && !existing.IsFrozen)
                existing.Color = color;
            else app.Resources[key] = new SolidColorBrush(color);
        }
        Require(keys.Contains("AccentFillColorDefaultBrush") && keys.Contains("OptiWorkspaceBrush")
            && keys.Contains("TextOnAccentFillColorPrimaryBrush"), "Essential product palette keys missing.");
    }

    // Shared exact window construction: preflight measures the same shown root as visual qualification.
    private static MainWindow CreateFixtureWindow(HomeViewportOwnedScenario scenario, int width, int height) => new()
    {
        DataContext = scenario.Main,
        WindowStyle = WindowStyle.None,
        ResizeMode = ResizeMode.NoResize,
        WindowStartupLocation = WindowStartupLocation.Manual,
        Left = 0, Top = 0,
        Width = width, Height = height,
        ShowActivated = false, ShowInTaskbar = false
    };

    private static HomeLayoutFacts ObserveViewport(HomeViewportOwnedScenario scenario, MainWindow window,
        FrameworkElement root, int width, int height)
    {
        var dpi = VisualTreeHelper.GetDpi(root);
        return HomeLayoutFacts.From(width, height, root.ActualWidth, root.ActualHeight,
            window.ActualWidth, window.ActualHeight, dpi.DpiScaleX, dpi.DpiScaleY,
            root.IsLoaded, root.IsVisible, ReferenceEquals(root.DataContext, scenario.Main),
            ReferenceEquals(window.DataContext, scenario.Main), ReferenceEquals(window.Content, root));
    }

    private static int RunHostViewportPreflight(FixtureApplication app, HomeViewportOwnedScenario scenario,
        string output, ref FixtureStage stage)
    {
        var rows = new List<HostViewportProbe>();
        foreach (bool dark in new[] { false, true })
        {
            stage = FixtureStage.Theme;
            ApplyTheme(app, dark);
            foreach ((int width, int height) in HostViewportProbe.RequestedCases())
            {
                stage = FixtureStage.HomeOwner;
                scenario.VerifyReadOnlyAndPopulated();
                app.VerifyProductionStartupNotEntered();
                stage = FixtureStage.HomeWindow;
                var window = CreateFixtureWindow(scenario, width, height);
                try
                {
                    stage = FixtureStage.HomeShow;
                    window.Show();
                    Require(window.Content is FrameworkElement, "WPF root missing.");
                    var root = (FrameworkElement)window.Content;
                    stage = FixtureStage.HomeLayout;
                    Layout(window);
                    var facts = ObserveViewport(scenario, window, root, width, height);
                    scenario.VerifyReadOnlyAndPopulated();
                    app.VerifyProductionStartupNotEntered();
                    // A change during the bracket invalidates the probe: never report stale geometry.
                    Require(ObserveViewport(scenario, window, root, width, height) == facts,
                        "Viewport preflight observation changed during owner bracket.");
                    rows.Add(HostViewportProbe.From(dark, facts));
                }
                finally { window.Close(); }
            }
        }
        stage = FixtureStage.FinalWitness;
        scenario.VerifyReadOnlyAndPopulated();
        app.VerifyProductionStartupNotEntered();
        var summary = HostViewportProbe.Summarize(rows);
        stage = FixtureStage.Receipt;
        var receipt = new
        {
            schema = "opti.home-host-viewport-preflight.v1", syntheticOnly = true,
            productionStartupInvoked = false, realWindowsSettingsWritten = false, desktopCapture = false,
            viewportGeometryQualified = false, fullVisualMatrixQualified = false,
            resourceProjectionSha256 = FixtureResourceProjection.SourceSha256,
            rows, summary
        };
        using (var report = new FileStream(Path.Combine(output, "receipt.json"), FileMode.CreateNew, FileAccess.Write))
            JsonSerializer.Serialize(report, receipt, new JsonSerializerOptions { WriteIndented = true });
        // Capability availability is not a visual PASS. A clamped full matrix has its own typed unavailable exit.
        Console.WriteLine("OPTI_HOME_VIEWPORT_PREFLIGHT_V1=" + (summary.FullMatrixAvailable ? "AVAILABLE" : "UNAVAILABLE") +
            ";measurements=" + rows.Count + ";fullMatrixAvailable=" + (summary.FullMatrixAvailable ? "true" : "false") +
            ";lower1044Available=" + (summary.Lower1044Available ? "true" : "false") + ";geometryQualified=false;syntheticOnly=true");
        return summary.FullMatrixAvailable ? 0 : 2;
    }

    private static List<Capture> Render(HomeViewportOwnedScenario scenario, string output,
        bool dark, int width, int height, bool recordLayoutDiagnostic, ref FixtureStage stage)
    {
        stage = FixtureStage.HomeOwner;
        scenario.VerifyReadOnlyAndPopulated();
        stage = FixtureStage.HomeWindow;
        var window = CreateFixtureWindow(scenario, width, height);
        try
        {
            // Fixture intentionally uses client-area dimensions without OS chrome.
            // This is a real shown WPF view on the isolated Windows runner, not a hidden empty DataContext measure.
            stage = FixtureStage.HomeShow;
            window.Show();
            Require(window.Content is FrameworkElement, "WPF root missing.");
            var root = (FrameworkElement)window.Content;
            stage = FixtureStage.HomeLayout;
            Layout(window);
            var facts = ObserveViewport(scenario, window, root, width, height);
            if (facts.FailureStage is { } failure)
            {
                stage = failure;
                if (recordLayoutDiagnostic)
                    TryWriteHomeLayoutDiagnostic(scenario, window, root, dark, facts, failure);
            }
            // Same original predicates, frozen before the diagnostic render so a failed
            // invariant cannot become PASS as a consequence of collecting evidence.
            Require(facts.DimensionsMatch, "Requested actual client DIP dimensions unavailable on this Windows runner.");
            Require(facts.RootLoaded && facts.RootVisible, "Actual WPF client root not loaded/visible.");
            Require(facts.RootSameOwner, "Actual MainWindow DataContext was replaced.");

            stage = FixtureStage.HomeResult;
            var normal = Inspect(scenario, root, dark, width, height, output, "result");
            stage = FixtureStage.HomeExpand;
            var detail = One<Expander>(root, "MonitorDetails");
            Require(!detail.IsExpanded,"Real Home disclosure not initially folded.");
            detail.IsExpanded = true; // presentation-only; never invokes a product action or scroll command
            Layout(window);
            stage = FixtureStage.HomeExpanded;
            var expanded = Inspect(scenario, root, dark, width, height, output, "expanded");
            Require(detail.IsExpanded &&
                expanded.ScrollExtent > normal.ScrollExtent + Epsilon,
                "Expanded real evidence did not actually increase the laid-out scroll extent.");
            scenario.VerifyReadOnlyAndPopulated();
            return [normal, expanded];
        }
        finally { window.Close(); }
    }

    // Only the three original HomeLayout failures can request this diagnostic.
    // Never capture the desktop, a different owner, hidden root or arbitrary event text.
    private static void TryWriteHomeLayoutDiagnostic(HomeViewportOwnedScenario scenario, MainWindow window,
        FrameworkElement root, bool dark, HomeLayoutFacts facts, FixtureStage failure)
    {
        try
        {
            if (facts.FailureStage != failure || Application.Current is not FixtureApplication app ||
                !facts.WindowSameOwner || !facts.RootSameContent || !ReferenceEquals(window.Content, root) ||
                !ReferenceEquals(window.DataContext, scenario.Main)) return;
            scenario.VerifyReadOnlyAndPopulated();
            app.VerifyProductionStartupNotEntered();
            var destination = Path.Combine(AppContext.BaseDirectory, "home-layout-diagnostic");
            if (Directory.Exists(destination)) return;
            Box? ctaBounds = null;
            Button? observedCta = null;
            HomeViewModel.PrimaryActionCard? observedCard = null;
            byte[]? png = null;
            int? pngWidth = null, pngHeight = null;
            string? pngSha256 = null;
            // Revalidate live exact root/owner/visibility immediately before rendering.
            // No new UI route, no focus change and no user/environment/desktop capture.
            bool safeRoot = facts.IsOwnedVisibleRoot && root.IsLoaded && root.IsVisible &&
                ReferenceEquals(window.Content, root) && ReferenceEquals(root.DataContext, scenario.Main) &&
                ReferenceEquals(window.DataContext, scenario.Main);
            if (safeRoot && facts.CanCapture && root.ActualWidth == facts.RootWidth && root.ActualHeight == facts.RootHeight)
            {
                try
                {
                    var matches = Descendants(root).OfType<Button>().Where(b => b.IsLoaded && b.IsVisible &&
                        AutomationProperties.GetAutomationId(b) == PrimaryId).ToArray();
                    var currentCard = scenario.Main.Home.PrimaryAction;
                    if (matches.Length == 1 && currentCard is not null &&
                        ReferenceEquals(matches[0].Command, scenario.Main.Home.ExecutePrimaryCommand) &&
                        ReferenceEquals(matches[0].CommandParameter, currentCard) && Equals(matches[0].Content, currentCard.Title))
                    {
                        var candidate = Bounds(matches[0], root);
                        if (!candidate.IsEmpty && double.IsFinite(candidate.X) && double.IsFinite(candidate.Y) &&
                            double.IsFinite(candidate.Width) && double.IsFinite(candidate.Height) &&
                            Math.Abs(candidate.X) <= 4096 && Math.Abs(candidate.Y) <= 4096 &&
                            candidate.Width is > 0 and <= 4096 && candidate.Height is > 0 and <= 4096)
                        {
                            ctaBounds = Box.Of(candidate); observedCta = matches[0]; observedCard = currentCard;
                        }
                    }
                    int w = checked((int)Math.Ceiling(facts.RootWidth!.Value));
                    int h = checked((int)Math.Ceiling(facts.RootHeight!.Value));
                    var image = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
                    image.Render(root);
                    var pixels = new byte[checked(w * h * 4)];
                    image.CopyPixels(pixels, checked(w * 4), 0);
                    var colors = new HashSet<uint>();
                    for (int i = 0; i < pixels.Length && colors.Count < 32; i += 4)
                        colors.Add(BitConverter.ToUInt32(pixels, i));
                    if (colors.Count >= 32)
                    {
                        var encoder = new PngBitmapEncoder();
                        encoder.Frames.Add(BitmapFrame.Create(image));
                        using var memory = new MemoryStream();
                        encoder.Save(memory);
                        if (memory.Length is > 4096 and <= 16777216)
                        {
                            memory.Position = 0;
                            var decoded = new PngBitmapDecoder(memory, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                            if (decoded.Frames.Count == 1 && decoded.Frames[0].PixelWidth == w && decoded.Frames[0].PixelHeight == h)
                            {
                                scenario.VerifyReadOnlyAndPopulated();
                                app.VerifyProductionStartupNotEntered();
                                if (ReferenceEquals(window.Content, root) && ReferenceEquals(root.DataContext, scenario.Main) &&
                                    ReferenceEquals(window.DataContext, scenario.Main) && root.IsLoaded && root.IsVisible)
                                {
                                    var candidatePng = memory.ToArray();
                                    string candidateSha = Convert.ToHexString(SHA256.HashData(candidatePng)).ToLowerInvariant();
                                    png = candidatePng; pngWidth = w; pngHeight = h; pngSha256 = candidateSha;
                                }
                            }
                        }
                    }
                }
                catch { /* Optional image unavailable. The fixed numeric failure still matters. */ }
            }
            // Independently ensure errors during the optional capture cannot leak a receipt
            // after loss of synthetic-only lifecycle/ownership proof.
            scenario.VerifyReadOnlyAndPopulated();
            app.VerifyProductionStartupNotEntered();
            if (!ReferenceEquals(window.Content, root) || !ReferenceEquals(window.DataContext, scenario.Main) ||
                ReferenceEquals(root.DataContext, scenario.Main) != facts.RootSameOwner ||
                root.IsLoaded != facts.RootLoaded || root.IsVisible != facts.RootVisible) return;
            if (!facts.IsOwnedVisibleRoot || root.ActualWidth != facts.RootWidth || root.ActualHeight != facts.RootHeight)
            { png = null; pngWidth = null; pngHeight = null; pngSha256 = null; ctaBounds = null; }
            if (ctaBounds is not null && (observedCta is null || observedCard is null ||
                !ReferenceEquals(scenario.Main.Home.PrimaryAction, observedCard) || !observedCta.IsLoaded || !observedCta.IsVisible ||
                !IsWithin(observedCta, root) || !ReferenceEquals(observedCta.Command, scenario.Main.Home.ExecutePrimaryCommand) ||
                !ReferenceEquals(observedCta.CommandParameter, observedCard) || !Equals(observedCta.Content, observedCard.Title)))
                ctaBounds = null;
            var diagnostic = new
            {
                schema = "opti.home-layout-diagnostic.v1", syntheticOnly = true,
                productionStartupInvoked = false, realWindowsSettingsWritten = false, gameFramesMeasured = false,
                desktopCapture = false, failureStage = failure.ToString(), dark,
                requestedWidth = facts.RequestedWidth, requestedHeight = facts.RequestedHeight,
                rootWidth = facts.RootWidth, rootHeight = facts.RootHeight,
                windowWidth = facts.WindowWidth, windowHeight = facts.WindowHeight,
                dpiScaleX = facts.DpiScaleX, dpiScaleY = facts.DpiScaleY,
                dimensionsMatch = facts.DimensionsMatch, rootLoaded = facts.RootLoaded, rootVisible = facts.RootVisible,
                rootSameOwner = facts.RootSameOwner, windowSameOwner = facts.WindowSameOwner, rootSameContent = facts.RootSameContent,
                ctaBounds, pngWidth, pngHeight, pngSha256
            };
            Directory.CreateDirectory(destination);
            if (png is not null)
            {
                using var imageFile = new FileStream(Path.Combine(destination, "diagnostic.png"), FileMode.CreateNew, FileAccess.Write);
                imageFile.Write(png);
            }
            using var receiptFile = new FileStream(Path.Combine(destination, "diagnostic.json"), FileMode.CreateNew, FileAccess.Write);
            JsonSerializer.Serialize(receiptFile, diagnostic);
        }
        catch { /* Diagnostic failure never replaces or downgrades the original failing invariant. */ }
    }

    private static void Layout(Window window)
    {
        window.ApplyTemplate();
        window.UpdateLayout();
        window.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
        window.UpdateLayout();
    }

    private static Capture Inspect(HomeViewportOwnedScenario scenario, FrameworkElement root, bool dark,
        int width, int height, string output, string state)
    {
        var primary = One<Button>(root, PrimaryId);
        var allHomeAccentButtons = Descendants(root).OfType<Button>()
            .Count(b => b.IsVisible && ReferenceEquals(b.Style, primary.Style));
        Require(allHomeAccentButtons == 1, "Duplicate visible Home primary style.");
        var card = scenario.Main.Home.PrimaryAction ?? throw new FixtureInvariantException("Current primary card absent.");
        Require(primary.IsLoaded && primary.IsVisible && primary.IsEnabled &&
            ReferenceEquals(primary.Command, scenario.Main.Home.ExecutePrimaryCommand) &&
            ReferenceEquals(primary.CommandParameter, card) &&
            Equals(primary.Content, card.Title) &&
            primary.Command.CanExecute(primary.CommandParameter), "Primary action/token was hidden, disabled or changed.");
        var viewer = Ancestor<ScrollViewer>(primary) ?? throw new FixtureInvariantException("Home scroll viewer missing.");
        var viewport = Ancestor<ScrollContentPresenter>(primary) ?? throw new FixtureInvariantException("Home actual scroll viewport missing.");
        Require(viewer.VerticalOffset <= Epsilon && viewer.HorizontalOffset <= Epsilon,
            "Primary action was reached only after scrolling.");
        var box = Bounds(primary, root);
        var viewportBox = Bounds(viewport, root);
        var clip = viewportBox;
        clip.Intersect(new Rect(0, 0, root.ActualWidth, root.ActualHeight));
        for (DependencyObject? node = primary; node is Visual v && !ReferenceEquals(node, root);
            node = VisualTreeHelper.GetParent(node))
        {
            if (v is FrameworkElement element && element.ClipToBounds)
                clip.Intersect(Bounds(element, root));
            if (VisualTreeHelper.GetClip(v) is { } geometry)
                clip.Intersect(v.TransformToAncestor(root).TransformBounds(geometry.Bounds));
        }
        Require(Contains(clip, box), "Primary action is outside the actual clipped Home viewport at initial scroll offset.");
        var center = new Point(box.Left + box.Width / 2, box.Top + box.Height / 2);
        Require(IsWithin(root.InputHitTest(center) as DependencyObject, primary),
            "Primary action center is obscured by another interactive visual.");
        Require(viewer.ScrollableWidth <= Epsilon, "Unexpected horizontal overflow in Home viewport.");
        var summary = One<TextBlock>(root, "HomePrimaryHint");
        Require(!string.IsNullOrWhiteSpace(summary.Text) && summary.IsVisible &&
            Contains(clip, Bounds(summary, root)), "Current result/next step summary is not fully visible.");
        var result = One<FrameworkElement>(root, "MonitorResult");
        Require(Bounds(result, root).Top >= box.Bottom - Epsilon, "Variable result is still laid out above the primary.");
        var list = One<ItemsControl>(root, "BrainResolvedChoices");
        Require(list.Items.Count == scenario.Main.QuickMonitor.HomeBriefCards.Count && list.Items.Count == 3,
            "Visual evidence cards do not match actual accepted VM data.");

        Require(primary.Background is SolidColorBrush && primary.Foreground is SolidColorBrush,
            "Actual CTA theme brushes unavailable.");
        var actualBackground = ((SolidColorBrush)primary.Background).Color;
        var actualForeground = ((SolidColorBrush)primary.Foreground).Color;
        Require(Application.Current.Resources["AccentFillColorDefaultBrush"] is SolidColorBrush expectedBackground
            && expectedBackground.Color == actualBackground &&
            Application.Current.Resources["TextOnAccentFillColorPrimaryBrush"] is SolidColorBrush expectedForeground
            && expectedForeground.Color == actualForeground, "Actual CTA did not consume the product theme brushes.");
        var dpi = VisualTreeHelper.GetDpi(root);
        Require(double.IsFinite(dpi.DpiScaleX) && double.IsFinite(dpi.DpiScaleY)
            && dpi.DpiScaleX > 0 && dpi.DpiScaleY > 0, "Invalid actual visual DPI.");
        var name = $"home-{(dark ? "dark" : "light")}-{width}x{height}-{state}.png";
        string destination = Path.Combine(output, name);
        var image = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        image.Render(root);
        Require(image.PixelWidth == width && image.PixelHeight == height, "Unexpected bitmap dimensions.");
        // A geometry check with a blank picture is not visual evidence.
        var pixels = new byte[checked(width * height * 4)];
        image.CopyPixels(pixels, checked(width * 4), 0);
        var colors = new HashSet<uint>();
        for (int i = 0; i < pixels.Length && colors.Count < 32; i += 4)
            colors.Add(BitConverter.ToUInt32(pixels, i));
        Require(colors.Count >= 32, "Rendered WPF image is blank or unreasonably uniform.");
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using (var stream = new FileStream(destination, FileMode.CreateNew, FileAccess.Write)) encoder.Save(stream);
        Require(new FileInfo(destination).Length > 4096, "Rendered PNG is unexpectedly small.");
        using (var stream = File.OpenRead(destination))
        {
            var decoded = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            Require(decoded.Frames.Count == 1 && decoded.Frames[0].PixelWidth == width
                && decoded.Frames[0].PixelHeight == height, "Saved PNG dimensions could not be verified.");
        }
        return new Capture(name, HashFile(destination), state, dark, width, height, dpi.DpiScaleX, dpi.DpiScaleY,
            card.Title, list.Items.Count, Box.Of(box), Box.Of(viewportBox), Box.Of(clip), viewer.VerticalOffset,
            viewer.HorizontalOffset, viewer.ExtentHeight, root.IsLoaded && root.IsVisible,
            actualBackground.ToString(), actualForeground.ToString(), true);
    }

    private static T One<T>(DependencyObject root, string id, bool descendantOfId = false) where T : FrameworkElement
    {
        var matches = Descendants(root).OfType<FrameworkElement>()
            .Where(e => AutomationProperties.GetAutomationId(e) == id && e.IsVisible).ToArray();
        Require(matches.Length == 1, "Expected exactly one actual visual automation id: " + id);
        if (!descendantOfId)
            return matches[0] as T ?? throw new FixtureInvariantException("Unexpected control type: " + id);
        var children = Descendants(matches[0]).OfType<T>().Where(e => e.IsVisible).ToArray();
        Require(children.Length == 1, "Unexpected descendant control count: " + id);
        return children[0];
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        yield return root;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in Descendants(VisualTreeHelper.GetChild(root, i))) yield return child;
    }

    private static T? Ancestor<T>(DependencyObject node) where T : DependencyObject
    {
        for (var p = VisualTreeHelper.GetParent(node); p is not null; p = VisualTreeHelper.GetParent(p))
            if (p is T match) return match;
        return null;
    }

    private static bool IsWithin(DependencyObject? node, DependencyObject ancestor)
    {
        for (var p = node; p is not null; p = p switch
        {
            Visual or System.Windows.Media.Media3D.Visual3D => VisualTreeHelper.GetParent(p),
            FrameworkContentElement content => content.Parent,
            ContentElement content => ContentOperations.GetParent(content),
            _ => LogicalTreeHelper.GetParent(p)
        })
            if (ReferenceEquals(p, ancestor)) return true;
        return false;
    }

    private static Rect Bounds(FrameworkElement element, FrameworkElement root) =>
        ReferenceEquals(element, root) ? new Rect(0, 0, root.ActualWidth, root.ActualHeight)
        : element.TransformToAncestor(root).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));

    private static bool Contains(Rect clip, Rect target) => !clip.IsEmpty && !target.IsEmpty &&
        target.Width > 0 && target.Height > 0 && target.Left >= clip.Left - Epsilon &&
        target.Top >= clip.Top - Epsilon && target.Right <= clip.Right + Epsilon &&
        target.Bottom <= clip.Bottom + Epsilon;

    private static string HashFile(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
    private static void Require(bool condition, string message)
    { if (!condition) throw new FixtureInvariantException(message); }
    private sealed class FixtureInvariantException(string message) : Exception(message);
    private sealed record Box(double X, double Y, double Width, double Height)
    { internal static Box Of(Rect rect) => new(rect.X, rect.Y, rect.Width, rect.Height); }
    private sealed record Capture(string File, string Sha256, string State, bool Dark, int Width, int Height,
        double ActualDpiScaleX, double ActualDpiScaleY, string PrimaryTitle, int Cards, Box PrimaryBounds,
        Box ViewportBounds, Box EffectiveClip, double VerticalOffset, double HorizontalOffset, double ScrollExtent,
        bool RootLoadedAndVisible, string PrimaryBackground, string PrimaryForeground, bool PrimaryCenterHitTest);
}
