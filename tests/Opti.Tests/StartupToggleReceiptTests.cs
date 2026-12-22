using Opti.Analysis;
using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Fixes.Backends;
using Opti.Fixes.Services;
using Opti.ViewModels;
using Opti.Workflow;
using Opti.Workflow.Measuring;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class StartupToggleReceiptTests
{
    private const string Private = "private-fixture";
    private const string Unknown = "Состояние не подтверждено";
    private readonly Services _svc = new();

    private static StartupItem Entry(string name, bool enabled = true) => new()
    {
        Name = name, Enabled = enabled, Command = Private,
        ApprovedKey = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run|" + name,
    };

    private GameViewModel Page(params StartupItem[] entries)
    {
        _svc.Inventory = entries;
        var main = new MainViewModel(_svc);
        main.Navigate(main.Game);
        return main.Game;
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void FailedAttemptDoesNotCertifyTheOldCheckboxOrExposeDiagnosticDetails(bool initial, bool afterWrite)
    {
        var entry = Entry(Private, initial);
        if (!initial) _svc.Store.Seed(entry.ApprovedKey!, new(true, "Binary", "03000000"));
        var page = Page(entry);
        var row = Assert.Single(page.StartupItems);
        var labels = new List<string>();
        row.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(row.StateText)) labels.Add(row.StateText); };
        _svc.DenyNext = !afterWrite;
        _svc.DenyReadback = afterWrite;

        row.IsOn = !initial;

        Assert.True(row.CanToggle);
        Assert.Equal(initial, row.IsOn);
        Assert.Equal(Unknown, row.StateText);
        Assert.NotEmpty(labels);
        Assert.All(labels, text => Assert.Equal(Unknown, text));
        Assert.Contains("прежнее положение", row.Error);
        Assert.Equal("Доступно записей: 1. Без подтверждения: 1.", page.StartupSummary);
        Assert.DoesNotContain(Private, row.Error + row.StateText + page.StartupSummary);
        Assert.Equal(1, _svc.Scans);
        Assert.Equal(afterWrite ? 4 : 1, _svc.Reads);
        Assert.Equal(afterWrite ? 1 : 0, _svc.Store.Writes.Count);
        Assert.Equal(afterWrite ? 1 : 0, _svc.Journal.GetAll().Count);
    }

    [Fact]
    public void SuccessClearsOnlyItsRowAndKnownReadOnlyItemsStayInTheSummary()
    {
        var page = Page(Entry("A"), Entry("B"), new StartupItem { Name = "C" });
        var a = page.StartupItems[0];
        var b = page.StartupItems[1];
        var c = page.StartupItems[2];
        Assert.False(c.CanToggle);
        Assert.Equal("Включено · только просмотр", c.StateText);
        _svc.DenyNext = true;
        a.IsOn = false;
        _svc.DenyNext = true;
        b.IsOn = false;
        Assert.Equal("Доступно записей: 3. Без подтверждения: 2. Среди остальных включено: 1 из 1.", page.StartupSummary);

        a.IsOn = false;

        Assert.Null(a.Error);
        Assert.Equal("Выключено", a.StateText);
        Assert.Equal(Unknown, b.StateText);
        Assert.NotNull(b.Error);
        Assert.Equal("Доступно записей: 3. Без подтверждения: 1. Среди остальных включено: 1 из 2.", page.StartupSummary);
        Assert.Equal(a.Item.ApprovedKey, Assert.Single(_svc.Store.Writes).Target);
        Assert.Equal(1, _svc.Scans);
    }

    [Fact]
    public void ExplicitSecondAttemptCanConfirmAMatchWithoutASecondWrite()
    {
        var page = Page(Entry("A"));
        var row = Assert.Single(page.StartupItems);
        _svc.DenyReadback = true;
        row.IsOn = false;
        Assert.Equal(Unknown, row.StateText);

        row.IsOn = false;

        Assert.Null(row.Error);
        Assert.Equal("Выключено", row.StateText);
        Assert.Equal("Включено: 0 из 1 доступных записей", page.StartupSummary);
        Assert.Equal(5, _svc.Reads);
        Assert.Single(_svc.Store.Writes);
        Assert.Single(_svc.Journal.GetAll());
    }

    [Fact]
    public void ExplicitPageReopenUsesFreshInventoryAndLeavesDetachedControlsInert()
    {
        var page = Page(Entry("A"));
        var old = Assert.Single(page.StartupItems);
        _svc.DenyReadback = true;
        old.IsOn = false;
        Assert.Equal(Unknown, old.StateText);
        _svc.Inventory = [Entry("A", false)];

        page.Main.Navigate(page);
        old.IsOn = false;

        Assert.Equal(2, _svc.Scans);
        Assert.Equal("Выключено", Assert.Single(page.StartupItems).StateText);
        Assert.Equal("Включено: 0 из 1 доступных записей", page.StartupSummary);
        Assert.Equal(4, _svc.Reads);
        Assert.Single(_svc.Store.Writes);
    }

    [Fact]
    public void UnavailableInventoryStillHasNoSummaryOrAction()
    {
        _svc.NoInventory = true;
        var page = Page(Entry(Private));
        Assert.Empty(page.StartupItems);
        Assert.Null(page.StartupSummary);
        Assert.Contains("Список недоступен", page.StartupInfo);
        Assert.Equal(0, _svc.Reads);
        Assert.Empty(_svc.Journal.GetAll());
    }

    private sealed class Services : IAppServices, IStateBackend
    {
        private readonly ViewModelTests.FakeServices _fake = new(
            Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")), "desktop-rtx", _ => 8);
        public Services() => Startup = new StartupService(new BackendRegistry([this]), Journal);
        public StartupService Startup { get; }
        public ChangeType Type => ChangeType.Registry;
        public InMemoryBackend Store { get; } = new(ChangeType.Registry);
        public StartupItem[] Inventory { get; set; } = [];
        public int Scans { get; private set; }
        public int Reads { get; private set; }
        public bool DenyNext { get; set; }
        public bool DenyReadback { get; set; }
        public bool NoInventory { get; set; }
        public IReadOnlyList<StartupItem> ReadStartupItems()
        {
            Scans++;
            return NoInventory ? throw new UnauthorizedAccessException(Private) : Inventory;
        }
        public StateValue Read(string target)
        {
            Reads++;
            if (!DenyNext) return Store.Read(target);
            DenyNext = false;
            throw new UnauthorizedAccessException(Private);
        }
        public void Write(string target, StateValue value)
        {
            Store.Write(target, value);
            DenyNext = DenyReadback;
        }

        public TuneWorkflow Workflow => _fake.Workflow;
        public OptiSettings Settings => _fake.Settings;
        public IChangeJournal Journal => _fake.Journal;
        public TweakService Tweaks => _fake.Tweaks;
        public string AppVersion => _fake.AppVersion;
        public string ReportsDir => _fake.ReportsDir;
        public string DataDir => _fake.DataDir;
        public string ResumeExePath => _fake.ResumeExePath;
        public string? StartupNotice => null;
        public Task<AnalysisResult> AnalyzeAsync(IProgress<string> progress, CancellationToken ct) => throw new NotSupportedException();
        public bool IsModeAvailable(MeasureMode mode) => false;
        public IMeasureRunner CreateRunner(MeasureMode mode) => throw new NotSupportedException();
        public void RestartComputer() => throw new NotSupportedException();
        public void OpenPath(string pathOrUrl) => throw new NotSupportedException();
        public Task<bool> ConfirmAsync(string title, string message) => throw new NotSupportedException();
        public Task<UpdateInfo?> CheckForUpdatesAsync() => throw new NotSupportedException();
        public IReadOnlyList<Opti.Workflow.Cleanup.ICleanupTarget> CleanupTargets() => [];
    }
}
