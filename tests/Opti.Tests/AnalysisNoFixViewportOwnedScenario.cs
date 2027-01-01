using System.ComponentModel;
using System.Text;
using Opti.Core.Fixes;
using Opti.ViewModels;
using Opti.Workflow.Reports;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

/// <summary>Test-only ordinary no-fix Analysis owner for future managed/native WPF acceptance.
/// No production platform services, device access, measurement, settings changes, open/send or real dialog.</summary>
public sealed class AnalysisNoFixViewportOwnedScenario : IDisposable
{
    private const string PrivateLabel = "fixture-private-label-9285";
    private const string PrivateDisplay = "fixture-private-display-1827";
    private const string PrivateError = "fixture-private-collector-path-4713";
    private static readonly string[] PrivateNeedles = [PrivateLabel, PrivateDisplay, PrivateError];
    private readonly string _directory;
    private readonly ViewModelTests.FakeServices _host;
    private readonly TuneSession _owner;
    private readonly byte[] _sessionBytes;
    private readonly string _sessionFile;
    private readonly Func<int> _measureCalls;
    private readonly List<PageViewModel> _pages = [];
    public MainViewModel Main { get; }
    public int PageTransitionCount => _pages.Count;
    public int LocalShareCount => ShareFiles().Length;

    private AnalysisNoFixViewportOwnedScenario(string directory, MainViewModel main,
        ViewModelTests.FakeServices host, TuneSession owner, Func<int> measureCalls)
    {
        _directory = directory; Main = main; _host = host; _owner = owner; _measureCalls = measureCalls;
        _sessionFile = host.Workflow.Store.PathOf(owner.Id);
        _sessionBytes = File.ReadAllBytes(_sessionFile);
        Main.PropertyChanged += ObservePage;
    }

    public static async Task<AnalysisNoFixViewportOwnedScenario> CreateAsync()
    {
        string directory = Directory.CreateTempSubdirectory("opti-analysis-nofix-owned-").FullName;
        MainViewModel? main = null;
        try
        {
            int measures = 0;
            var host = new ViewModelTests.FakeServices(directory, "desktop-rtx", _ => { measures++; return 16; });
            host.Settings.CheckForUpdates = false;
            host.Settings.StartupPassiveObservation = false;
            host.Settings.NetworkCheckInAnalysis = false;
            host.Settings.ExcludedFixIds = host.Workflow.Catalog.Select(f => f.Id).ToList();
            host.Confirm = (_, _) => throw new InvalidOperationException("Read-only no-fix Analysis must not request apply consent.");
            // Fixed synthetic privacy canaries, never real identifying data. The detector still
            // runs through the actual ordinary analysis path with a true empty eligible plan.
            host.Profile.Label = PrivateLabel;
            host.Profile.Device.Model = PrivateLabel;
            Assert.NotEmpty(host.Profile.Displays);
            host.Profile.Displays[0].DeviceName = PrivateDisplay;
            host.Profile.CollectorErrors.Clear();
            host.Profile.CollectorErrors.Add(PrivateError);
            main = new MainViewModel(host);
            var cold = Assert.IsType<HomeViewModel.PrimaryActionCard>(main.Home.PrimaryAction);
            Assert.True(main.Home.ExecutePrimaryCommand.CanExecute(cold));
            await main.Home.ExecutePrimaryCommand.ExecuteAsync(cold);
            Assert.Same(main.Analysis, main.CurrentPage);
            var owner = Assert.IsType<TuneSession>(main.Session);
            var scenario = new AnalysisNoFixViewportOwnedScenario(directory, main, host, owner, () => measures);
            scenario.VerifyBeforeExplicitExport();
            return scenario;
        }
        catch
        {
            main?.QuickMonitor.Shutdown(); main?.Game.Shutdown();
            Directory.Delete(directory, recursive: true); throw;
        }
    }

