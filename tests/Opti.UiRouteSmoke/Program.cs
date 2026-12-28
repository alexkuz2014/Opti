using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Xml;
using System.Xml.Linq;
using System.Windows.Media;
using System.Windows.Threading;
using Opti.App;
using Opti.App.Views;
using Opti.Tests;
using Opti.ViewModels;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Sessions;

namespace Opti.UiRouteSmoke;

/// <summary>Separate synthetic engineering executable, never included in an Opti product package.</summary>
internal static class Program
{
    // WPF can dispatch Startup while pumping the dispatcher. Never instantiate
    // the product App, including a subclass of it. The fixture owns its safe root
    // and seeds styles from the source-exact embedded product resource dictionary.
    private sealed class FixtureApplication : Application
    {
        public bool StartupIntercepted { get; private set; }
        protected override void OnStartup(StartupEventArgs e) => StartupIntercepted = true;
        protected override void OnExit(ExitEventArgs e) { }
    }

    private sealed class FixtureMonitor : IMonitoringService
    {
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;
        internal int Calls => Volatile.Read(ref _calls);

        public async Task<MonitoringResult> RunAsync(MonitoringDuration duration, IProgress<MonitoringProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            Require(duration == MonitoringDuration.Minutes5, "unexpected-test-duration");
            await Release.Task.WaitAsync(cancellationToken);
            var end = DateTimeOffset.UtcNow;
            int samples = (int)duration * 12;
            // Deliberately fixed, synthetic system counters. No hardware query or native frame capture.
            var rows = Enum.GetValues<MonitoringMetric>().Select(m =>
            {
                if (m == MonitoringMetric.GpuUtilizationPercent)
                    return new MonitoringMetricSummary(m, MonitoringAvailability.Unavailable, 0, samples, 0, 0, null,null,null,0);
                if (m is MonitoringMetric.DiskAverageReadLatencyMilliseconds or MonitoringMetric.DiskAverageWriteLatencyMilliseconds)
                    return new MonitoringMetricSummary(m, MonitoringAvailability.Unknown, 0, 0, samples, 0, null,null,null,0);
                double number = m switch
                {
                    MonitoringMetric.CpuPercent or MonitoringMetric.CpuUtilityPercentOfNominalCapacity => 25,
                    MonitoringMetric.MemoryUsedPercent => 40,
                    MonitoringMetric.CommitUsedPercent => 35,
                    MonitoringMetric.MemoryAvailableMiB => 8192,
                    _ => 0
                };
                return new MonitoringMetricSummary(m, MonitoringAvailability.Available,
                    samples, 0, 0, 0, number, number, number, 100);
            }).ToArray();
            return new(duration, end.AddMinutes(-(int)duration), end, TimeSpan.FromMinutes((int)duration),
                TimeSpan.FromSeconds(5), samples, samples, 0, false, rows);
        }
    }

    private enum FixtureStage
    {
        RunnerDirectory, FakeServices, ApplicationConstruction, ResourceSourceRead, ResourceTransform,
        ResourceXamlLoad, ApplicationConfiguration, DispatcherStartup, ViewModelConstruction,
        WindowConstruction, WindowShow, ColdHome, DeclineConsent, AcceptConsentAndRun, PublishResult,
        ExpandDetails, OpenHtml, NavigateHistory, ReturnResult, SeedRecovery, NavigateRecovery,
        DeferRecovery, CloseFixture, DeleteSyntheticData
    }

    private sealed class SmokeFailure(string checkpoint) : Exception
    {
        internal string Checkpoint { get; } = checkpoint;
    }

    private static void Require(bool condition, string fixedCheckpoint)
    {
        if (!condition) throw new SmokeFailure(fixedCheckpoint);
    }

