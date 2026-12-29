using Opti.Core.Fixes;
using Opti.Fixes.Backends;
using Opti.ViewModels;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

/// <summary>Actual monitor/Strategy/Apply/file-report commands against invented profiles and in-memory backends.
/// No live Windows process, real change, external report, physical measurement or user directory.</summary>
public sealed class MonitoringReviewedReceiptRouteTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("opti-reviewed-receipt-route-").FullName;
    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public async Task MonitoringOwnerRequiresReviewAndClearsPriorReceiptsBeforeAnotherReviewedApply()
    {
        var monitor = new SyntheticMonitor();
        var host = new ViewModelTests.FakeServices(_root, "laptop-optimus", _ => 16)
        {
            SystemMonitoring = monitor, ReturnMonitoringAnalysis = true,
        };
        var main = new MainViewModel(host);
        int confirmations = 0;
        bool approved = false;
        string? confirmationText = null;
        host.Confirm = (_, message) =>
        {
            confirmations++;
            confirmationText = message;
            return Task.FromResult(approved);
        };

        // The real primary command creates its owner through the normal workflow. The
        // review-only contract must already be saved, not merely held by a view.
        await main.QuickMonitor.StartQuickCommand.ExecuteAsync(null);
        var owner = Assert.IsType<TuneSession>(main.Session);
        Assert.True(owner.MonitoringReviewOnly);
        Assert.True(host.Workflow.Store.Load(owner.Id)!.MonitoringReviewOnly);
        Assert.Equal(SessionStage.Analyzed, owner.Stage);
        Assert.False(owner.AutoMode);
        Assert.False(main.Analysis.CanAutoFix);
        Assert.Empty(main.RecommendedFixes(owner));
        Assert.Null(main.QuickMonitor.PostActionText);
        Assert.Empty(host.Journal.GetAll());
        Assert.False(Directory.Exists(host.ReportsDir));

        // Actual automatic entrypoints refuse a legitimate persisted review-only owner.
        // No tampered session, direct backend write, or unapproved execution is needed.
        await main.StartAutoFlowAsync();
        Assert.Same(main.Home, main.CurrentPage);
        await Assert.ThrowsAsync<InvalidOperationException>(() => main.RunAutoFlowAsync(owner));
        await Assert.ThrowsAsync<InvalidOperationException>(() => main.RunMaximumExtrasAsync(owner));
        await Assert.ThrowsAsync<InvalidOperationException>(() => main.ApplyRecommendedAsync());
        Assert.Empty(host.Journal.GetAll());
        Assert.Empty(owner.SelectedFixIds);
        Assert.Equal(0, confirmations);

        // No reliability evidence: the automatic review shortcut must remain
        // unavailable. Ordinary, explicit manual configuration review still works.
        Assert.False(main.QuickMonitor.HasReviewPlan);
        Assert.False(main.QuickMonitor.ReviewPlanCommand.CanExecute(null));
        Assert.True(main.Nav[2].IsEnabled);
        main.NavigateToCommand.Execute(main.Nav[2]);
        Assert.Same(main.Strategy, main.CurrentPage);
        var chosen = SelectOneDisplayFix(main);
        string selectedTitle = chosen.Title;
        var unselected = main.Strategy.Fixes.FirstOrDefault(x => x.Id != chosen.Id);

        await main.Strategy.ApplyCommand.ExecuteAsync(null); // explicit decline
        Assert.Equal(1, confirmations);
        Assert.Contains(selectedTitle, confirmationText);
        if (unselected is not null) Assert.DoesNotContain(unselected.Title, confirmationText);
        Assert.Same(main.Strategy, main.CurrentPage);
        Assert.Empty(host.Journal.GetAll());
        Assert.Empty(owner.SelectedFixIds);
        Assert.Null(main.QuickMonitor.PostActionText);
        Assert.False(Directory.Exists(host.ReportsDir));

        approved = true;
        await main.Strategy.ApplyCommand.ExecuteAsync(null);
        Assert.Equal(2, confirmations);
        var apply = Assert.IsType<ApplyViewModel>(main.CurrentPage);
        var change = Assert.Single(host.Journal.GetAll());
        Assert.Equal(chosen.Id, change.FixId);
        Assert.Equal(owner.Id, change.SessionId);
        Assert.False(change.RolledBack);
        Assert.Equal(new[] { chosen.Id }, owner.SelectedFixIds);
        Assert.Equal(new[] { chosen.Id }, owner.AppliedFixIds);
        Assert.Single(host.Map[ChangeType.Display].Writes);
        Assert.False(owner.AutoMode);
        Assert.True(host.Workflow.Store.Load(owner.Id)!.MonitoringReviewOnly);
        Assert.False(host.Restarted);
        Assert.Empty(owner.Before);
        Assert.Empty(owner.After);
        Assert.Contains("Подтверждено при применении: 1", main.QuickMonitor.PostActionText);
        Assert.Contains("нет подтверждённого замера до и после", main.QuickMonitor.PostActionText);

        // Invoke the actual export command independently of visual layout. It must use
        // the newly captured Apply receipt, not the proposed plan or a synthetic count.
        string afterApply = await OpenHtml(main, host);
        HtmlField(afterApply, "Рассмотрено действий", 1);
        HtmlField(afterApply, "Подтверждено при применении", 1);
        HtmlField(afterApply, "Не подтверждено повторным чтением", 0);
        Assert.DoesNotContain("<h4>Отдельный откат</h4>", afterApply);
        Assert.DoesNotContain(owner.Id, afterApply, StringComparison.Ordinal);
        Assert.DoesNotContain(System.Net.WebUtility.HtmlEncode(change.Target), afterApply, StringComparison.Ordinal);

        // Only this actual approved receipt is rolled back. The in-memory journal
        // mutates its record flags; an original historical Apply receipt must survive
        // that mutation rather than disappear or be recast as a current setting.
        Assert.True(apply.RollbackCommand.CanExecute(null));
        await apply.RollbackCommand.ExecuteAsync(null);
        Assert.Equal(3, confirmations);
        Assert.True(Assert.Single(host.Journal.GetAll()).RolledBack);
        Assert.Equal(change.Previous ?? change.Before, host.Map[ChangeType.Display].Read(change.Target));
        Assert.Equal(2, host.Map[ChangeType.Display].Writes.Count); // one apply, one explicit rollback
        Assert.Contains("Подтверждено при применении: 1", main.QuickMonitor.PostActionText);
        Assert.Contains("Отдельный откат: восстановлено целей 1", main.QuickMonitor.PostActionText);
        Assert.Contains("Эффект текущего состояния неизвестен", main.QuickMonitor.PostActionText);
        main.QuickMonitor.OpenResultCommand.Execute(null);
        Assert.Same(main.Home, main.CurrentPage);
        string afterRollback = await OpenHtml(main, host);
        HtmlField(afterRollback, "Подтверждено при применении", 1);
        Assert.Contains("<h4>Отдельный откат</h4>", afterRollback);
        Assert.Contains("Эффект текущего состояния неизвестен", afterRollback);
        Assert.DoesNotContain(owner.Id, afterRollback, StringComparison.Ordinal);

        // New owner must reset the *stored* prior receipt, not just hide it while the
        // owner differs. Prove a second reviewed apply can be accepted independently.
        await main.QuickMonitor.StartQuickCommand.ExecuteAsync(null);
        var next = Assert.IsType<TuneSession>(main.Session);
        Assert.NotEqual(owner.Id, next.Id);
        Assert.True(next.MonitoringReviewOnly);
        Assert.Equal(2, monitor.Calls);
        Assert.Null(main.QuickMonitor.PostActionText);
        Assert.Empty(next.SelectedFixIds);
        string fresh = await OpenHtml(main, host);
        Assert.DoesNotContain("<h3>Что удалось подтвердить при применении</h3>", fresh);
        Assert.DoesNotContain("<h4>Отдельный откат</h4>", fresh);
        Assert.DoesNotContain(owner.Id, fresh, StringComparison.Ordinal);

        // No reliability evidence: the automatic review shortcut must remain
        // unavailable. Ordinary, explicit manual configuration review still works.
        Assert.False(main.QuickMonitor.HasReviewPlan);
        Assert.False(main.QuickMonitor.ReviewPlanCommand.CanExecute(null));
        Assert.True(main.Nav[2].IsEnabled);
        main.NavigateToCommand.Execute(main.Nav[2]);
        Assert.Same(main.Strategy, main.CurrentPage);
        var nextChoice = SelectOneDisplayFix(main);
        await main.Strategy.ApplyCommand.ExecuteAsync(null);
        Assert.Equal(4, confirmations);
        Assert.IsType<ApplyViewModel>(main.CurrentPage);
        Assert.Equal(2, host.Journal.GetAll().Count);
        var nextRecord = Assert.Single(host.Journal.GetAll(), row => !row.RolledBack);
        Assert.Equal(next.Id, nextRecord.SessionId);
        Assert.Equal(nextChoice.Id, nextRecord.FixId);
        Assert.Contains("Подтверждено при применении: 1", main.QuickMonitor.PostActionText);
        Assert.DoesNotContain("Отдельный откат", main.QuickMonitor.PostActionText);
        string secondApply = await OpenHtml(main, host);
        HtmlField(secondApply, "Рассмотрено действий", 1);
        HtmlField(secondApply, "Подтверждено при применении", 1);
        Assert.DoesNotContain("<h4>Отдельный откат</h4>", secondApply);
        Assert.DoesNotContain(next.Id, secondApply, StringComparison.Ordinal);
        Assert.Empty(next.Before);
        Assert.Empty(next.After);
        Assert.False(next.AutoMode);
    }

    [Fact]
    public async Task ConfirmedMonitoringBatchStopsBeforeSecondFixWhenFirstFails()
    {
        var host = new ViewModelTests.FakeServices(_root, "laptop-optimus", _ => 16)
        {
            SystemMonitoring = new SyntheticMonitor(), ReturnMonitoringAnalysis = true,
        };
        // Both actual catalog fixes are offered for a known synthetic profile and
        // corresponding emulated settings. No privileged or reboot action is chosen.
        host.Profile.Graphics.GameModeEnabled = false;
        string gameModeTarget = Targets.Reg(@"HKCU\Software\Microsoft\GameBar", "AutoGameModeEnabled");
        host.Map[ChangeType.Registry].Seed(gameModeTarget, StateValue.DWord(0));
        var main = new MainViewModel(host);
        await main.QuickMonitor.StartQuickCommand.ExecuteAsync(null);
        var owner = Assert.IsType<TuneSession>(main.Session);
        Assert.True(owner.MonitoringReviewOnly);
        Assert.False(owner.AutoMode);
        Assert.False(main.QuickMonitor.HasReviewPlan);
        main.NavigateToCommand.Execute(main.Nav[2]);
        Assert.Same(main.Strategy, main.CurrentPage);
        foreach (var row in main.Strategy.Fixes)
            row.IsSelected = row.Id is FixIds.DisplayMaxHz or FixIds.GameModeOn;
        Assert.Equal(new[] { FixIds.DisplayMaxHz, FixIds.GameModeOn }, main.Strategy.SelectedFixes().Select(f => f.Id));
        Assert.All(main.Strategy.SelectedFixes(), fix => { Assert.False(fix.RequiresReboot); Assert.False(fix.TouchesBcd); });
        Assert.True(main.Strategy.ApplyCommand.CanExecute(null));

        int confirmations = 0;
        host.Confirm = (_, message) =>
        {
            confirmations++;
            Assert.All(main.Strategy.Fixes.Where(row => row.IsSelected), row => Assert.Contains(row.Title, message));
            Assert.Empty(host.Journal.GetAll());
            Assert.False(host.Workflow.Store.Load(owner.Id)!.AutomaticApplyPending);
            return Task.FromResult(true);
        };
        var attempts = new List<ChangeType>();
        foreach (var backend in host.Map.Values)
            backend.FailWriteWhen = _ =>
            {
                // The durable interruption marker is written before the first
                // legitimate backend attempt, although this is not an auto cycle.
                var during = host.Workflow.Store.Load(owner.Id)!;
                Assert.True(during.AutomaticApplyPending);
                Assert.True(during.MonitoringReviewOnly);
                Assert.False(during.AutoMode);
                attempts.Add(backend.Type);
                return true;
            };

        await main.Strategy.ApplyCommand.ExecuteAsync(null);
        Assert.Equal(1, confirmations);
        var apply = Assert.IsType<ApplyViewModel>(main.CurrentPage);
        Assert.Equal(new[] { "не применилось", "пропущено" }, apply.Log.Select(row => row.Status));
        Assert.Equal(new[] { ChangeType.Display }, attempts);
        Assert.Equal(StateValue.DWord(0), host.Map[ChangeType.Registry].Read(gameModeTarget));
        Assert.All(host.Map.Values, backend => Assert.Empty(backend.Writes));
        Assert.Empty(host.Journal.GetAll());
        var saved = host.Workflow.Store.Load(owner.Id)!;
        Assert.True(saved.MonitoringReviewOnly);
        Assert.False(saved.AutoMode);
        Assert.False(saved.AutomaticApplyPending); // terminal failure receipt actually persisted
        Assert.False(saved.RebootRequired);
        Assert.Equal(new[] { FixIds.DisplayMaxHz, FixIds.GameModeOn }, saved.SelectedFixIds);
        Assert.Empty(saved.AppliedFixIds);
        Assert.Single(saved.FailedFixes);
        Assert.Empty(saved.After);
        Assert.False(host.Restarted);
    }

    private static FixItem SelectOneDisplayFix(MainViewModel main)
    {
        // The decision engine need not select a default from these observations. Use
        // only an already offered safe catalog fix, explicitly selected by the user.
        var fix = Assert.Single(main.Strategy.Fixes, row => row.Id == FixIds.DisplayMaxHz);
        foreach (var row in main.Strategy.Fixes) row.IsSelected = false;
        Assert.False(fix.RequiresReboot);
        Assert.False(fix.Fix.TouchesBcd);
        fix.IsSelected = true;
        Assert.True(main.Strategy.ApplyCommand.CanExecute(null));
        return fix;
    }

    private static async Task<string> OpenHtml(MainViewModel main, ViewModelTests.FakeServices host)
    {
        int count = host.Opened.Count;
        Assert.True(main.QuickMonitor.OpenHtmlCommand.CanExecute(null));
        await main.QuickMonitor.OpenHtmlCommand.ExecuteAsync(null);
        Assert.Equal(count + 1, host.Opened.Count);
        string path = host.Opened[^1];
        Assert.EndsWith(".html", path);
        Assert.StartsWith(Path.GetFullPath(host.ReportsDir) + Path.DirectorySeparatorChar, path, StringComparison.Ordinal);
        string html = File.ReadAllText(path);
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        return html;
    }

    private static void HtmlField(string html, string label, int value) =>
        Assert.Contains($"<dt>{System.Net.WebUtility.HtmlEncode(label)}</dt><dd>{value}</dd>", html, StringComparison.Ordinal);

    private sealed class SyntheticMonitor : IMonitoringService
    {
        public int Calls;
        public Task<MonitoringResult> RunAsync(MonitoringDuration duration, IProgress<MonitoringProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref Calls);
            var elapsed = TimeSpan.FromMinutes((int)duration);
            var end = DateTimeOffset.UtcNow;
            int samples = (int)duration * 12;
            return Task.FromResult(new MonitoringResult(duration, end - elapsed, end, elapsed, TimeSpan.FromSeconds(5),
                samples, samples, 0, false,
                [new(MonitoringMetric.MemoryUsedPercent, MonitoringAvailability.Available,
                    samples, 0, 0, 0, 70, 75, 80, 100),
                 new(MonitoringMetric.GpuUtilizationPercent, MonitoringAvailability.Unavailable, 0, samples, 0, 0, null, null, null, 0)]));
        }
    }
}
