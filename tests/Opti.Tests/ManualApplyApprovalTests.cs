using Opti.Analysis;
using Opti.Core.Findings;
using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Services;
using Opti.ViewModels;
using Opti.Workflow;
using Opti.Workflow.Measuring;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class ManualApplyApprovalTests
{
    private const string DisplayFixId = "fixture-display-rate";
    private const string DisplayTarget = "fixture-display";
    private const string Future = "fixture-unselected";
    private const string Option = "DisplayRate";

    [Theory]
    [InlineData("option")]
    [InlineData("profile")]
    [InlineData("selection")]
    [InlineData("page")]
    public async Task ChangedDisplayedInputsInvalidateThePendingApproval(string change)
    {
        using var fixture = new Fixture();
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? text = null;
        fixture.Fake.Confirm = (_, message) =>
        {
            text = message;
            return decision.Task;
        };
        var pending = fixture.Page.ApplyCommand.ExecuteAsync(null);
        try
        {
            Assert.False(pending.IsCompleted);
            Assert.Contains("\"DisplayRate\" = \"120\"", text);
            Assert.Empty(fixture.Display.Writes);
            switch (change)
            {
                case "option": fixture.Session.FixOptions[DisplayFixId][Option] = "144"; break;
                case "profile": fixture.Session.Profile!.Device.Model = "Refreshed synthetic profile"; break;
                case "selection": Assert.Single(fixture.Page.Fixes).IsSelected = false; break;
                case "page": fixture.Main.Navigate(fixture.Main.Home); break;
            }
            decision.SetResult(true);
        }
        finally
        {
            decision.TrySetResult(false);
            await pending;
        }
        Assert.Contains("План изменился", fixture.Main.Toast);
        if (change == "profile") Assert.Contains("Запустите новый анализ", fixture.Main.Toast);
        else Assert.DoesNotContain("Запустите новый анализ", fixture.Main.Toast);
        Assert.Empty(fixture.Display.Writes);
        Assert.Empty(fixture.Fake.Journal.GetAll());
        Assert.False(fixture.Page.IsApplying);
    }

    [Fact]
    public async Task ApprovalUsesTheDisplayedCopyAndKeepsTheUnselectedOptions()
    {
        using var fixture = new Fixture();
        var selected = fixture.Session.FixOptions[DisplayFixId];
        var unselected = fixture.Session.FixOptions[Future];
        fixture.Fake.Confirm = (_, message) =>
        {
            Assert.Contains("Display preset", message);
            Assert.Contains("\"DisplayRate\" = \"120\"", message);
            Assert.DoesNotContain("future-value", message);
            Assert.Empty(fixture.Display.Writes);
            unselected["fixture"] = "future-value-updated";
            return Task.FromResult(true);
        };
        await fixture.Page.ApplyCommand.ExecuteAsync(null);

        Assert.IsType<ApplyViewModel>(fixture.Main.CurrentPage);
        Assert.Equal((DisplayTarget, StateValue.Str("120")), Assert.Single(fixture.Display.Writes));
        Assert.Single(fixture.Fake.Journal.GetAll());
        Assert.NotSame(selected, fixture.Session.FixOptions[DisplayFixId]);
        selected[Option] = "144";
        Assert.Equal("120", fixture.Session.FixOptions[DisplayFixId]["displayrate"]);
        Assert.Same(unselected, fixture.Session.FixOptions[Future]);
        Assert.Equal("future-value-updated", fixture.Session.FixOptions[Future]["fixture"]);
    }

    [Fact]
    public async Task DeclineDoesNotInstallOptionsOrWriteSettings()
    {
        using var fixture = new Fixture();
        var options = fixture.Session.FixOptions;
        fixture.Fake.ConfirmAnswer = false;
        await fixture.Page.ApplyCommand.ExecuteAsync(null);

        Assert.Same(options, fixture.Session.FixOptions);
        Assert.Same(fixture.Page, fixture.Main.CurrentPage);
        Assert.Empty(fixture.Display.Writes);
        Assert.Empty(fixture.Fake.Journal.GetAll());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LoadedEvidenceThatChangesBeforeThePromptRequiresNewAnalysis(bool profile)
    {
        using var fixture = new Fixture();
        int prompts = 0;
        fixture.Fake.Confirm = (_, _) => { prompts++; return Task.FromResult(true); };
        if (profile) fixture.Session.Profile!.Device.Model = "Refreshed synthetic profile";
        else Assert.Single(fixture.Session.Findings).Evidence.Add("Updated synthetic finding");

        await fixture.Page.ApplyCommand.ExecuteAsync(null);

        Assert.Equal(0, prompts);
        Assert.Contains("Запустите новый анализ, затем заново выберите", fixture.Main.Toast);
        Assert.Empty(fixture.Display.Writes);
        Assert.Empty(fixture.Fake.Journal.GetAll());
    }

    [Fact]
    public async Task ChangedOptionAtTheApplyStateBoundaryDoesNotStartWrites()
    {
        using var fixture = new Fixture();
        fixture.Page.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(StrategyViewModel.IsApplying) && fixture.Page.IsApplying)
                fixture.Session.FixOptions[DisplayFixId][Option] = "144";
        };
        await fixture.Page.ApplyCommand.ExecuteAsync(null);

        Assert.Contains("План изменился", fixture.Main.Toast);
        Assert.Empty(fixture.Display.Writes);
        Assert.Empty(fixture.Fake.Journal.GetAll());
        Assert.False(fixture.Page.IsApplying);
    }

    private sealed class DisplayPreset : FixBase
    {
        public override string Id => DisplayFixId;
        public override string Title => "Display preset";
        public override string Explanation => "Synthetic display setting";
        public override FixCategory Category => FixCategory.Display;
        public override bool IsAlreadyApplied(SystemProfile p) => false;

        protected override void Execute(ChangeContext context) => context.Set(ChangeType.Display, DisplayTarget,
            StateValue.Str(context.Options["displayrate"]));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("opti-manual-approval-");
        public ViewModelTests.FakeServices Fake { get; }
        public MainViewModel Main { get; }
        public StrategyViewModel Page => Main.Strategy;
        public TuneSession Session { get; }
        public InMemoryBackend Display => Fake.Map[ChangeType.Display];

        public Fixture()
        {
            Fake = new ViewModelTests.FakeServices(_root.FullName, "laptop-optimus", _ => 8);
            var workflow = new TuneWorkflow(Fake.Settings, Fake.Workflow.Store, Fake.Workflow.BackendsForRollback, Fake.Journal,
                catalog: [new DisplayPreset()]);
            Session = new TuneSession
            {
                Profile = Fake.Profile,
                Findings = [new Finding
                {
                    Id = "fixture-display-finding", Title = "Display preset available", Severity = Severity.Advice,
                    Explanation = "Synthetic setting.", FixIds = [DisplayFixId],
                }],
                FixOptions =
                {
                    [DisplayFixId] = new(StringComparer.OrdinalIgnoreCase) { [Option] = "120" },
                    [Future] = new() { ["fixture"] = "future-value" },
                },
            };
            workflow.Store.Save(Session);
            Main = new MainViewModel(new Services(Fake, workflow)) { Session = Session };
            Main.Navigate(Page);
            Assert.Single(Page.Fixes).IsSelected = true;
            Assert.True(Page.ApplyCommand.CanExecute(null));
        }

        public void Dispose() => _root.Delete(recursive: true);
    }

    private sealed class Services(ViewModelTests.FakeServices fake, TuneWorkflow workflow) : IAppServices
    {
        public TuneWorkflow Workflow => workflow;
        public IChangeJournal Journal => workflow.Journal;
        public OptiSettings Settings => fake.Settings;
        public TweakService Tweaks => fake.Tweaks;
        public string DataDir => fake.DataDir;
        public string ReportsDir => fake.ReportsDir;
        public string AppVersion => fake.AppVersion;
        public string ResumeExePath => fake.ResumeExePath;
        public string? StartupNotice => null;
        public Task<AnalysisResult> AnalyzeAsync(IProgress<string> progress, CancellationToken ct) => fake.AnalyzeAsync(progress, ct);
        public bool IsModeAvailable(MeasureMode mode) => fake.IsModeAvailable(mode);
        public IMeasureRunner CreateRunner(MeasureMode mode) => fake.CreateRunner(mode);
        public void RestartComputer() => fake.RestartComputer();
        public void OpenPath(string url) => fake.OpenPath(url);
        public Task<bool> ConfirmAsync(string title, string message) => fake.ConfirmAsync(title, message);
        public Task<UpdateInfo?> CheckForUpdatesAsync() => Task.FromResult<UpdateInfo?>(null);
        public IReadOnlyList<Opti.Workflow.Cleanup.ICleanupTarget> CleanupTargets() => [];
    }
}