    private void ObservePage(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.CurrentPage)) _pages.Add(Main.CurrentPage);
    }

    private string[] ShareFiles() => Directory.Exists(_host.ReportsDir)
        ? Directory.GetFiles(_host.ReportsDir, "*", SearchOption.AllDirectories) : [];

    private void VerifyNoSettingEffects()
    {
        Assert.Empty(_host.Journal.GetAll());
        Assert.All(_host.Map.Values, backend => Assert.Empty(backend.Writes));
        Assert.Empty(_host.Opened);
        Assert.False(_host.Restarted);
        Assert.Equal(0, _host.KeepAwakeCalls);
        Assert.Equal(0, _measureCalls());
        Assert.Equal(0, _host.MonitoringAnalyses);
        Assert.False(Main.QuickMonitor.IsRunning);
    }

    private void VerifyExactOriginalOwner()
    {
        Assert.Same(Main.Analysis, Main.CurrentPage);
        Assert.Same(_owner, Main.Session);
        Assert.False(_owner.MonitoringReviewOnly);
        Assert.NotEmpty(_owner.Findings); // true no eligible fix, not invented all-clear
        Assert.Empty(_host.Workflow.BuildPlan(_owner).Fixes);
        Assert.Empty(_owner.SelectedFixIds);
        Assert.Empty(_owner.AppliedFixIds);
        Assert.Empty(_owner.Before);
        Assert.Empty(_owner.After);
        Assert.False(Main.Analysis.CanAutoFix);
        Assert.Equal(0, Main.Analysis.RecommendedCount);
        Assert.Contains(PrivateError, Main.Analysis.Errors);
        Assert.Contains("Проверка неполная", Main.Analysis.Summary);
        Assert.Equal(_sessionBytes, File.ReadAllBytes(_sessionFile));
        Assert.Equal(_sessionFile, Assert.Single(Directory.GetFiles(Path.Combine(_host.DataDir, "sessions"), "*.json")));
        Assert.DoesNotContain(_pages, page => ReferenceEquals(page, Main.Strategy));
        VerifyNoSettingEffects();
    }

    public void VerifyBeforeExplicitExport()
    {
        VerifyExactOriginalOwner();
        var card = Main.Analysis.AnalysisPrimaryAction;
        Assert.NotNull(card);
        Assert.Equal("Сохранить HTML-отчёт", card.Title);
        Assert.False(card.IsReview);
        Assert.True(Main.Analysis.ExecuteAnalysisPrimaryCommand.CanExecute(card));
        Assert.Empty(ShareFiles()); // merely displaying/focusing the card must not export
        Assert.Null(Main.Analysis.RevealShareCopyText);
    }

    /// <summary>After the actual bound command was explicitly executed. Bytes stay local;
    /// the future native receipt should retain only typed flags/counts, never the HTML or path.</summary>
    public void VerifyAfterExplicitExport(int transitionsBefore)
    {
        VerifyExactOriginalOwner();
        Assert.Equal(transitionsBefore, PageTransitionCount);
        string file = Assert.Single(ShareFiles());
        Assert.Equal(Path.GetFullPath(Path.Combine(_host.ReportsDir, "share", "Opti-summary.html")), Path.GetFullPath(file));
        byte[] expected = Encoding.UTF8.GetBytes(HtmlReport.Build(new ReportData
        {
            Session = _owner, Catalog = _host.Workflow.Catalog, AppVersion = _host.AppVersion, RedactPersonalData = true,
        }));
        Assert.Equal(expected, File.ReadAllBytes(file));
        string html = File.ReadAllText(file);
        Assert.Contains("сокращённая версия", html);
        Assert.Contains("Профиль ПК", html);
        Assert.Contains("Проверка неполная", html);
        foreach (string needle in PrivateNeedles.Append(_owner.Id))
        {
            Assert.DoesNotContain(needle, html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(needle, Path.GetFileName(file), StringComparison.OrdinalIgnoreCase);
        }
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Ничего не отправлено", Main.Toast);
        Assert.Contains("Opti-summary.html", Main.Analysis.RevealShareCopyText);
    }

    public void ChangePolicyWithoutRefreshingDisplayedCard()
    {
        VerifyBeforeExplicitExport();
        _host.Settings.ExcludedFixIds = _host.Settings.ExcludedFixIds.Where(id => id != FixIds.GameModeOn).ToList();
        Assert.Contains(_host.Workflow.BuildPlan(_owner).Fixes, planned => planned.Fix.Id == FixIds.GameModeOn);
    }

    public async Task ReplaceOwnerThroughActualAnalysisAsync()
    {
        VerifyBeforeExplicitExport();
        Main.NavigateToCommand.Execute(Main.Nav[0]);
        Assert.Same(Main.Home, Main.CurrentPage);
        Assert.True(Main.Home.AnalyzeCommand.CanExecute(null));
        await Main.Home.AnalyzeCommand.ExecuteAsync(null);
        Assert.Same(Main.Analysis, Main.CurrentPage);
        Assert.NotSame(_owner, Main.Session);
    }

    public sealed record StaleWitness(TuneSession CurrentOwner, string CurrentSessionFile,
        byte[] CurrentSessionBytes, int Sessions, int PageTransitions, int Reports);

    public StaleWitness CaptureStaleWitness()
    {
        Assert.Same(Main.Analysis, Main.CurrentPage);
        var owner = Assert.IsType<TuneSession>(Main.Session);
        string path = _host.Workflow.Store.PathOf(owner.Id);
        return new(owner, path, File.ReadAllBytes(path), Directory.GetFiles(Path.Combine(_host.DataDir, "sessions"), "*.json").Length,
            PageTransitionCount, LocalShareCount);
    }

    public void VerifyStaleInvocationRejected(StaleWitness witness)
    {
        Assert.Same(Main.Analysis, Main.CurrentPage);
        Assert.Same(witness.CurrentOwner, Main.Session);
        Assert.Equal(witness.PageTransitions, PageTransitionCount);
        Assert.Equal(witness.Reports, LocalShareCount);
        Assert.Equal(witness.Sessions, Directory.GetFiles(Path.Combine(_host.DataDir, "sessions"), "*.json").Length);
        Assert.Equal(witness.CurrentSessionBytes, File.ReadAllBytes(witness.CurrentSessionFile));
        Assert.Equal(_sessionBytes, File.ReadAllBytes(_sessionFile));
        Assert.DoesNotContain(_pages, page => ReferenceEquals(page, Main.Strategy));
        VerifyNoSettingEffects();
    }

    public void Dispose()
    {
        Main.PropertyChanged -= ObservePage;
        Main.QuickMonitor.Shutdown(); Main.Game.Shutdown();
        Directory.Delete(_directory, recursive: true);
    }
}

