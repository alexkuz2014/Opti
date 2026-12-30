using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Markup;
using Opti.ViewportFixture;
using System.Windows.Threading;
using Opti.App;
using OptiApplication = Opti.App.App;
using Opti.Tests;
using Opti.ViewModels;

namespace Opti.SidebarViewportFixture;

/// <summary>Separate synthetic Windows fixture; no product startup, services or new shipping mode.</summary>
public static class Program
{
    private const double Epsilon = 0.75;

    [STAThread]
    public static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindows() || args is not ["--synthetic-sidebar-fixture-only"]) return 2;
        FixtureStage stage = FixtureStage.Output;
        try
        {
            var output = Path.Combine(AppContext.BaseDirectory, "sidebar-viewport-results");
            Require(!Directory.Exists(output), "Use a fresh build output for this test-only capture.");
            Directory.CreateDirectory(output);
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
            // Two independent synthetic, accepted owners are prepared before any callback cancellation case.
            stage = FixtureStage.SyntheticOwner;
            using var scenario = WaitOnSta(HomeViewportOwnedScenario.CreateAsync().WaitAsync(TimeSpan.FromSeconds(20)));
            using var replacement = WaitOnSta(HomeViewportOwnedScenario.CreateAsync().WaitAsync(TimeSpan.FromSeconds(20)));
            stage = FixtureStage.StartupWitness;
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
            app.VerifyProductionStartupNotEntered();
            var captures = new List<Capture>();
            foreach (bool dark in new[] { false, true })
            {
                stage = FixtureStage.Theme;
                ApplyTheme(app, dark);
                foreach ((int width, int height) in new[] { (860, 600), (1164, 709) })
                    captures.Add(Render(scenario, replacement, output, dark, width, height, ref stage));
                stage = FixtureStage.SidebarPreselected;
                VerifyInitiallySelectedTool(scenario, 860, 600);
            }
            stage = FixtureStage.FinalWitness;
            scenario.VerifyReadOnlyAndPopulated();
            replacement.VerifyReadOnlyAndPopulated();
            app.VerifyProductionStartupNotEntered();
            Require(captures.Count == 4 && captures.Count(c => c.Width == 860 && c.WasClippedBefore) == 2,
                "Both compact themes must reproduce a genuinely clipped late tool before the route.");
            foreach (var light in captures.Where(c => !c.Dark))
                Require(light.Sha256 != captures.Single(c => c.Dark && c.Width == light.Width).Sha256,
                    "Light/dark fixture pixels did not differ.");
            stage = FixtureStage.Receipt;
            using (var file = new FileStream(Path.Combine(output, "receipt.json"), FileMode.CreateNew, FileAccess.Write))
                JsonSerializer.Serialize(file, new
                {
                    schema = "opti.sidebar-populated-wpf-fixture.v1", syntheticOnly = true,
                    productionStartupInvoked = false, interceptedFixtureStartupEvents = app.StartupCalls,
                    realWindowsSettingsWritten = false, gameFramesMeasured = false,
                    keyboardFocusChecked = true, nativeKeyInjectionOrFullUiAutomationTested = false,
                    devFooterTested = false, physicalHighDpiMatrixTested = false,
                    initialPreselectedCases = 2, nestedResourceRouteCases = 4, nestedResourceViewportQualified = true,
                    layout = "Actual shown/activated WPF client at stated DIPs; RenderTargetBitmap 96dpi, not desktop capture.",
                    resourceProjectionSha256 = FixtureResourceProjection.SourceSha256,
                    resourceProjectionCount = FixtureResourceProjection.ResourceCount,
                    resourceProjectionMode = FixtureResourceProjection.Mode,
                    productAssemblySha256 = HashFile(typeof(MainWindow).Assembly.Location),
                    viewModelsAssemblySha256 = HashFile(typeof(MainViewModel).Assembly.Location),
                    scenarioAssemblySha256 = HashFile(typeof(HomeViewportOwnedScenario).Assembly.Location),
                    fixtureAssemblySha256 = HashFile(typeof(Program).Assembly.Location), captures
                }, new JsonSerializerOptions { WriteIndented = true });
            Console.WriteLine("OPTI_POPULATED_SIDEBAR_WPF_V1=PASS;captures=4;compactClipped=2;syntheticOnly=true");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("OPTI_POPULATED_SIDEBAR_WPF_V1=FAIL;" + FixtureResourceProjection.Kind(ex) + ";stage=" + stage);
            return 1;
        }
    }

    private static MainWindow NewWindow(MainViewModel main, int width, int height) => new()
    {
        DataContext = main, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
        WindowStartupLocation = WindowStartupLocation.Manual, Left = 0, Top = 0,
        Width = width, Height = height, ShowActivated = true, ShowInTaskbar = false
    };

    private static FrameworkElement Root(MainWindow window, MainViewModel main, int width, int height)
    {
        Layout(window);
        var root = window.Content as FrameworkElement ?? throw new FixtureInvariantException("WPF root missing.");
        Require(root.IsLoaded && root.IsVisible && ReferenceEquals(root.DataContext, main), "Actual owned root not available.");
        Require(Math.Abs(root.ActualWidth - width) <= 1 && Math.Abs(root.ActualHeight - height) <= 1,
            "Requested actual client DIP dimensions unavailable on this Windows runner.");
        return root;
    }

    private static NavItem SoftwareItem(MainViewModel main) => main.NavTools.Single(n => ReferenceEquals(n.Page(), main.Software));
    private static NavItem HomeItem(MainViewModel main) => main.NavPrimary.Single(n => n.IsEnabled && ReferenceEquals(n.Page(), main.Home));
    private static void GoHome(MainViewModel main) => main.NavigateToCommand.Execute(HomeItem(main));

    private static void RouteSoftware(MainViewModel main, FrameworkElement root)
    {
        Require(ReferenceEquals(main.CurrentPage, main.Home), "Software route must begin on Home.");
        // Actual Home tool buttons live inside a default-collapsed disclosure.
        var disclosure = One<Expander>(root, "HomeToolsDisclosure");
        disclosure.IsExpanded = true;
        Layout(Window.GetWindow(root) ?? throw new FixtureInvariantException("Home window missing."));
        var source = Descendants(root).OfType<Button>().FirstOrDefault(b => b.IsLoaded && b.IsVisible && b.IsEnabled
            && ReferenceEquals(b.Command, main.Home.OpenSoftwareCommand) && b.Command.CanExecute(b.CommandParameter));
        Require(source is not null, "Actual bound Home→Software command not available.");
        // Execute actual existing binding, not a fake NavItem or private state change. No mouse/keyboard injection.
        source!.Command.Execute(source.CommandParameter);
        Require(ReferenceEquals(main.CurrentPage, main.Software), "Direct route did not reach actual Software page.");
    }

    private static FrameworkElement ToolContainer(ItemsControl tools, NavItem selected)
    {
        var container = tools.ItemContainerGenerator.ContainerFromItem(selected) as FrameworkElement
            ?? throw new FixtureInvariantException("Exact tool container not generated.");
        Require(container.IsLoaded && container.IsVisible && ReferenceEquals(tools.ItemContainerGenerator.ItemFromContainer(container), selected),
            "Selected generated rail item is not the expected actual NavItem.");
        return container;
    }

    private static Button NavButton(DependencyObject scope, MainViewModel main, NavItem selected)
    {
        var matches = Descendants(scope).OfType<Button>().Where(b => b.IsLoaded && b.IsVisible
            && ReferenceEquals(b.Command, main.NavigateToCommand) && ReferenceEquals(b.CommandParameter, selected)).ToArray();
        Require(matches.Length == 1, "Expected one actual bound navigation button.");
        return matches[0];
    }

    private static Rect EffectiveClip(FrameworkElement element, FrameworkElement root, FrameworkElement viewport)
    {
        var clip = Bounds(viewport, root);
        clip.Intersect(new Rect(0, 0, root.ActualWidth, root.ActualHeight));
        for (DependencyObject? node = element; node is Visual v && !ReferenceEquals(node, root); node = VisualTreeHelper.GetParent(node))
        {
            if (v is FrameworkElement f && f.ClipToBounds) clip.Intersect(Bounds(f, root));
            if (VisualTreeHelper.GetClip(v) is { } geometry) clip.Intersect(v.TransformToAncestor(root).TransformBounds(geometry.Bounds));
        }
        return clip;
    }

    private static void CheckButton(FrameworkElement root, Button button, Rect clip, string failure)
    {
        var box = Bounds(button, root);
        Require(button.IsEnabled && button.Command.CanExecute(button.CommandParameter) && Contains(clip, box), failure);
        var center = new Point(box.Left + box.Width / 2, box.Top + box.Height / 2);
        Require(IsWithin(root.InputHitTest(center) as DependencyObject, button), "Navigation button center is obscured.");
    }

    private static (Button history, Button settings) Footer(MainViewModel main, FrameworkElement root, ScrollViewer rail)
    {
        var bottom = main.NavBottom.ToArray();
        Require(bottom.Length == 2, "History and Settings must remain accessible.");
        var history = NavButton(root, main, bottom.Single(n => ReferenceEquals(n.Page(), main.History)));
        var settings = NavButton(root, main, bottom.Single(n => ReferenceEquals(n.Page(), main.SettingsPage)));
        foreach (var button in new[] { history, settings })
        {
            Require(Ancestor<ScrollViewer>(button) is null && !IsWithin(button, rail), "Footer moved into scrollable rail.");
            CheckButton(root, button, new Rect(0, 0, root.ActualWidth, root.ActualHeight), "Footer button is not reachable.");
        }
        return (history, settings);
    }

    private static void VerifyActive(MainViewModel main, NavItem selected, FrameworkElement container, FrameworkElement root, ScrollContentPresenter viewport)
    {
        Require(ReferenceEquals(main.CurrentPage, main.Software) && selected.IsActive && main.Nav.Count(n => n.IsActive) == 1,
            "Direct route does not have exactly one active item.");
        var clip = EffectiveClip(container, root, viewport);
        Require(Contains(clip, Bounds(container, root)), "Active tool container remains clipped after direct route.");
        CheckButton(root, NavButton(container, main, selected), clip, "Active tool button remains partially clipped.");
    }

    // WPF IsVisible is true even when a ScrollViewer clips a control. Check actual page geometry,
    // not merely visual-tree membership; only read-only presentation scroll is requested here.
    private static void CheckPageButton(FrameworkElement root, MainWindow window, Button button,
        bool scrollToView, bool expectEnabled, string failure)
    {
        var page = One<ContentControl>(root, "CurrentPage");
        Require(IsWithin(button, page), "Nested page control is not in the actual page host.");
        var viewport = Ancestor<ScrollContentPresenter>(button) ?? throw new FixtureInvariantException("Actual page viewport is missing.");
        if (scrollToView) { button.BringIntoView(); Layout(window); }
        var clip = EffectiveClip(button, root, viewport);
        Require(button.IsLoaded && button.IsVisible && Contains(clip, Bounds(button, root)), failure);
        if (expectEnabled) CheckButton(root, button, clip, failure);
        // A synthetic no-lease recovery button may correctly be disabled; its bounds must still be readable.
    }

    private static void VerifyResourceAlias(MainViewModel main, FrameworkElement root, MainWindow window,
        ItemsControl tools, ScrollContentPresenter viewport, Button retainedFooter, List<NavItem> requests)
    {
        Require(ReferenceEquals(main.CurrentPage, main.Home) && main.Session?.Profile is not null,
            "Resource alias fixture requires the accepted analyzed Home state.");
        Require(main.Nav.All(n => !ReferenceEquals(n.Page(), main.Resources)), "Standalone Resources rail item remains.");
        var selected = main.NavTools.Single(n => ReferenceEquals(n.Page(), main.Tweaks));
        var disclosure = One<Expander>(root, "HomeToolsDisclosure");
        disclosure.IsExpanded = true; Layout(window);
        var source = Descendants(root).OfType<Button>().FirstOrDefault(b => b.IsLoaded && b.IsVisible && b.IsEnabled
            && ReferenceEquals(b.Command, main.Home.OpenTweaksCommand) && b.Command.CanExecute(b.CommandParameter));
        Require(source is not null, "Actual bound Home→Tweaks command is missing.");
        Require(ReferenceEquals(Keyboard.Focus(retainedFooter), retainedFooter), "Fixture could not retain footer focus before alias route.");
        source!.Command.Execute(source.CommandParameter); Layout(window);
        Require(ReferenceEquals(main.CurrentPage, main.Tweaks) && selected.IsActive, "Actual Tweaks route unavailable.");
        var entry = One<Button>(root, "OpenResourceControls");
        Require(entry.IsEnabled && ReferenceEquals(entry.Command, main.Tweaks.OpenResourceControlsCommand)
            && entry.Command.CanExecute(entry.CommandParameter), "Actual nested Resource action entry missing or disabled.");
        CheckPageButton(root, window, entry, scrollToView: false, expectEnabled: true, "Nested entry is clipped on the initial Tweaks page.");
        requests.Clear();
        entry.Command.Execute(entry.CommandParameter); Layout(window);
        Require(ReferenceEquals(main.CurrentPage, main.Resources) && ReferenceEquals(main.NavigationOwnerFor(main.CurrentPage), main.Tweaks)
            && selected.IsActive && main.Nav.Count(n => n.IsActive) == 1, "Resource child does not have one canonical active Tweaks parent.");
        var container = ToolContainer(tools, selected);
        var clip = EffectiveClip(container, root, viewport);
        Require(Contains(clip, Bounds(container, root)), "Canonical Tweaks item remains clipped on Resource child.");
        CheckButton(root, NavButton(container, main, selected), clip, "Canonical Tweaks button is not reachable.");
        Require(requests.Count(i => ReferenceEquals(i, selected)) == 1 && ReferenceEquals(Keyboard.FocusedElement, retainedFooter),
            "Nested route failed exact parent reveal or stole footer keyboard focus.");
        var stop = One<Button>(root, "ResourcesStopFocus");
        Require(ReferenceEquals(stop.Command, main.Resources.StopFocusCommand), "Existing stop/recovery command missing on child route.");
        var restore = Descendants(root).OfType<Button>().SingleOrDefault(b => b.IsVisible && ReferenceEquals(b.Command, main.Resources.RestoreCpuPlacementCommand));
        Require(restore is not null, "Existing CPU placement recovery action missing on child route.");
        Require(!stop.IsEnabled && !stop.Command.CanExecute(stop.CommandParameter)
            && !restore!.IsEnabled && !restore.Command.CanExecute(restore.CommandParameter),
            "No-lease synthetic recovery controls must be present but non-actionable.");
        Require(!Descendants(root).OfType<Button>().Any(b => b.IsVisible &&
            (AutomationProperties.GetAutomationId(b) is "ResourcesRefreshCpuTopology" or "ResourcesRefreshMemory")),
            "Analyzed child still duplicates shared read-only resource facts.");
        var back = One<Button>(root, "BackToTweaks");
        Require(back.IsEnabled && ReferenceEquals(back.Command, main.Resources.BackToTweaksCommand)
            && back.Command.CanExecute(back.CommandParameter), "Actual back command missing or disabled.");
        CheckPageButton(root, window, back, scrollToView: false, expectEnabled: true, "Back is clipped on the initial child page.");
        CheckPageButton(root, window, restore!, scrollToView: true, expectEnabled: false, "CPU placement recovery remains clipped after presentation scroll.");
        CheckPageButton(root, window, stop, scrollToView: true, expectEnabled: false, "EcoQoS recovery remains clipped after presentation scroll.");
        CheckPageButton(root, window, back, scrollToView: true, expectEnabled: true, "Back cannot be reached again after recovery controls.");
        Require(ReferenceEquals(Keyboard.FocusedElement, retainedFooter), "Presentation-only page scroll stole retained footer focus.");
        back.Command.Execute(back.CommandParameter); Layout(window);
        Require(ReferenceEquals(main.CurrentPage, main.Tweaks) && selected.IsActive && main.Nav.Count(n => n.IsActive) == 1,
            "Actual back route failed canonical parent selection.");
        // Both actual page changes share a canonical parent. The stale child token must not reveal twice.
        requests.Clear();
        entry = One<Button>(root, "OpenResourceControls"); entry.Command.Execute(entry.CommandParameter);
        Require(ReferenceEquals(main.CurrentPage, main.Resources), "Nested route did not enter child before cancellation.");
        main.Resources.BackToTweaksCommand.Execute(null); Layout(window);
        Require(ReferenceEquals(main.CurrentPage, main.Tweaks) && selected.IsActive
            && requests.Count(i => ReferenceEquals(i, selected)) == 1, "Rapid child/back navigation did not cancel stale reveal epoch.");
        requests.Clear();
        entry = One<Button>(root, "OpenResourceControls"); entry.Command.Execute(entry.CommandParameter); GoHome(main); Layout(window);
        Require(ReferenceEquals(main.CurrentPage, main.Home) && !requests.Any(i => ReferenceEquals(i, selected)),
            "Rapid child/Home navigation revealed stale canonical parent.");
        // The analyzed facts remain reachable in their new read-only page. Never invoke refresh.
        var analysis = main.NavPrimary.Single(n => n.IsEnabled && ReferenceEquals(n.Page(), main.Analysis));
        main.NavigateToCommand.Execute(analysis); Layout(window);
        Require(ReferenceEquals(main.CurrentPage, main.Analysis), "Analysis route unavailable.");
        var facts = One<Expander>(root, "AnalysisResourceFacts");
        Require(!facts.IsExpanded, "Read-only resource details should be folded initially.");
        facts.IsExpanded = true; Layout(window);
        var cpu = One<Button>(root, "ResourcesRefreshCpuTopology"); var memory = One<Button>(root, "ResourcesRefreshMemory");
        Require(ReferenceEquals(cpu.Command, main.Resources.RefreshCpuTopologyCommand) && ReferenceEquals(memory.Command, main.Resources.RefreshMemoryCommand),
            "Shared read-only bindings were not transferred to Analysis.");
        CheckPageButton(root, window, cpu, scrollToView: true, expectEnabled: true, "CPU read-only button is clipped after presentation scroll.");
        CheckPageButton(root, window, memory, scrollToView: true, expectEnabled: true, "Memory read-only button is clipped after presentation scroll.");
        GoHome(main); Layout(window);
    }

    private static Capture Render(HomeViewportOwnedScenario scenario, HomeViewportOwnedScenario replacement,
        string output, bool dark, int width, int height, ref FixtureStage stage)
    {
        stage = FixtureStage.SidebarOwner;
        scenario.VerifyReadOnlyAndPopulated(); replacement.VerifyReadOnlyAndPopulated();
        var main = scenario.Main;
        stage = FixtureStage.SidebarWindow;
        var window = NewWindow(main, width, height);
        try
        {
            stage = FixtureStage.SidebarShow;
            window.Show();
            stage = FixtureStage.SidebarLayout;
            var root = Root(window, main, width, height);
            var expander = One<Expander>(root, "ToolsMenu");
            expander.IsExpanded = true;
            Layout(window);
            var tools = expander.Content as ItemsControl ?? throw new FixtureInvariantException("Tools ItemsControl missing.");
            var selected = SoftwareItem(main);
            var container = ToolContainer(tools, selected);
            var rail = Ancestor<ScrollViewer>(container) ?? throw new FixtureInvariantException("Sidebar ScrollViewer missing.");
            var viewport = Ancestor<ScrollContentPresenter>(container) ?? throw new FixtureInvariantException("Actual sidebar viewport missing.");
            rail.ScrollToTop(); Layout(window);
            var before = Bounds(container, root);
            var beforeOffset = rail.VerticalOffset;
            var beforeExtent = rail.ExtentHeight;
            var beforeClip = EffectiveClip(container, root, viewport);
            bool clipped = !Contains(beforeClip, before);
            Require(beforeOffset <= Epsilon, "Fixture failed to scroll rail to initial top.");
            if (width == 860) Require(clipped && rail.ScrollableHeight > Epsilon,
                "Compact late tool was not clipped; no actual overflow qualification can be claimed.");
            stage = FixtureStage.SidebarFocus;
            var footer = Footer(main, root, rail);
            Require(window.Activate() && ReferenceEquals(Keyboard.Focus(footer.history), footer.history)
                && ReferenceEquals(Keyboard.FocusedElement, footer.history) && window.IsKeyboardFocusWithin,
                "Actual interactive keyboard focus unavailable on isolated Windows runner.");
            // Record only actual event target identity. Do not alter routed event handling.
            var requests = new List<NavItem>();
            RequestBringIntoViewEventHandler handler = (_, e) =>
            {
                if (e.TargetObject is FrameworkElement { DataContext: NavItem item }) requests.Add(item);
            };
            rail.AddHandler(FrameworkElement.RequestBringIntoViewEvent, handler, true);
            try
            {
                stage = FixtureStage.SidebarReveal;
                RouteSoftware(main, root); Layout(window);
                container = ToolContainer(tools, selected);
                Require(requests.Count(i => ReferenceEquals(i, selected)) == 1, "Expected one direct selected-tool reveal request.");
                VerifyActive(main, selected, container, root, viewport);
                Require(ReferenceEquals(Keyboard.FocusedElement, footer.history), "Route reveal stole retained footer keyboard focus.");
                if (clipped) Require(rail.VerticalOffset > beforeOffset + Epsilon, "Clipped tool never scrolled into view.");
                var actual = Bounds(container, root); var clip = EffectiveClip(container, root, viewport);
                var afterOffset = rail.VerticalOffset; var viewportBounds = Bounds(viewport, root);
                var dpi = VisualTreeHelper.GetDpi(root);
                Require(double.IsFinite(dpi.DpiScaleX) && double.IsFinite(dpi.DpiScaleY) && dpi.DpiScaleX > 0 && dpi.DpiScaleY > 0,
                    "Invalid actual visual DPI.");
                Footer(main, root, rail);
                var name = $"sidebar-{(dark ? "dark" : "light")}-{width}x{height}.png";
                stage = FixtureStage.SidebarCapture;
                string png = SavePng(root, width, height, output, name);
                // Footer command route is real and read-only; only fake services exist.
                stage = FixtureStage.SidebarFooter;
                footer.history.Command.Execute(footer.history.CommandParameter); Layout(window);
                Require(ReferenceEquals(main.CurrentPage, main.History), "History footer did not navigate.");
                footer.settings.Command.Execute(footer.settings.CommandParameter); Layout(window);
                Require(ReferenceEquals(main.CurrentPage, main.SettingsPage), "Settings footer did not navigate.");
                GoHome(main); Layout(window);
                stage = FixtureStage.SidebarResources;
                VerifyResourceAlias(main, root, window, tools, viewport, footer.history, requests);
                rail.ScrollToTop(); Layout(window); requests.Clear();

                stage = FixtureStage.SidebarStale;
                RouteSoftware(main, root); GoHome(main); Layout(window);
                Require(ReferenceEquals(main.CurrentPage, main.Home) && rail.VerticalOffset <= Epsilon
                    && !requests.Any(i => ReferenceEquals(i, selected)), "Rapid Home navigation revealed stale tool.");
                requests.Clear();
                RouteSoftware(main, root); expander.IsExpanded = false; Layout(window);
                Require(!expander.IsExpanded && ReferenceEquals(main.CurrentPage, main.Software)
                    && !requests.Any(i => ReferenceEquals(i, selected)), "Collapse was overridden by queued tool reveal.");
                GoHome(main); Layout(window); expander.IsExpanded = true; Layout(window); rail.ScrollToTop(); Layout(window);
                requests.Clear();
                RouteSoftware(main, root); window.DataContext = replacement.Main; Layout(window);
                Require(ReferenceEquals(root.DataContext, replacement.Main) && ReferenceEquals(replacement.Main.CurrentPage, replacement.Main.Home)
                    && replacement.Main.Nav.Count(n => n.IsActive) == 1 && !requests.Any(i => ReferenceEquals(i, selected))
                    && rail.VerticalOffset <= Epsilon, "Old owner changed the new owner's rail viewport.");
                // Detached original route is reset using its own safe Home navigation before invariant check.
                GoHome(main);
                scenario.VerifyReadOnlyAndPopulated(); replacement.VerifyReadOnlyAndPopulated();
                return new Capture(name, HashFile(png), dark, width, height, dpi.DpiScaleX, dpi.DpiScaleY, clipped,
                    Box.Of(before), Box.Of(beforeClip), Box.Of(actual), Box.Of(viewportBounds), Box.Of(clip),
                    beforeOffset, afterOffset, beforeExtent, true, true, true, true, true, true, true);
            }
            finally { rail.RemoveHandler(FrameworkElement.RequestBringIntoViewEvent, handler); }
        }
        finally { window.Close(); }
    }

    private static void VerifyInitiallySelectedTool(HomeViewportOwnedScenario scenario, int width, int height)
    {
        var main = scenario.Main;
        scenario.VerifyReadOnlyAndPopulated();
        main.Home.OpenSoftwareCommand.Execute(null);
        Require(ReferenceEquals(main.CurrentPage, main.Software), "Preselected actual route unavailable.");
        var window = NewWindow(main, width, height);
        try
        {
            window.Show(); var root = Root(window, main, width, height);
            var expander = One<Expander>(root, "ToolsMenu");
            Require(expander.IsExpanded, "Preselected tool did not expand rail on first load.");
            var tools = expander.Content as ItemsControl ?? throw new FixtureInvariantException("Tools missing.");
            var selected = SoftwareItem(main); var container = ToolContainer(tools, selected);
            var viewport = Ancestor<ScrollContentPresenter>(container) ?? throw new FixtureInvariantException("Actual sidebar viewport missing.");
            VerifyActive(main, selected, container, root, viewport);
        }
        finally { window.Close(); GoHome(main); }
        scenario.VerifyReadOnlyAndPopulated();
    }

    private static string SavePng(FrameworkElement root, int width, int height, string output, string name)
    {
        var path = Path.Combine(output, name);
        var image = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        image.Render(root);
        var pixels = new byte[checked(width * height * 4)]; image.CopyPixels(pixels, checked(width * 4), 0);
        var colors = new HashSet<uint>();
        for (int i = 0; i < pixels.Length && colors.Count < 32; i += 4) colors.Add(BitConverter.ToUInt32(pixels, i));
        Require(colors.Count >= 32, "Rendered WPF image is blank or unreasonably uniform.");
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image));
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write)) encoder.Save(stream);
        Require(new FileInfo(path).Length > 4096, "Rendered PNG unexpectedly small.");
        using var input = File.OpenRead(path);
        var decoded = new PngBitmapDecoder(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        Require(decoded.Frames.Count == 1 && decoded.Frames[0].PixelWidth == width && decoded.Frames[0].PixelHeight == height,
            "Saved PNG dimensions could not be verified.");
        return path;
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
            foreach (string fieldName in new[] { "_services", "_vm", "_guiInstance" })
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
        using var source = typeof(Program).Assembly.GetManifestResourceStream("Opti.SidebarViewportFixture.BrandThemeSource")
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

    private static void Layout(Window window)
    {
        window.ApplyTemplate();
        window.UpdateLayout();
        window.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
        window.UpdateLayout();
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
    private sealed record Capture(string File, string Sha256, bool Dark, int Width, int Height,
        double ActualDpiScaleX, double ActualDpiScaleY, bool WasClippedBefore, Box BeforeBounds, Box BeforeClip,
        Box ActiveBounds, Box ViewportBounds, Box EffectiveClip, double BeforeOffset, double AfterOffset, double BeforeExtent,
        bool RetainedFooterKeyboardFocus, bool FooterRoutesReachable, bool RapidNavigationRejected, bool CollapsePreserved, bool OwnerChangeRejected, bool NestedResourceCanonicalRoute, bool NestedResourceViewportQualified);
}
