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
using System.Windows.Threading;
using Opti.App;
using OptiApplication = Opti.App.App;
using Opti.Tests;
using Opti.ViewModels;
using Opti.ViewportFixture;

namespace Opti.AttentionViewportFixture;

/// <summary>Separate synthetic attention-state fixture; no real user system state.</summary>
public static class Program
{
    private const double Epsilon = 0.75;
    [STAThread]
    public static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindows() || args is not ["--synthetic-attention-viewport"])
            return 2;
        try
        {
            var output = Path.Combine(AppContext.BaseDirectory, "attention-viewport-results");
            Require(!Directory.Exists(output), "Fresh test-only output required.");
            Directory.CreateDirectory(output);
            var app = new FixtureApplication();
            string projection = FixtureResourceProjection.Read(typeof(Program).Assembly);
            app.Resources = XamlReader.Parse(projection, new ParserContext
            {
                BaseUri = new Uri(FixtureResourceProjection.PackBase, UriKind.Absolute)
            }) as ResourceDictionary ?? throw new FixtureInvariantException("Projection absent.");
            Require(app.Resources.Count == FixtureResourceProjection.ResourceCount && app.StartupUri is null, "Projection invalid.");
            app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
            app.VerifyProductionStartupNotEntered();
            var captures = new List<Capture>();
            var viewports = new List<Viewport>();
            foreach ((int width, int height) in new[] { (1044, 709), (1166, 773) })
            foreach (bool dark in new[] { false, true })
            {
                ApplyTheme(app, dark);
                var scenario = WaitOnSta(AttentionViewportOwnedScenario.CreateAsync().WaitAsync(TimeSpan.FromSeconds(15)));
                try
                {
                    var window = new MainWindow
                    {
                        DataContext = scenario.Main, WindowStyle = WindowStyle.None,
                        ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.Manual,
                        Left = 0, Top = 0, Width = width, Height = height, ShowActivated = true, ShowInTaskbar = false
                    };
                    try
                    {
                        window.Show(); Layout(window);
                        var root = window.Content as FrameworkElement ?? throw new FixtureInvariantException("Root absent.");
                        Owned(app, window, root, scenario);
                        var actualWidth = root.ActualWidth;
                        var actualHeight = root.ActualHeight;
                        Require(double.IsFinite(actualWidth) && double.IsFinite(actualHeight) && actualWidth > 0 && actualHeight > 0, "Invalid native viewport.");
                        bool exact = Math.Abs(actualWidth - width) <= 1 && Math.Abs(actualHeight - height) <= 1;
                        viewports.Add(new(width,height,dark,actualWidth,actualHeight,exact));
                        if (!exact)
                        {
                            Require(width != 1044, "Mandatory 1044 viewport unavailable.");
                            // A host-clamped wider viewport is explicitly unavailable, not qualified.
                            continue;
                        }
                        scenario.Verify(active: true);
                        var pause = One<Button>(root, "PauseStartupObservation");
                        Require(window.Activate() && ReferenceEquals(Keyboard.Focus(pause),pause), "Actual control focus unavailable.");
                        Layout(window);
                        captures.Add(CaptureState(app,window,root,scenario,output,width,height,dark,true,pause));
                        pause.Command.Execute(pause.CommandParameter); // exact bound UI command; local test preference only
                        WaitOnSta(scenario.WaitPausedAsync().ContinueWith(t => { t.GetAwaiter().GetResult(); return true; }, TaskScheduler.Default));
                        Layout(window);
                        var resume = One<Button>(root, "ResumeStartupObservation");
                        Require(ReferenceEquals(pause,resume) && ReferenceEquals(Keyboard.FocusedElement,resume), "Pause/resume replaced focused control.");
                        captures.Add(CaptureState(app,window,root,scenario,output,width,height,dark,false,resume));
                    }
                    finally { window.Close(); }
                }
                finally
                {
                    WaitOnSta(scenario.DisposeAsync().AsTask().ContinueWith(t => { t.GetAwaiter().GetResult(); return true; }, TaskScheduler.Default));
                }
            }
            Require(viewports.Count == 4 && viewports.Where(v => v.Width == 1044).All(v => v.Exact), "Mandatory viewport matrix incomplete.");
            Require(captures.Count == viewports.Count(v => v.Exact) * 2, "Native state matrix incomplete.");
            Require(captures.Select(c => c.Sha256).Distinct().Count() == captures.Count, "Native states/themes must render distinctly.");
            Require(Directory.EnumerateFileSystemEntries(output).Select(Path.GetFileName).Order()
                .SequenceEqual(captures.Select(c => c.File).Order()), "Unexpected artifact content.");
            app.VerifyProductionStartupNotEntered();
            using (var report = new FileStream(Path.Combine(output,"receipt.json"),FileMode.CreateNew,FileAccess.Write))
                JsonSerializer.Serialize(report,new
                {
                    schema = "opti.attention-viewport.v1", syntheticOnly = true, productionStartupInvoked = false,
                    realWindowsSettingsWritten = false, gameFramesMeasured = false, desktopCapture = false,
                    resourceProjectionSha256 = FixtureResourceProjection.SourceSha256,
                    productAssemblySha256 = HashFile(typeof(MainWindow).Assembly.Location),
                    viewModelsAssemblySha256 = HashFile(typeof(MainViewModel).Assembly.Location),
                    scenarioAssemblySha256 = HashFile(typeof(AttentionViewportOwnedScenario).Assembly.Location),
                    fixtureAssemblySha256 = HashFile(typeof(Program).Assembly.Location),
                    fullRequestedViewportMatrixQualified = viewports.All(v => v.Exact),
                    nativeKeyInjectionOrFullUiAutomationTested = false, viewports, captures
                }, new JsonSerializerOptions { WriteIndented = true });
            Console.WriteLine("OPTI_ATTENTION_VIEWPORT_WPF_V1=PASS;mandatory1044=true;wider1166=" +
                (viewports.Where(v=>v.Width==1166).All(v=>v.Exact)?"qualified":"unavailable") + ";syntheticOnly=true");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("OPTI_ATTENTION_VIEWPORT_WPF_V1=FAIL;" + FixtureResourceProjection.Kind(ex));
            return 1;
        }
    }

    private static void Owned(FixtureApplication app,MainWindow window,FrameworkElement root,AttentionViewportOwnedScenario scenario)
    {
        app.VerifyProductionStartupNotEntered();
        Require(root.IsLoaded && root.IsVisible && ReferenceEquals(window.Content,root) &&
            ReferenceEquals(window.DataContext,scenario.Main) && ReferenceEquals(root.DataContext,scenario.Main) &&
            ReferenceEquals(scenario.Main.CurrentPage,scenario.Main.Home), "Synthetic owner drifted.");
    }
    private static Rect Reachable(FrameworkElement root, FrameworkElement control)
    {
        var box = Bounds(control,root);
        Require(Contains(ClipFor(control,root),box), "Expected actual visible control clipped.");
        Require(IsWithin(root.InputHitTest(new Point(box.Left+box.Width/2,box.Top+box.Height/2)) as DependencyObject,control),
            "Expected actual control center obscured.");
        return box;
    }
    private static Capture CaptureState(FixtureApplication app, MainWindow window,FrameworkElement root,
        AttentionViewportOwnedScenario scenario,string output,int width,int height,bool dark,bool active,Button background)
    {
        Owned(app,window,root,scenario);
        scenario.Verify(active);
        var main=scenario.Main;
        var primary=One<Button>(root,"HomePrimaryAction");
        var card=main.Home.PrimaryAction;
        Require(primary.IsEnabled && ReferenceEquals(primary.Command,main.Home.ExecutePrimaryCommand) &&
            ReferenceEquals(primary.CommandParameter,card) && Equals(primary.Content,"Ускорить") &&
            primary.Command.CanExecute(primary.CommandParameter),"Attention primary inaccessible or stale.");
        var warning=One<Border>(root,"HomeDriftWarning");
        var restore=One<Button>(root,"RestoreDrift");
        var history=One<Button>(root,"OpenDriftHistory");
        Require(ReferenceEquals(history.Command,main.Home.OpenHistoryCommand) && history.IsEnabled &&
            history.Command.CanExecute(history.CommandParameter) && IsWithin(history,warning) &&
            Descendants(warning).OfType<TextBlock>().Any(t=>t.IsVisible && t.Text==main.Home.DriftText),
            "Exact warning text or history route missing.");
        Reachable(root,history);
        Require(ReferenceEquals(restore.Command,main.Home.RestoreDriftCommand) && IsWithin(restore,warning),
            "Recovery unavailable as secondary.");
        var p=Reachable(root,primary); var t=Reachable(root,background); var w=Bounds(warning,root);
        Require(Contains(ClipFor(warning,root),w) && w.Top>=p.Bottom-Epsilon,"Warning not compact secondary.");
        var viewer=Ancestor<ScrollViewer>(primary) ?? throw new FixtureInvariantException("Home scroll absent.");
        Require(viewer.VerticalOffset<=Epsilon && viewer.HorizontalOffset<=Epsilon &&
            viewer.ScrollableWidth<=Epsilon,"Attention primary requires scroll.");
        Require(ReferenceEquals(background.Command,active?main.QuickMonitor.PauseStartupObservationCommand:main.QuickMonitor.ResumeStartupObservationCommand)
            && background.IsEnabled && background.Command.CanExecute(background.CommandParameter)
            && AutomationProperties.GetName(background)==(active?"Пауза фона":"Возобновить фон")
            && !string.IsNullOrWhiteSpace(AutomationProperties.GetHelpText(background)) && background.IsKeyboardFocusWithin,
            "Background toggle binding, accessible label or focus invalid.");
        Require(!ReferenceEquals(background.Style,primary.Style),"Background toggle competing with primary.");
        var dpi=VisualTreeHelper.GetDpi(root);
        Require(dpi.DpiScaleX>0 && dpi.DpiScaleY>0 && double.IsFinite(dpi.DpiScaleX) && double.IsFinite(dpi.DpiScaleY),"Invalid DPI.");
        var name=$"attention-{(dark?"dark":"light")}-{width}x{height}-{(active?"active":"paused")}.png";
        string destination=Path.Combine(output,name);
        var image=new RenderTargetBitmap(width,height,96,96,PixelFormats.Pbgra32);
        image.Render(root);
        var pixels=new byte[checked(width*height*4)]; image.CopyPixels(pixels,width*4,0);
        var colors=new HashSet<uint>(); for(int i=0;i<pixels.Length && colors.Count<32;i+=4) colors.Add(BitConverter.ToUInt32(pixels,i));
        Require(colors.Count>=32,"Blank synthetic capture.");
        Owned(app,window,root,scenario); scenario.Verify(active);
        var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(image));
        using(var file=new FileStream(destination,FileMode.CreateNew,FileAccess.Write)) encoder.Save(file);
        using(var file=File.OpenRead(destination))
        {
            var decoded=new PngBitmapDecoder(file,BitmapCreateOptions.PreservePixelFormat,BitmapCacheOption.OnLoad);
            Require(decoded.Frames.Count==1 && decoded.Frames[0].PixelWidth==width && decoded.Frames[0].PixelHeight==height,"PNG dimensions invalid.");
        }
        return new(name,HashFile(destination),width,height,dark,active,Box.Of(p),Box.Of(t),Box.Of(w),dpi.DpiScaleX,dpi.DpiScaleY);
    }
    private sealed record Viewport(int Width,int Height,bool Dark,double ActualWidth,double ActualHeight,bool Exact);
    private sealed record Capture(string File,string Sha256,int Width,int Height,bool Dark,bool Active,Box Primary,Box Background,Box Warning,double DpiX,double DpiY);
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

    private static void Layout(Window window)
    {
        window.ApplyTemplate();
        window.UpdateLayout();
        window.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
        window.UpdateLayout();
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

}