public sealed class AnalysisNoFixViewportOwnedScenarioTests
{
    [Fact]
    public async Task ActualNoFixPrimaryExplicitlySavesOnlyLocalRedactedHtmlWithoutNavigation()
    {
        using var scenario = await AnalysisNoFixViewportOwnedScenario.CreateAsync().WaitAsync(TimeSpan.FromSeconds(15));
        scenario.VerifyBeforeExplicitExport();
        var card = scenario.Main.Analysis.AnalysisPrimaryAction!;
        int transitions = scenario.PageTransitionCount;
        scenario.Main.Analysis.ExecuteAnalysisPrimaryCommand.Execute(card);
        scenario.VerifyAfterExplicitExport(transitions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StaleNoFixPrimaryAfterActualOwnerOrPolicyDriftCannotExportOrOpenStrategy(bool replaceOwner)
    {
        using var scenario = await AnalysisNoFixViewportOwnedScenario.CreateAsync().WaitAsync(TimeSpan.FromSeconds(15));
        var page = scenario.Main.Analysis;
        var displayed = page.AnalysisPrimaryAction!;
        if (replaceOwner) await scenario.ReplaceOwnerThroughActualAnalysisAsync();
        else scenario.ChangePolicyWithoutRefreshingDisplayedCard();
        var witness = scenario.CaptureStaleWitness();
        Assert.False(page.ExecuteAnalysisPrimaryCommand.CanExecute(displayed));
        page.ExecuteAnalysisPrimaryCommand.Execute(displayed); // deliberate invocation despite disabled stale token
        scenario.VerifyStaleInvocationRejected(witness);
    }

    [Fact]
    public async Task PositiveAnalysisPrimaryNavigatesToExactReviewOwnerWithoutExportOrSettingsWrites()
    {
        string directory = Directory.CreateTempSubdirectory("opti-analysis-positive-owned-").FullName;
        MainViewModel? main = null;
        try
        {
            int measures = 0;
            var host = new ViewModelTests.FakeServices(directory, "desktop-rtx", _ => { measures++; return 16; });
            host.Settings.CheckForUpdates = false; host.Settings.StartupPassiveObservation = false;
            host.Confirm = (_, _) => throw new InvalidOperationException("Review is navigation, not apply consent.");
            main = new MainViewModel(host);
            var cold = Assert.IsType<HomeViewModel.PrimaryActionCard>(main.Home.PrimaryAction);
            await main.Home.ExecutePrimaryCommand.ExecuteAsync(cold);
            Assert.Same(main.Analysis, main.CurrentPage);
            var owner = Assert.IsType<TuneSession>(main.Session);
            Assert.NotEmpty(host.Workflow.BuildPlan(owner).Fixes);
            var card = main.Analysis.AnalysisPrimaryAction;
            Assert.NotNull(card);
            Assert.Equal("Посмотреть исправления", card.Title);
            Assert.True(card.IsReview);
            Assert.True(main.Analysis.ExecuteAnalysisPrimaryCommand.CanExecute(card));
            main.Analysis.ExecuteAnalysisPrimaryCommand.Execute(card);
            Assert.Same(main.Strategy, main.CurrentPage);
            Assert.Same(owner, main.Session);
            Assert.Empty(host.Journal.GetAll());
            Assert.All(host.Map.Values, backend => Assert.Empty(backend.Writes));
            Assert.Empty(host.Opened);
            Assert.False(host.Restarted);
            Assert.Equal(0, measures);
            Assert.False(Directory.Exists(host.ReportsDir) && Directory.GetFiles(host.ReportsDir, "*", SearchOption.AllDirectories).Length != 0);
        }
        finally { main?.QuickMonitor.Shutdown(); main?.Game.Shutdown(); Directory.Delete(directory, recursive: true); }
    }
}