    private static string FailureCode(Exception error) => error switch
    {
        SmokeFailure failure => failure.Checkpoint,
        System.Windows.Markup.XamlParseException => "xaml-parse",
        XmlException => "xml-parse",
        InvalidDataException => "invalid-resource-source",
        UnauthorizedAccessException => "access-denied",
        IOException => "io",
        COMException => "interop",
        InvalidOperationException => "invalid-operation",
        ArgumentException => "argument",
        TimeoutException => "timeout",
        NotSupportedException => "unsupported",
        _ => "unexpected-framework-or-fixture-error"
    };

    private static void ReportFailure(FixtureStage stage, Exception error)
    {
        // Closed stage and category codes only. No raw exception messages,
        // paths, stack traces, inner exceptions, environment or user data.
        Console.Error.WriteLine($"FAILED WPF synthetic [{stage}] [{FailureCode(error)}]");
    }

    private static ResourceDictionary FixtureResources(Action<FixtureStage> setStage)
    {
        // Do not construct or initialize the product Application. Load only the
        // source-exact root ResourceDictionary, with expanded converter QNames
        // explicitly qualified for this standalone entry assembly. The pure
        // parser is shared with portable regression tests in Opti.Tests.
        setStage(FixtureStage.ResourceSourceRead);
        using var source = typeof(Program).Assembly.GetManifestResourceStream("Opti.UiRouteSmoke.Source.App.xaml")
            ?? throw new SmokeFailure("missing-exact-app-resource-source");
        setStage(FixtureStage.ResourceTransform);
        var dictionary = UiRouteResourceSource.Extract(source);
        setStage(FixtureStage.ResourceXamlLoad);
        using var dictionaryReader = XmlReader.Create(new StringReader(dictionary.ToString(SaveOptions.DisableFormatting)),
            UiRouteResourceSource.ReaderSettings());
        return System.Windows.Markup.XamlReader.Load(dictionaryReader) as ResourceDictionary
            ?? throw new SmokeFailure("missing-fixture-resource-dictionary");
    }

