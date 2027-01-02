using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Opti.App;
using Opti.Tests;
using Opti.ViewModels;
using Opti.ViewportFixture;

namespace Opti.HomeViewportFixture;

public static partial class Program
{
    // Isolated native witness: exact 1044 client, owned synthetic root only, no desktop image or HTML transport.
    // Existing positive compact fixture remains separate, and uses the same bound immutable action route.
    private static int RunAnalysisNoFixWorkspace(FixtureApplication app, string output, ref FixtureStage stage)
    {
        var rows = new List<AnalysisNoFixRow>();
        foreach (bool dark in new[] { false, true })
        {
            stage = FixtureStage.AnalysisNoFixOwner;
            using var scenario = WaitOnSta(AnalysisNoFixViewportOwnedScenario.CreateAsync().WaitAsync(TimeSpan.FromSeconds(20)));
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
            app.VerifyProductionStartupNotEntered();
            ApplyTheme(app, dark);
            scenario.VerifyBeforeExplicitExport();
            var main = scenario.Main;
            var owner = main.Session ?? throw new FixtureInvariantException("Expected exact ordinary no-fix Analysis owner.");
            var window = new MainWindow
            {
                DataContext = main, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.Manual, Left = 0, Top = 0,
                Width = 1044, Height = 709, ShowActivated = true, ShowInTaskbar = false
            };
            try
            {
                stage = FixtureStage.AnalysisNoFixLayout;
                window.Show();
                Require(window.Content is FrameworkElement, "No-fix Analysis root unavailable.");
                var root = (FrameworkElement)window.Content;
                Layout(window);
                VerifyCompactOwner(app, window, root, main, owner, main.Analysis);
                var action = One<Button>(root, "AnalysisPrimaryAction");
                VerifyRadicalAnalysisSurface(root, main, action, false);
                var card = main.Analysis.AnalysisPrimaryAction ?? throw new FixtureInvariantException("Expected current no-fix Analysis action.");
                Require(!card.IsReview && card.Title == "Сохранить HTML-отчёт" && Equals(action.Content, card.Title) &&
                    ReferenceEquals(action.Command, main.Analysis.ExecuteAnalysisPrimaryCommand) && ReferenceEquals(action.CommandParameter, card) &&
                    AutomationProperties.GetName(action) == card.Title && AutomationProperties.GetHelpText(action) == card.Hint && !string.IsNullOrWhiteSpace(card.Hint) &&
                    ReferenceEquals(action.Style, app.Resources["AccentButton"]) && Ancestor<ScrollViewer>(action) is not null &&
                    Descendants(root).OfType<Button>().Count(b => b.IsVisible && ReferenceEquals(b.Style, action.Style)) == 1 &&
                    action.IsEnabled && action.Command.CanExecute(card), "Exact sole no-fix primary action not bound.");
                Require(window.Activate() && ReferenceEquals(Keyboard.Focus(action), action) && window.IsKeyboardFocusWithin,
                    "Actual no-fix WPF keyboard focus unavailable.");
                FocusReachable(window, root, action); // actual WPF focus only, no injected keyboard or mouse
                VerifyCompactOwner(app, window, root, main, owner, main.Analysis);
                var bounds = Bounds(action, root); var clip = ClipFor(action, root);
                var center = new Point(bounds.X+bounds.Width/2, bounds.Y+bounds.Height/2);
                Require(Contains(clip,bounds) && IsWithin(root.InputHitTest(center) as DependencyObject,action),
                    "Actual inline no-fix action is clipped or obscured.");
                // Capture only the shown synthetic Analysis content root, before export leaves any local HTML or toast.
                scenario.VerifyBeforeExplicitExport();
                VerifyCompactOwner(app, window, root, main, owner, main.Analysis);
                var capture = SaveCompactAnalysis(root, output, dark, bounds, clip, noFix: true);
                VerifyCompactOwner(app, window, root, main, owner, main.Analysis);
                Require(ReferenceEquals(Keyboard.FocusedElement, action) &&
                    Contains(ClipFor(action, root), Bounds(action, root)) &&
                    IsWithin(root.InputHitTest(center) as DependencyObject, action), "No-fix capture owner/focus/geometry drifted.");
                var details = One<Expander>(root,"AnalysisDetails");
                var header = HeaderToggle(details); FocusReachable(window,root,header);
                details.IsExpanded=true; Layout(window);
                Require(details.IsExpanded && ReferenceEquals(Keyboard.FocusedElement,header), "No-fix disclosure lost focus.");
                Require(!Descendants(root).OfType<FrameworkElement>().Any(e=>e.IsVisible &&
                    AutomationProperties.GetAutomationId(e)=="AnalysisOptionalReviewRoutes"), "No-fix opened inapplicable review routes.");
                var reportTools = One<FrameworkElement>(root,"AnalysisReportTools");
                var export = Descendants(reportTools).OfType<Button>().Single(b=>ReferenceEquals(b.Command,main.Analysis.ExportShareHtmlCommand));
                FocusReachable(window,root,export); // no command execution here
                FocusReachable(window,root,header); details.IsExpanded=false; Layout(window);
                FocusReachable(window,root,action);
                VerifyCompactOwner(app,window,root,main,owner,main.Analysis);
                // Directly invoke the exact command and token bound to the visible action, not an unrelated service.
                // This is a controlled synthetic explicit UI command, not physical input injection.
                scenario.VerifyBeforeExplicitExport();
                int transitions = scenario.PageTransitionCount;
                stage = FixtureStage.AnalysisNoFixAction;
                Require(ReferenceEquals(main.Analysis.AnalysisPrimaryAction,card) && ReferenceEquals(action.CommandParameter,card) &&
                    ReferenceEquals(action.Command,main.Analysis.ExecuteAnalysisPrimaryCommand) && action.Command.CanExecute(card), "No-fix action token drifted.");
                action.Command.Execute(action.CommandParameter);
                Layout(window);
                VerifyCompactOwner(app, window, root, main, owner, main.Analysis);
                scenario.VerifyAfterExplicitExport(transitions);
                rows.Add(new(dark,Box.Of(bounds),Box.Of(clip),true,true,true,true,true,true,capture));
            }
            finally { window.Close(); }
        }
        stage = FixtureStage.AnalysisNoFixReceipt;
        var expectedFiles = new HashSet<string>(StringComparer.Ordinal)
        {
            "analysis-light-1044x709-nofix.png", "analysis-dark-1044x709-nofix.png"
        };
        var actualFiles = Directory.EnumerateFileSystemEntries(output).Select(Path.GetFileName).ToArray();
        Require(rows.Count == 2 && !rows[0].Dark && rows[1].Dark && rows[0].Capture.Sha256 != rows[1].Capture.Sha256 &&
            rows.Select(row => row.Capture.File).ToHashSet(StringComparer.Ordinal).SetEquals(expectedFiles) &&
            actualFiles.Length == 2 && actualFiles.All(n => n is not null && expectedFiles.Contains(n)),
            "Unexpected no-fix native receipt scope or indistinct theme capture.");
        app.VerifyProductionStartupNotEntered();
        var receipt = new
        {
            schema = "opti.radical-analysis-no-fix-primary-1044.v1", syntheticOnly = true,
            productionStartupInvoked = false, realWindowsSettingsWritten = false, gameFramesMeasured = false,
            desktopCapture = false, fullVisualMatrixQualified = false, screenshotCount = 2, htmlTransported = false,
            nativeKeyInjectionOrFullUiAutomationTested = false, qualifiedViewportWidthDips = 1044, qualifiedViewportHeightDips = 709,
            resourceProjectionSha256 = FixtureResourceProjection.SourceSha256,
            productAssemblySha256 = HashFile(typeof(MainWindow).Assembly.Location),
            viewModelsAssemblySha256 = HashFile(typeof(MainViewModel).Assembly.Location),
            scenarioAssemblySha256 = HashFile(typeof(AnalysisNoFixViewportOwnedScenario).Assembly.Location),
            fixtureAssemblySha256 = HashFile(typeof(Program).Assembly.Location), rows
        };
        using (var report = new FileStream(Path.Combine(output,"receipt.json"),FileMode.CreateNew,FileAccess.Write))
            JsonSerializer.Serialize(report,receipt,new JsonSerializerOptions{WriteIndented=true});
        Console.WriteLine("OPTI_RADICAL_ANALYSIS_NOFIX_1044_V1=PASS;themes=2;captures=2;localReportsVerified=2;syntheticOnly=true;fullMatrix=false");
        return 0;
    }

    private sealed record AnalysisNoFixRow(bool Dark,Box PrimaryBounds,Box EffectiveClip,bool ActualPrimaryFocus,
        bool ExactCommandTokenInvoked,bool RedactedLocalBytesVerified,bool NoStrategyOrPageChange,bool NoSettingEffects,bool DisclosureExportFocusAndNoReviewRoutes,AnalysisCapture Capture);
}
