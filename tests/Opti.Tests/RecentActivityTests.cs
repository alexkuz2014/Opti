using Opti.Analysis;
using Opti.Analysis.Collectors;
using Opti.Core.Fixes;
using Opti.Fixes.Services;
using Opti.ViewModels;
using Opti.Workflow;
using Opti.Workflow.Measuring;
using Opti.Workflow.Sessions;
using Registration = Opti.Analysis.Collectors.RecentSoftwareInventory.Registration;

namespace Opti.Tests;

public sealed class RecentActivityTests : IDisposable
{
    private static readonly DateOnly Today = new(2026, 3, 8);
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("opti-recent-");
    private readonly ViewModelTests.FakeServices _fake;
    private readonly Services _services;
    private readonly MainViewModel _main;
    private readonly Clock _clock = new();

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 3, 8, 11, 15, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
        public override TimeZoneInfo LocalTimeZone { get; } =
            TimeZoneInfo.CreateCustomTimeZone("local", TimeSpan.FromHours(2), "local", "local");
    }

    public RecentActivityTests()
    {
        _fake = new(_root.FullName, "laptop-optimus", _ => 8);
        _services = new(_fake);
        _main = new(_services);
    }

    public void Dispose() => _root.Delete(true);

    private RecentActivityViewModel Show()
    {
        var page = new SoftwareViewModel(_main, clock: _clock);
        _main.Navigate(page);
        return page.Recent;
    }

    private ChangeRecord Add(DateTimeOffset when, string id = FixIds.GameModeOn)
    {
        var record = new ChangeRecord
        {
            Timestamp = when, FixId = id, Type = ChangeType.Registry, Target = @"C:\fixture-private",
            Before = StateValue.Str("fixture-private"), After = StateValue.Str("fixture-private-after"),
            SessionId = "fixture-private-session",
        };
        _fake.Journal.Append(record);
        return record;
    }

    private void ReadOnly()
    {
        Assert.Empty(_fake.Opened);
        Assert.False(_fake.Restarted);
        Assert.All(_fake.Map.Values, backend => Assert.Empty(backend.Writes));
        Assert.False(Directory.Exists(_fake.ReportsDir));
        Assert.Null(_main.Session);
        Assert.Equal(0, _services.Confirmations);
    }

    [Fact]
    public void StrictLocalDatesDeduplicateAcrossViewsWithoutAssumingInstallation()
    {
        var views = new HashSet<(bool User, bool View64)>();
        var report = RecentSoftwareInventory.Inspect(Today.AddDays(-1), Today, true, (user, view64) =>
        {
            views.Add((user, view64));
            if (user && view64) throw new UnauthorizedAccessException("fixture-private");
            if (view64) return [new("20260307", "Game"), new("20260301", "Sound"), null];
            if (user) return [new("20260307", "Game"), new("20260308", "after"), new("20260228", "old")];
            return [new("20260229", "invalid"), new(null, "missing"), new("2026-03-07", "format"),
                new("20260309", "future"), new("20260307",""), new("20260307", @"C:\fixture-private"),
                new("20260307", "https://fixture.invalid"), new("20260307", "line\nbreak")];
        });
        Assert.NotNull(report);
        Assert.Equal(4, views.Count);
        Assert.Equal(["Game", "Sound"], report.Entries.Select(e => e.Name));
        Assert.Equal(4, report.Undated);
        Assert.Equal(4, report.HiddenNames);
        Assert.True(report.Incomplete);
    }

    [Fact]
    public void RejectsUnknownSourceAndInvalidPeriodsWithoutGuessing()
    {
        Assert.Null(RecentSoftwareInventory.Inspect(Today, Today, true, (_, _) => throw new IOException()));
        Assert.Null(RecentSoftwareInventory.Inspect(Today, Today, false, (_, _) => [null]));
        foreach (var day in new[] { Today.AddDays(1), Today.AddDays(-30), DateOnly.MinValue })
            Assert.Null(RecentSoftwareInventory.Inspect(day, Today, true, (_, _) => throw new Exception("no read")));
        int calls = 0;
        var empty = RecentSoftwareInventory.Inspect(Today.AddDays(-29), Today, false, (_, view64) =>
        {
            calls++;
            Assert.False(view64);
            return [];
        });
        Assert.Equal(2, calls);
        Assert.NotNull(empty);
        Assert.Empty(empty.Entries);
        Assert.False(empty.Incomplete);
    }

    [Fact]
    public void ALongBranchIsBoundedAndNotDescribedAsComplete()
    {
        var read = 0;
        IEnumerable<Registration?> Long()
        {
            while (++read < 5000) yield return new("20260308", "One");
        }
        var report = RecentSoftwareInventory.Inspect(Today, Today, false, (user, _) => user ? Long() : []);
        Assert.NotNull(report);
        Assert.True(report.Incomplete);
        Assert.Single(report.Entries);
        Assert.InRange(read, 1, 2049);
    }

    [Fact]
    public async Task RealHomeRouteDoesNotCheckUntilAskedAndNeverAppliesOrOpensAnything()
    {
        _main.Home.OpenSoftwareCommand.Execute(null);
        var page = Assert.IsType<SoftwareViewModel>(_main.CurrentPage);
        var vm = page.Recent;
        Assert.False(vm.HasResult);
        Assert.Equal(30, vm.Days.Count);
        Assert.Empty(_services.Calls);
        Assert.Empty(_services.DefenderCalls);
        Assert.Equal(0, _services.JournalReads);
        Assert.False(vm.OpenSecurityCommand.CanExecute(null));
        vm.OpenSecurityCommand.Execute(null);
        vm.SelectedDay = vm.Days[4];
        _services.ReadDefender = d => new(d, true, true, 3, 1);
        var selected = vm.SelectedDay.Day;
        _services.Read = d => RecentSoftwareInventory.Inspect(d, d, false,
            (_, _) => [new(d.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture), "Game")]);
        await vm.CheckCommand.ExecuteAsync(null);

        Assert.Equal(selected, Assert.Single(_services.Calls));
        Assert.Equal(selected, Assert.Single(_services.DefenderCalls));
        Assert.Contains("антивирус — вкл.", vm.DefenderStatus);
        Assert.Contains("по данным Defender: 3", vm.DefenderSummary);
        Assert.Contains("за выбранную неделю: 1", vm.DefenderSummary);
        Assert.Equal("Game", Assert.Single(vm.Events).Title);
        Assert.True(vm.HasResult);
        Assert.False(vm.HasHistory);
        Assert.False(vm.OpenHistoryCommand.CanExecute(null));
        Assert.Equal(1, _services.JournalReads);
        Assert.Null(page.RuntimeNote);
        Assert.Empty(page.RuntimeRows);
        vm.HideCommand.Execute(null);
        Assert.Empty(vm.Events);
        Assert.Null(vm.SoftwareSummary);
        Assert.Null(vm.DefenderSummary);
        Assert.Null(vm.DefenderStatus);
        vm.OpenSecurityCommand.Execute(null);
        Assert.False(vm.HasResult);
        Assert.Empty(_fake.Journal.GetAll());
        ReadOnly();
    }

    [Fact]
    public async Task WeekEndsOnSelectedDayUsesLocalDatesAndDisplaysOnlyKnownLabels()
    {
        var vm = Show();
        vm.SelectedDay = vm.Days[1]; // 1–7 March inclusive, local UTC+2
        _services.Read = d => RecentSoftwareInventory.Inspect(d, Today, false, (user, _) => user ?
            [new("20260307", "Game"), new("20260306", "Audio"), new("20260308", "outside")] : []);
        var midnight = new DateTimeOffset(2026, 2, 28, 22, 0, 0, TimeSpan.Zero);
        var first = Add(midnight);
        _fake.Journal.MarkRolledBack(first.Id, _clock.Now);
        var active = Add(midnight.AddHours(1));
        Add(midnight.AddTicks(-1), "fixture-private-old");
        Add(midnight.AddDays(7), "fixture-private-new");
        Add(midnight.AddDays(7).AddTicks(-1), "fixture-private-id");
        Add(_clock.Now.AddMinutes(1));

        await vm.CheckCommand.ExecuteAsync(null);

        Assert.Equal("7 дней: 01.03.2026 – 07.03.2026 включительно.", vm.Period);
        Assert.Equal([7, 7, 6, 1], vm.Events.Select(r => r.Day.Day));
        var last = vm.Events.Last();
        Assert.Contains("игровой режим", last.Title);
        Assert.Contains("01:00", last.Detail);
        Assert.Contains("Записей: 2", last.Detail);
        Assert.Contains("снято с учёта: 1", last.Detail);
        Assert.Contains("Другая запись Opti", vm.Events.Select(r => r.Title));
        Assert.Contains("не удалось проверить", vm.JournalSummary);
        Assert.DoesNotContain("fixture-private", string.Join(" ", vm.Events));
        Assert.False(active.RolledBack);
        Assert.True(vm.OpenHistoryCommand.CanExecute(null));
        vm.OpenHistoryCommand.Execute(null);
        Assert.Same(_main.History, _main.CurrentPage);
        Assert.Empty(vm.Events);
        Assert.False(active.RolledBack);
        Assert.Equal(6, _fake.Journal.GetAll().Count);
        ReadOnly();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task DeniedSourceDoesNotEraseOtherEvidenceOrLeakDetails(bool denyPrograms, bool denyJournal)
    {
        Add(_clock.Now);
        _services.Read = d => denyPrograms ? throw new UnauthorizedAccessException("fixture-private")
            : RecentSoftwareInventory.Inspect(d, Today, false, (_, _) => [new("20260308", "Player")]);
        _services.DenyJournal = denyJournal;
        var vm = Show();
        await vm.CheckCommand.ExecuteAsync(null);

        Assert.True(vm.HasResult);
        Assert.Equal(!denyJournal, vm.HasHistory);
        Assert.Equal(denyPrograms, vm.SoftwareSummary!.Contains("недоступны"));
        Assert.Equal(denyJournal, vm.JournalSummary!.Contains("недоступен"));
        Assert.Equal(denyPrograms && denyJournal ? 0 : 1, vm.Events.Count);
        Assert.DoesNotContain("fixture-private", vm.JournalSummary + vm.SoftwareSummary + _main.Toast);
        Assert.Single(_services.Calls);
        Assert.Equal(1, _services.JournalReads);
        ReadOnly();
    }

    [Theory]
    [InlineData(true, 0, true, true, "журнал защиты")]
    [InlineData(false, 0, true, true, "историю Opti")]
    [InlineData(false, 1, true, true, "знакомой программе")]
    [InlineData(false, 0, false, false, "Часть данных недоступна")]
    [InlineData(false, 0, false, true, "нет доступных записей")]
    public async Task NextStepUsesOnlyObservedSourcesAndDoesNotRunANewAction(bool threats, int journalDayOffset,
        bool ordinaryEvents, bool programsReadable, string expected)
    {
        var vm = Show();
        if (ordinaryEvents)
            Add(_clock.Now.AddDays(-journalDayOffset));
        _services.Read = d => !programsReadable ? null : RecentSoftwareInventory.Inspect(d, d, false,
            (_, _) => ordinaryEvents ? [new("20260308", "Game")] : []);
        _services.ReadDefender = d => new(d, true, true, threats ? 1 : 0, 0);

        Assert.Null(vm.NextStep);
        await vm.CheckCommand.ExecuteAsync(null);

        Assert.True(vm.HasResult);
        Assert.Contains(expected, vm.NextStep);
        Assert.DoesNotContain("fixture-private", vm.NextStep);
        Assert.Equal(1, _services.JournalReads);
        Assert.Single(_services.Calls);
        Assert.Single(_services.DefenderCalls);
        vm.SelectedDay = vm.Days[1];
        Assert.Null(vm.NextStep);
        Assert.False(vm.HasResult);
        Assert.Null(_main.Session);
        ReadOnly();
    }

    [Fact]
    public async Task ManyProgramsDoNotHideJournalAndDateChangeForgetsResults()
    {
        var vm = Show();
        var original = Add(_clock.Now);
        Add(_clock.Now, "another").Id = original.Id;
        Add(_clock.Now, "another");
        _services.Read = d => RecentSoftwareInventory.Inspect(d, Today, false,
            (_, _) => Enumerable.Range(1, 25).Select(n => new Registration("20260308", "App " + n)));
        await vm.CheckCommand.ExecuteAsync(null);

        Assert.Contains("8 из 25", vm.SoftwareSummary);
        Assert.Contains("не удалось проверить", vm.JournalSummary);
        Assert.Equal(9, vm.Events.Count);
        Assert.Single(vm.Events, x => x.Source.Contains("Opti"));
        vm.SelectedDay = vm.Days[1];
        Assert.False(vm.HasHistory);
        Assert.False(vm.HasResult);
        Assert.Null(vm.JournalSummary);
        Assert.Null(vm.DefenderSummary);
        Assert.Null(vm.DefenderStatus);
        Assert.Empty(vm.Events);
        Assert.Single(_services.Calls);
        ReadOnly();
    }

    [Fact]
    public async Task StaleTodayAcrossMidnightAsksForReviewBeforeAnyRead()
    {
        var vm = Show();
        _clock.Now = _clock.Now.AddDays(1);
        await vm.CheckCommand.ExecuteAsync(null);
        Assert.Equal(Today.AddDays(1), vm.SelectedDay!.Day);
        Assert.Empty(_services.Calls);
        Assert.Empty(_services.DefenderCalls);
        Assert.Equal(0, _services.JournalReads);
        Assert.Contains("дат обновлён", _main.Toast);
        Assert.False(vm.HasResult);
    }

    [Fact]
    public async Task WhileCheckingSecondClickNavigationAndStaleResultsAreGuarded()
    {
        _main.Home.OpenSoftwareCommand.Execute(null);
        var vm = _main.Software.Recent;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var proceed = new ManualResetEventSlim(false);
        _services.Read = _ =>
        {
            started.SetResult();
            if (!proceed.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            return null;
        };
        var task = vm.CheckCommand.ExecuteAsync(null);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(vm.IsBusy);
            Assert.False(vm.CheckCommand.CanExecute(null));
            Assert.False(vm.OpenHistoryCommand.CanExecute(null));
            Assert.False(vm.OpenSecurityCommand.CanExecute(null));
            vm.OpenSecurityCommand.Execute(null);
            _main.NavigateToCommand.Execute(_main.Nav[0]);
            Assert.Same(_main.Software, _main.CurrentPage);
            Assert.Contains("Дождитесь", _main.Toast);
            vm.SelectedDay = vm.Days[1]; // even if changed programmatically
        }
        finally { proceed.Set(); await task; }
        Assert.False(vm.HasResult);
        Assert.True(vm.IsIdle);
        Assert.Null(vm.DefenderSummary);
        Assert.Null(vm.DefenderStatus);
        Assert.Empty(vm.Events);
        Assert.Single(_services.Calls);
        Assert.Equal(1, _services.JournalReads);
        ReadOnly();
    }

    [Fact]
    public async Task DeniedOrWrongWeekDoesNotEraseJournalLeakNamesOrClaimSafety()
    {
        Add(_clock.Now);
        var vm = Show();
        _services.ReadDefender = _ => throw new UnauthorizedAccessException(@"C:\fixture-private\ThreatName");
        await vm.CheckCommand.ExecuteAsync(null);

        Assert.Single(vm.Events);
        Assert.Contains("недоступны", vm.DefenderStatus);
        Assert.DoesNotContain("fixture-private", vm.DefenderStatus + vm.DefenderSummary + _main.Toast);
        Assert.DoesNotContain("ThreatName", vm.DefenderStatus + vm.DefenderSummary + _main.Toast);

        _services.ReadDefender = d => new(d.AddDays(-1), true, true, 0, null);
        await vm.CheckCommand.ExecuteAsync(null);
        Assert.Contains("недоступны", vm.DefenderStatus);
        Assert.DoesNotContain("нет активных", vm.DefenderSummary);
        ReadOnly();
    }

    [Fact]
    public async Task PartialEvidenceAndEmptyResponseAreDifferentAndDoNotImplyACleanPc()
    {
        var vm = Show();
        _services.ReadDefender = d => new(d, false, null, null, null);
        await vm.CheckCommand.ExecuteAsync(null);
        Assert.Contains("антивирус — выкл.", vm.DefenderStatus);
        Assert.Contains("реальном времени — нет данных", vm.DefenderStatus);
        Assert.Contains("другой антивирус", vm.DefenderStatus);
        Assert.Contains("Нет данных", vm.DefenderSummary);

        _services.ReadDefender = d => new(d, true, false, 0, null);
        await vm.CheckCommand.ExecuteAsync(null);
        Assert.Contains("реальном времени — выкл.", vm.DefenderStatus);
        Assert.Contains("не гарантия безопасности", vm.DefenderSummary);

        _services.ReadDefender = d => new(d, null, null, 2, null);
        await vm.CheckCommand.ExecuteAsync(null);
        Assert.Contains("по данным Defender: 2", vm.DefenderSummary);
        Assert.Contains("не удалось", vm.DefenderSummary);
        ReadOnly();
    }

    [Fact]
    public async Task OnlyExplicitNavigationOpensTheFixedWindowsSecuritySettingsPage()
    {
        var vm = Show();
        vm.OpenSecurityCommand.Execute(null);
        await vm.CheckCommand.ExecuteAsync(null);
        ReadOnly();
        Assert.True(vm.OpenSecurityCommand.CanExecute(null));
        vm.OpenSecurityCommand.Execute(@"C:\fixture-private");
        Assert.Equal("ms-settings:windowsdefender", Assert.Single(_fake.Opened));
        _main.Navigate(_main.Home);
        vm.OpenSecurityCommand.Execute(null);
        Assert.Single(_fake.Opened);
        Assert.Empty(_fake.Journal.GetAll());
        Assert.Equal(0, _services.Confirmations);
    }

    private sealed class Services(ViewModelTests.FakeServices fake) : IAppServices
    {
        public Func<DateOnly, RecentSoftwareInventory?> Read { get; set; } = _ => null;
        public List<DateOnly> Calls { get; } = [];
        public Func<DateOnly, DefenderEvidence?> ReadDefender { get; set; } = _ => null;
        public List<DateOnly> DefenderCalls { get; } = [];
        public Task<DefenderEvidence?> ReadDefenderAsync(DateOnly through)
        {
            DefenderCalls.Add(through);
            return Task.FromResult(ReadDefender(through));
        }
        public int JournalReads { get; private set; }
        public bool DenyJournal { get; set; }
        public int Confirmations { get; private set; }
        public RecentSoftwareInventory? ReadRecentSoftware(DateOnly through)
        {
            Calls.Add(through);
            return Read(through);
        }
        public IChangeJournal Journal
        {
            get
            {
                JournalReads++;
                return DenyJournal ? throw new IOException("fixture-private") : fake.Journal;
            }
        }
        public TuneWorkflow Workflow => fake.Workflow;
        public TweakService Tweaks => fake.Tweaks;
        public OptiSettings Settings => fake.Settings;
        public string AppVersion => fake.AppVersion;
        public string DataDir => fake.DataDir;
        public string ReportsDir => fake.ReportsDir;
        public string ResumeExePath => fake.ResumeExePath;
        public string? StartupNotice => null;
        public Task<AnalysisResult> AnalyzeAsync(IProgress<string> progress, CancellationToken ct) => throw new NotSupportedException();
        public bool IsModeAvailable(MeasureMode mode) => false;
        public IMeasureRunner CreateRunner(MeasureMode mode) => throw new NotSupportedException();
        public void RestartComputer() => fake.RestartComputer();
        public void OpenPath(string pathOrUrl) => fake.OpenPath(pathOrUrl);
        public Task<bool> ConfirmAsync(string title, string message)
        {
            Confirmations++;
            return Task.FromResult(false);
        }
        public Task<UpdateInfo?> CheckForUpdatesAsync() => throw new NotSupportedException();
        public IReadOnlyList<Opti.Workflow.Cleanup.ICleanupTarget> CleanupTargets() => [];
    }
}