    [STAThread]
    public static int Main(string[] args)
    {
        // This is a separate engineering fixture, not a product mode or user-computer tool.
        if (args is not ["--ci-wpf-routes"] || !OperatingSystem.IsWindows() ||
            RuntimeInformation.ProcessArchitecture != Architecture.X64 ||
            Environment.GetEnvironmentVariable("OPTI_WPF_ROUTE_SMOKE") != "1" ||
            Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
            Environment.GetEnvironmentVariable("RUNNER_OS") != "Windows" ||
            Environment.GetEnvironmentVariable("RUNNER_ARCH") != "X64" ||
            Environment.GetEnvironmentVariable("GITHUB_REPOSITORY_ID") != "1449877776" ||
            Environment.GetEnvironmentVariable("GITHUB_EVENT_NAME") != "pull_request" ||
            Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT") != "1")
        {
            Console.Error.WriteLine("WPF route fixture NOT RUN: requires explicitly opted-in isolated GitHub-hosted Windows x64 engineering CI.");
            return 2;
        }

        string? ownedRoot = null;
        var stage = FixtureStage.RunnerDirectory;
        bool failureReported = false;
        try
        {
            var temp = Environment.GetEnvironmentVariable("RUNNER_TEMP");
            Require(!string.IsNullOrEmpty(temp) && Path.IsPathFullyQualified(temp) && !temp.StartsWith(@"\\", StringComparison.Ordinal),
                "ordinary-runner-temp-required");
            var root = new DirectoryInfo(Path.GetFullPath(temp!));
            for (var dir = root; dir is not null; dir = dir.Parent)
                Require(dir.Exists && (dir.Attributes & FileAttributes.ReparsePoint) == 0, "ordinary-runner-temp-ancestor");
            var candidate = Path.Combine(root.FullName, "opti-wpf-route-" + Guid.NewGuid().ToString("N"));
            Require(!Directory.Exists(candidate) && !File.Exists(candidate), "fixture-directory-collision");
            Directory.CreateDirectory(candidate);
            ownedRoot = candidate;

            stage = FixtureStage.FakeServices;
            var host = new ViewModelTests.FakeServices(ownedRoot, "desktop-rtx", _ => 16);
            var monitor = new FixtureMonitor();
            host.SystemMonitoring = monitor;
            host.ReturnMonitoringAnalysis = false;
            int confirmations = 0;
            host.Confirm = (title, _) =>
            {
                Require(title == "Начать умную проверку Opti?", "unexpected-consent-title");
                return Task.FromResult(++confirmations == 2);
            };

            stage = FixtureStage.ApplicationConstruction;
            var app = new FixtureApplication();
            app.Resources = FixtureResources(next => stage = next);
            stage = FixtureStage.ApplicationConfiguration;
            app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Require(app.StartupUri is null, "unexpected-product-startup-uri");
            app.ThemeMode = ThemeMode.System;
            int exit = 1;
            stage = FixtureStage.DispatcherStartup;
            app.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                MainWindow? window = null;
                MainViewModel? main = null;
                try
                {
                    Require(app.StartupIntercepted, "fixture-did-not-intercept-startup");
                    stage = FixtureStage.ViewModelConstruction;
                    main = new MainViewModel(host);
                    stage = FixtureStage.WindowConstruction;
                    window = new MainWindow
                    {
                        DataContext = main, ShowInTaskbar = false, ShowActivated = false,
                        WindowStartupLocation = WindowStartupLocation.Manual, Left = 0, Top = 0
                    };
                    app.MainWindow = window;
                    stage = FixtureStage.WindowShow;
                    window.Show();
                    Require(new WindowInteropHelper(window).Handle != IntPtr.Zero, "no-native-fixture-window");
                    RunRoutes(window, main, host, monitor, () => confirmations, next => stage = next);
                    exit = 0;
                }
                catch (Exception error)
                {
                    ReportFailure(stage, error);
                    failureReported = true;
                }
                finally
                {
                    stage = FixtureStage.CloseFixture;
                    try
                    {
                        main?.QuickMonitor.Shutdown();
                        monitor.Release.TrySetResult();
                        window?.Close();
                    }
                    catch (Exception error)
                    {
                        ReportFailure(stage, error);
                        failureReported = true;
                        exit = 1;
                    }
                    app.Shutdown(exit);
                }
            }));
            var appExit = app.Run();
            if (appExit != 0 || exit != 0)
            {
                if (!failureReported)
                    ReportFailure(stage, new SmokeFailure("dispatcher-exit-without-receipt"));
                return 1;
            }
            // Do not emit a positive receipt before the fixture has closed and its temp data is removed.
            stage = FixtureStage.DeleteSyntheticData;
            Directory.Delete(ownedRoot, recursive: true);
            ownedRoot = null;
            Console.WriteLine("PASS: actual bound WPF shell/control automation invoked synthetic consent, monitor, result, detail, history and recovery routes; no real backend or settings write.");
            return 0;
        }
        catch (Exception error)
        {
            ReportFailure(stage, error);
            return 1;
        }
        finally
        {
            // Only our uniquely created synthetic directory on the disposable runner.
            if (ownedRoot is not null)
                try { Directory.Delete(ownedRoot, recursive: true); }
                catch (Exception error) { ReportFailure(FixtureStage.DeleteSyntheticData, error); }
        }
    }

    private static void RunRoutes(MainWindow window, MainViewModel main, ViewModelTests.FakeServices host,
        FixtureMonitor monitor, Func<int> confirmations, Action<FixtureStage> setStage)
    {
        setStage(FixtureStage.ColdHome);
        Wait(window, () => window.IsLoaded && View<HomeView>(window, main.Home) is not null, "cold-home-layout");
        var home = View<HomeView>(window, main.Home)!;
        var start = At<Button>(home, "StartQuickMonitor");
        Require(ReferenceEquals(start.Command, main.QuickMonitor.StartBrainCommand), "home-primary-command-binding");
        Require(start.IsVisible && start.IsEnabled && start.Focusable && KeyboardNavigation.GetIsTabStop(start), "home-primary-accessibility");
        Require(Peer(start).IsKeyboardFocusable(), "home-primary-peer-focusable");
        var scope = FocusManager.GetFocusScope(start);
        FocusManager.SetFocusedElement(scope, start);
        Require(ReferenceEquals(FocusManager.GetFocusedElement(scope), start), "home-primary-logical-focus");
        // No real keyboard or mouse input is synthesized. The fixture checks actual WPF
        // control automation invocation and logical/tab-stop focus, not a desktop focus claim.
        CheckUnavailableCompare(window, main);

        // First actual button automation invocation must reach the injected consent
        // boundary and respect decline. This is not a rendered native consent dialog.
        setStage(FixtureStage.DeclineConsent);
        Invoke(start);
        Wait(window, () => confirmations() == 1 && !main.QuickMonitor.StartBrainCommand.IsRunning, "declined-consent-route");
        Require(monitor.Calls == 0 && !main.QuickMonitor.IsRunning && main.Session is null, "decline-must-not-start");
        Require(start.IsEnabled, "declined-consent-retry-enabled");

        setStage(FixtureStage.AcceptConsentAndRun);
        Invoke(start);
        Wait(window, () => confirmations() == 2 && monitor.Calls == 1 && main.QuickMonitor.IsRunning, "accepted-consent-route");
        var stop = At<Button>(window, "StopMonitor");
        Require(stop.IsVisible && stop.IsEnabled && ReferenceEquals(stop.Command, main.QuickMonitor.StopCommand), "visible-running-stop-binding");
        Require(!start.IsVisible, "primary-not-visible-during-observation");
        setStage(FixtureStage.PublishResult);
        monitor.Release.TrySetResult();
        Wait(window, () => !main.QuickMonitor.IsRunning && main.QuickMonitor.HasResult, "synthetic-result-published");
        home = View<HomeView>(window, main.Home)!;
        Require(At<StackPanel>(home, "MonitorResult").IsVisible, "actual-result-panel");
        Require(!main.QuickMonitor.HasReviewPlan && main.Session is null, "synthetic-no-approved-changes");
        Require(!At<Button>(home, "ReviewMonitorPlan").IsVisible, "no-review-action-without-plan");
        CheckUnavailableCompare(window, main);

        setStage(FixtureStage.ExpandDetails);
        var detail = At<Expander>(home, "MonitorDetails");
        Require(detail.IsVisible && !detail.IsExpanded, "detail-disclosure-default");
        var expand = Peer(detail).GetPattern(PatternInterface.ExpandCollapse) as IExpandCollapseProvider;
        Require(expand is not null, "detail-automation-pattern");
        expand!.Expand();
        Wait(window, () => detail.IsExpanded && FindAt<Button>(home, "OpenMonitorHtml") is { IsVisible: true }, "actual-detail-expanded");
        setStage(FixtureStage.OpenHtml);
        var html = At<Button>(home, "OpenMonitorHtml");
        Require(ReferenceEquals(html.Command, main.QuickMonitor.OpenHtmlCommand) && html.IsEnabled, "actual-html-command-binding");
        Invoke(html);
        Wait(window, () => host.Opened.Count == 1 && !main.QuickMonitor.OpenHtmlCommand.IsRunning, "html-open-fake-boundary");
        Require(Path.GetFullPath(host.Opened[0]).StartsWith(Path.GetFullPath(host.ReportsDir) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase) && File.Exists(host.Opened[0]), "only-synthetic-local-html");
        Require(main.Session is null && host.Workflow.Store.All().Count == 0, "no-session-from-observation");

        // A real shell navigation button, with actual DataTemplate and command parameter.
        setStage(FixtureStage.NavigateHistory);
        var historyItem = main.Nav.Single(n => n.Title == "История");
        var history = Descendants(window).OfType<Button>().Single(b => ReferenceEquals(b.DataContext, historyItem));
        Require(history.IsVisible && history.IsEnabled && ReferenceEquals(history.CommandParameter, historyItem) &&
            ReferenceEquals(history.Command, main.NavigateToCommand), "history-navigation-binding");
        Invoke(history);
        Wait(window, () => ReferenceEquals(main.CurrentPage, main.History) && View<HistoryView>(window, main.History) is not null,
            "actual-history-route");
        Require(main.History.Sessions.Count == 0 && !string.IsNullOrEmpty(main.History.EmptyText), "history-empty-state");
        CheckUnavailableCompare(window, main);

        setStage(FixtureStage.ReturnResult);
        var result = At<Button>(window, "OpenMonitorResult");
        Require(result.IsVisible && result.IsEnabled && ReferenceEquals(result.Command, main.QuickMonitor.OpenResultCommand),
            "global-result-command-binding");
        Invoke(result);
        Wait(window, () => ReferenceEquals(main.CurrentPage, main.Home) &&
            View<HomeView>(window, main.Home) is { } view && FindAt<StackPanel>(view, "MonitorResult") is { IsVisible: true }, "actual-result-return-route");
        home = View<HomeView>(window, main.Home)!;
        var reading = home.FindName("MonitorResultReading") as TextBlock;
        Require(reading is { IsVisible: true, Focusable: true } && KeyboardNavigation.GetIsTabStop(reading), "result-reader-tab-focusable");
        Pump(window);
        // Inactive/non-interactive hosted desktops need not supply OS keyboard focus.
        // If observed, this is in-process WPF keyboard focus only, not a physical Tab test.
        Console.WriteLine(reading!.IsKeyboardFocused
            ? "WPF result reader in-process keyboard focus: observed."
            : "WPF result reader OS keyboard focus: not observed; logical/tab eligibility checked.");

        // Seed an explicitly synthetic pending owner in the fake store, not an actual
        // session recovered from the host. Clicking the visible recovery action must
        // navigate to the correct page without rebooting or reapplying a setting.
        setStage(FixtureStage.SeedRecovery);
        var pending = new TuneSession
        {
            Profile = host.Profile, Stage = SessionStage.AwaitingReboot, RebootRequired = true,
            AppliedAt = DateTimeOffset.UtcNow,
            ResumeTaskScheduleReceipt = new(ResumeTaskOperation.Schedule, ResumeTaskOutcome.RegistrationUnconfirmed, ResumeTaskPhase.Input)
        };
        host.Workflow.Store.Save(pending);
        main.Session = pending;
        Wait(window, () => FindAt<Button>(home, "ResumeSession") is { IsVisible: true }, "pending-recovery-visible");
        var resume = At<Button>(home, "ResumeSession");
        Require(resume.IsEnabled && ReferenceEquals(resume.Command, main.Home.ContinueSessionCommand), "recovery-command-binding");
        setStage(FixtureStage.NavigateRecovery);
        Invoke(resume);
        Wait(window, () => main.CurrentPage is ApplyViewModel page && View<ApplyView>(window, page) is not null,
            "actual-pending-recovery-route");
        var apply = (ApplyViewModel)main.CurrentPage;
        Require(apply.RebootRequired && apply.ResumeScheduleNotice is { } notice && notice.Contains("Не применяйте настройки повторно"),
            "pending-recovery-explanation");
        var applyView = View<ApplyView>(window, apply)!;
        setStage(FixtureStage.DeferRecovery);
        var later = Descendants(applyView).OfType<Button>().Single(b =>
            AutomationProperties.GetName(b) == "Позже: на главную без перезагрузки");
        Require(later.IsVisible && later.IsEnabled && ReferenceEquals(later.Command, apply.RebootLaterCommand),
            "later-command-binding");
        Invoke(later);
        Wait(window, () => ReferenceEquals(main.CurrentPage, main.Home) && View<HomeView>(window, main.Home) is not null,
            "later-home-route");
        Require(ReferenceEquals(main.Session, pending) && pending.Stage == SessionStage.AwaitingReboot, "pending-owner-preserved");
        Require(host.Journal.GetAll().Count == 0 && host.Map.Values.All(backend => backend.Writes.Count == 0) &&
            !host.Restarted && host.Opened.Count == 1 && monitor.Calls == 1, "no-real-or-synthetic-settings-write");
    }

    private static void CheckUnavailableCompare(MainWindow window, MainViewModel main)
    {
        var item = main.Nav.Single(n => n.Title == "Сравнение");
        Require(!item.IsEnabled && !item.IsActive && main.Compare is null, "no-comparison-without-series");
        var buttons = Descendants(window).OfType<Button>().Where(b => ReferenceEquals(b.DataContext, item)).ToArray();
        // The current rail intentionally collapses unavailable steps. Some WPF templates
        // do not realize collapsed item descendants at all. If realized, they must remain
        // disabled and off the visible navigation path.
        Require(buttons.All(b => !b.IsVisible && !b.IsEnabled), "unavailable-comparison-not-actionable");
        foreach (var button in buttons)
        {
            Require(!Peer(button).IsEnabled(), "unavailable-comparison-peer-disabled");
            if (Peer(button).GetPattern(PatternInterface.Invoke) is IInvokeProvider invoker)
            {
                try { invoker.Invoke(); throw new SmokeFailure("disabled-comparison-peer-invoked"); }
                catch (ElementNotEnabledException) { }
            }
        }
    }

    private static T? View<T>(DependencyObject root, object context) where T : FrameworkElement
        => Descendants(root).OfType<T>().SingleOrDefault(v => v.IsVisible && v.IsLoaded && ReferenceEquals(v.DataContext, context));

    private static T? FindAt<T>(DependencyObject root, string id) where T : FrameworkElement
        => Descendants(root).OfType<T>().SingleOrDefault(e => AutomationProperties.GetAutomationId(e) == id);

    private static T At<T>(DependencyObject root, string id) where T : FrameworkElement
        => FindAt<T>(root, id) ?? throw new SmokeFailure("missing-real-automation-control-" + id);

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        var todo = new Stack<DependencyObject>();
        todo.Push(root);
        while (todo.Count > 0)
        {
            var element = todo.Pop();
            yield return element;
            int n = VisualTreeHelper.GetChildrenCount(element);
            for (int i = n - 1; i >= 0; i--) todo.Push(VisualTreeHelper.GetChild(element, i));
        }
    }

    private static AutomationPeer Peer(FrameworkElement element)
        => UIElementAutomationPeer.CreatePeerForElement(element) ??
            throw new SmokeFailure("missing-real-wpf-automation-peer");

    private static void Invoke(Button button)
    {
        Require(button.IsVisible && button.IsEnabled, "not-a-visible-enabled-control");
        var peer = Peer(button);
        Require(peer.IsEnabled() && peer.GetPattern(PatternInterface.Invoke) is IInvokeProvider, "real-button-invoke-pattern");
        ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)!).Invoke();
    }

    private static void Pump(Window window)
    {
        // UI Automation Invoke schedules actual WPF button activation on the input
        // dispatcher. Pump a bounded checkpoint, never send global mouse/keyboard events.
        var frame = new DispatcherFrame();
        window.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
        window.UpdateLayout();
    }

    private static void Wait(Window window, Func<bool> condition, string checkpoint)
    {
        var until = Stopwatch.StartNew();
        do
        {
            Pump(window);
            if (condition()) return;
            Thread.Sleep(10);
        } while (until.Elapsed < TimeSpan.FromSeconds(8));
        throw new SmokeFailure(checkpoint);
    }
}
