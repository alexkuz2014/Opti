using Opti.Native;
using Opti.ViewModels;
using Opti.Workflow.Adaptive;
using Opti.Workflow.Adaptive.EcoQos;
using Opti.Workflow.Monitoring;

namespace Opti.Tests;

public sealed partial class ClosedLoopTrialCoordinatorTests
{
    private static readonly TimeSpan UiDeadline = TimeSpan.FromSeconds(15);

    // Reuse the exact already accepted synthetic receipt in the actual Brain
    // entry. No second VM approval engine, fabricated UI state or native target.
    private sealed class AcceptedBrainService(ClosedLoopTrialAdmission accepted) : IBrainMonitoringService
    {
        internal int Calls;
        public Task<BrainObservationResult> RunBrainAsync(BrainObservationBudget budget,
            IProgress<BrainObservationProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            return Task.FromResult(accepted.Brain);
        }
        public Task<MonitoringResult> RunAsync(MonitoringDuration duration,
            IProgress<MonitoringProgress>? progress = null, CancellationToken cancellationToken = default) =>
            throw new Xunit.Sdk.XunitException("The smart check must use the existing Brain entry.");
    }

    private sealed class AcceptedReliability(ClosedLoopTrialAdmission accepted) : IReliabilityEvidenceService
    {
        public Task<ReliabilityResult> ReadAsync(DateTimeOffset start, DateTimeOffset end, CancellationToken ct = default)
        {
            Assert.Equal(accepted.Final.StartedUtc, start);
            Assert.Equal(accepted.Final.EndedUtc, end);
            return Task.FromResult(accepted.Reliability);
        }
    }

    private sealed class UiContext : IDisposable
    {
        private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("opti-closed-loop-ui-");
        internal readonly Fixture F = new();
        internal readonly MainViewModel Main;
        internal readonly ViewModelTests.FakeServices Host;
        internal readonly AcceptedBrainService Monitor;
        internal int InitialConfirmations;
        private ClosedLoopTrialCoordinator? _actor;
        internal UiContext()
        {
            Monitor = new(F.Admission);
            Host = new(_temp.FullName, "desktop-rtx", _ => 16)
            {
                SystemMonitoring = Monitor,
                ReliabilityEvidence = new AcceptedReliability(F.Admission),
                MonitoringClock = F.Clock,
                Confirm = (_, _) =>
                {
                    InitialConfirmations++;
                    return Task.FromResult(true);
                },
            };
            Main = new(Host);
        }

        internal async Task ObserveAsync(ClosedLoopTrialCoordinator? actor = null, bool acceptedPlan = false)
        {
            _actor = actor;
            Host.ClosedLoopTrialSession = actor is null ? null : new(actor);
            if (acceptedPlan)
                Host.MonitoringAnalysisFixture = _ =>
                {
                    Host.Profile.CollectedAt = F.Clock.GetUtcNow();
                    Host.Profile.CollectorErrors.Clear();
                    return Task.FromResult<Opti.Analysis.AnalysisResult?>(Opti.Analysis.SystemAnalyzer.FromProfile(Host.Profile));
                };
            await Main.QuickMonitor.StartBrainCommand.ExecuteAsync(null).WaitAsync(UiDeadline);
            Assert.Equal(1, Monitor.Calls);
            Assert.Equal(1, InitialConfirmations);
            Assert.True(Main.QuickMonitor.HasResult);
            Assert.Same(F.Admission.Brain, Main.QuickMonitor.BrainObservation);
            if (acceptedPlan) Assert.True(Main.Session?.MonitoringReviewOnly == true);
            else Assert.Null(Main.Session);
        }

        internal ClosedLoopTrialAdmission AdmissionForCurrentOwner(bool wrongOwner = false)
        {
            var session = Main.Session;
            object owner = session is not null ? session : F.Admission.Brain;
            return F.Admission with
            {
                Owner = wrongOwner ? new object() : owner,
                OwnerStillCurrent = () => F.OwnerCurrent && ReferenceEquals(Main.Session, session) &&
                    ReferenceEquals(Main.QuickMonitor.BrainObservation, F.Admission.Brain),
            };
        }

        internal ClosedLoopTrialOffer Prepare(bool wrongOwner = false)
        {
            var actor = Assert.IsType<ClosedLoopTrialCoordinator>(_actor);
            var offer = Assert.IsType<ClosedLoopTrialOffer>(actor.Prepare(AdmissionForCurrentOwner(wrongOwner)));
            // An actual page return gives the normal presentation notification.
            Main.Navigate(Main.SettingsPage);
            Main.Navigate(Main.Home);
            return offer;
        }

        internal void AssertNoMachineActions()
        {
            Assert.Equal(1, InitialConfirmations); // inline scoped approval is not a second/general modal
            Assert.Empty(Host.Journal.GetAll());
            Assert.All(Host.Map.Values, backend => Assert.Empty(backend.Writes));
            Assert.Empty(Host.Opened);
            Assert.False(Host.Restarted);
            Assert.Equal(1, Monitor.Calls);
        }

        public void Dispose()
        {
            // Withdraw any still-visible offer/its finite presentation timer
            // without a fake cleanup action. Tests await every active actor.
            Main.Navigate(Main.SettingsPage);
            F.Dispose();
            _temp.Delete(recursive: true);
        }
    }

    private sealed class WaitForStopSource(FakeSource source) : IClosedLoopObservationPort
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _never = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsReady => source.IsReady;
        public ClosedLoopBaseline? TryReadAcceptedBaseline(ClosedLoopTrialScope scope) => source.TryReadAcceptedBaseline(scope);
        public async ValueTask<ClosedLoopResourceWindow?> ObserveAsync(ClosedLoopTrialScope scope,
            ClosedLoopObservationStage stage, TimeSpan maximumDuration, CancellationToken token)
        {
            Started.TrySetResult();
            await _never.Task.WaitAsync(token);
            return null;
        }
    }

    private sealed class WaitForRestoreLease(FakeLease lease) : IEcoQosTrialLeasePort
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public EcoQosLeaseReceipt ReviewStartup() => lease.ReviewStartup();
        public EcoQosLeaseReview? Review(BackgroundFocusProcess target, TimeSpan duration) => lease.Review(target, duration);
        public EcoQosLeaseConsent? Authorize(EcoQosLeaseReview review, bool explicitlyApproved) => lease.Authorize(review, explicitlyApproved);
        public ValueTask<EcoQosLeaseStart> ClaimAndApplyAsync(EcoQosLeaseConsent consent, CancellationToken ct = default) =>
            lease.ClaimAndApplyAsync(consent, ct);
        public ValueTask<EcoQosLeaseReceipt> PollAsync(EcoQosLeaseHandle handle, GameReserveRecoveryTrigger trigger, CancellationToken ct = default) =>
            lease.PollAsync(handle, trigger, ct);
        public async ValueTask<EcoQosLeaseReceipt> RestoreAsync(EcoQosLeaseHandle handle, GameReserveRecoveryTrigger reason)
        {
            Started.TrySetResult();
            await Release.Task.WaitAsync(UiDeadline);
            return await lease.RestoreAsync(handle, reason);
        }
        public ValueTask<EcoQosLeaseReceipt> ShutdownAsync() => lease.ShutdownAsync();
    }

    [Fact]
    public async Task Ordinary_Brain_remains_read_only_and_has_no_trial_offer_or_dead_command()
    {
        using var c = new UiContext();
        await c.ObserveAsync();
        var vm = c.Main.QuickMonitor;
        Assert.Null(c.Host.ClosedLoopTrialSession);
        Assert.Null(vm.CurrentTrialOffer);
        Assert.Null(vm.TrialApprovalCard);
        Assert.Null(vm.LastTrialReceipt);
        Assert.False(vm.ShowGlobalTrialStatus);
        Assert.False(vm.HasTrialApproval || vm.IsTrialActive || vm.HasTrialRecoveryAttention);
        Assert.False(vm.ApproveClosedLoopTrialCommand.CanExecute(null));
        Assert.False(vm.StopClosedLoopTrialCommand.CanExecute(null));
        Assert.True(vm.StartBrainCommand.CanExecute(null));
        Assert.True(c.Main.Home.AnalyzeCommand.CanExecute(null));
        Assert.Equal(0, c.F.Lease.Claims);
        c.AssertNoMachineActions();
    }

    [Fact]
    public async Task Exact_card_inline_approval_runs_once_and_receipt_never_claims_native_FPS_or_permanent_fix()
    {
        using var c = new UiContext();
        await c.ObserveAsync(c.F.Coordinator);
        var offer = c.Prepare();
        var vm = c.Main.QuickMonitor;
        var card = Assert.IsType<ClosedLoopTrialApprovalCard>(vm.TrialApprovalCard);
        Assert.Same(offer, card.Offer);
        Assert.Contains("Paint", card.Description);
        Assert.Contains("EcoQoS", card.Description);
        Assert.Contains("60 с", card.Description);
        Assert.Contains("Браузер, удалённое соединение, звук, запись и загрузки не являются целью", card.Description);
        Assert.DoesNotContain("Synthetic-Game", card.Description);
        Assert.DoesNotContain("900002", card.Description);
        Assert.True(vm.ApproveClosedLoopTrialCommand.CanExecute(offer));
        Assert.Equal(0, c.F.Lease.Authorizations);
        Assert.Equal(0, c.F.Lease.Claims);
        await vm.ApproveClosedLoopTrialCommand.ExecuteAsync(offer).WaitAsync(UiDeadline);
        Assert.Equal(1, c.F.Lease.Authorizations);
        Assert.Equal(1, c.F.Lease.Claims);
        Assert.Equal(1, c.F.Lease.Restores);
        Assert.Equal(ClosedLoopTrialRestoration.Restored, vm.LastTrialReceipt?.Restoration);
        Assert.Contains("Модельная квитанция", vm.TrialReceiptText);
        Assert.Contains("изменения на этом ПК не подтверждены", vm.TrialReceiptText);
        Assert.Contains("Возврат исходного значения подтверждён чтением", vm.TrialReceiptText);
        Assert.Contains("эффект FPS не измерен", vm.TrialReceiptText);
        Assert.False(vm.ShowGlobalTrialStatus || vm.HasTrialApproval || vm.IsTrialActive);
        Assert.False(vm.ApproveClosedLoopTrialCommand.CanExecute(offer));
        await vm.ApproveClosedLoopTrialCommand.ExecuteAsync(offer);
        Assert.Equal(1, c.F.Lease.Claims);
        Assert.True(c.Main.Home.AnalyzeCommand.CanExecute(null));
        c.AssertNoMachineActions();
    }

    [Fact]
    public async Task Actual_monitor_review_session_transfer_is_exact_owner_for_card_not_an_unrelated_session()
    {
        using var c = new UiContext();
        await c.ObserveAsync(c.F.Coordinator, acceptedPlan: true);
        var owner = Assert.IsType<Opti.Workflow.Sessions.TuneSession>(c.Main.Session);
        var offer = c.Prepare();
        var vm = c.Main.QuickMonitor;
        Assert.Same(offer, vm.TrialApprovalCard?.Offer);
        Assert.True(vm.ApproveClosedLoopTrialCommand.CanExecute(offer));
        c.Main.Session = new Opti.Workflow.Sessions.TuneSession { Profile = c.Host.Profile };
        c.Main.Session = owner;
        Assert.Null(vm.TrialApprovalCard);
        await vm.ApproveClosedLoopTrialCommand.ExecuteAsync(offer);
        Assert.Equal(0, c.F.Lease.Claims);
        c.AssertNoMachineActions();
    }

    [Fact]
    public async Task Startup_pending_receipt_keeps_attention_without_offer_even_if_provider_is_withdrawn()
    {
        using var c = new UiContext();
        await c.ObserveAsync(c.F.Coordinator);
        c.F.Lease.StartupPending = true;
        Assert.Null(c.F.Coordinator.Prepare(c.AdmissionForCurrentOwner()));
        c.Main.Navigate(c.Main.SettingsPage);
        c.Main.Navigate(c.Main.Home);
        var vm = c.Main.QuickMonitor;
        Assert.True(vm.HasTrialRecoveryAttention && vm.ShowGlobalTrialStatus);
        Assert.Null(vm.TrialApprovalCard);
        Assert.False(vm.IsTrialActive || vm.StopClosedLoopTrialCommand.CanExecute(null));
        c.Host.ClosedLoopTrialSession = null;
        c.Main.Navigate(c.Main.SettingsPage);
        Assert.True(vm.HasTrialRecoveryAttention && vm.ShowGlobalTrialStatus);
        Assert.False(c.Main.TryDeferWindowClose());
        Assert.Equal(0, c.F.Lease.Claims);
        c.AssertNoMachineActions();
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("page")]
    [InlineData("expiry")]
    [InlineData("session")]
    [InlineData("provider")]
    public async Task Wrong_owner_or_stale_card_cannot_approve(string scenario)
    {
        using var c = new UiContext();
        await c.ObserveAsync(c.F.Coordinator);
        var offer = c.Prepare(wrongOwner: scenario == "owner");
        var vm = c.Main.QuickMonitor;
        if (scenario == "page")
        {
            Assert.True(vm.HasTrialApproval);
            c.Main.Navigate(c.Main.SettingsPage);
            c.Main.Navigate(c.Main.Home);
        }
        if (scenario == "expiry") c.F.Clock.Advance(TimeSpan.FromSeconds(16));
        if (scenario == "session")
        {
            Assert.True(vm.HasTrialApproval);
            c.Main.Session = new Opti.Workflow.Sessions.TuneSession { Profile = c.Host.Profile };
            c.Main.Session = null; // returning to the former owner cannot revive old authority
        }
        if (scenario == "provider")
        {
            Assert.True(vm.HasTrialApproval);
            c.Host.ClosedLoopTrialSession = new(c.F.Coordinator); // same actor is not the same accepted wrapper
        }
        Assert.Null(vm.TrialApprovalCard);
        Assert.False(vm.ApproveClosedLoopTrialCommand.CanExecute(offer));
        await vm.ApproveClosedLoopTrialCommand.ExecuteAsync(offer);
        Assert.Equal(0, c.F.Lease.Authorizations);
        Assert.Equal(0, c.F.Lease.Claims);
        c.AssertNoMachineActions();
    }

    [Fact]
    public async Task Active_actor_disables_competing_actions_and_global_stop_requests_exact_restoration()
    {
        using var c = new UiContext();
        var source = new WaitForStopSource(c.F.Source);
        var actor = new ClosedLoopTrialCoordinator(c.F.Lease, source, c.F.Clock);
        await c.ObserveAsync(actor);
        var offer = c.Prepare();
        var vm = c.Main.QuickMonitor;
        var pending = vm.ApproveClosedLoopTrialCommand.ExecuteAsync(offer);
        try
        {
            await source.Started.Task.WaitAsync(UiDeadline);
            Assert.True(vm.IsTrialActive && vm.ShowGlobalTrialStatus);
            Assert.Equal(ClosedLoopTrialPhase.Comparing, vm.TrialPhase);
            Assert.Contains("Сравниваю", vm.TrialStatusText);
            Assert.False(vm.HasTrialApproval || vm.HasReviewPlan);
            Assert.False(vm.StartBrainCommand.CanExecute(null));
            Assert.False(vm.OpenHtmlCommand.CanExecute(null));
            Assert.False(c.Main.Home.AnalyzeCommand.CanExecute(null));
            Assert.False(c.Main.Home.MaximumCommand.CanExecute(null));
            c.Main.NavigateToCommand.Execute(Assert.Single(c.Main.Nav, item => ReferenceEquals(item.Page(), c.Main.SettingsPage)));
            Assert.Same(c.Main.Home, c.Main.CurrentPage);
            Assert.True(vm.StopClosedLoopTrialCommand.CanExecute(null));
            await vm.StopClosedLoopTrialCommand.ExecuteAsync(null).WaitAsync(UiDeadline);
            await pending.WaitAsync(UiDeadline);
            Assert.False(vm.IsTrialActive);
            Assert.Equal(ClosedLoopTrialOutcome.Stopped, vm.LastTrialReceipt?.Outcome);
            Assert.Equal(ClosedLoopTrialRestoration.Restored, vm.LastTrialReceipt?.Restoration);
            Assert.Equal(1, c.F.Lease.Restores);
            Assert.True(c.Main.Home.AnalyzeCommand.CanExecute(null));
            c.AssertNoMachineActions();
        }
        finally
        {
            if (!pending.IsCompleted)
            {
                await actor.StopAsync().WaitAsync(UiDeadline);
                await pending.WaitAsync(UiDeadline);
            }
        }
    }

    [Fact]
    public async Task Standard_close_stops_same_actor_and_awaits_bounded_restore_without_busy_terminal_trap()
    {
        using var c = new UiContext();
        var source = new WaitForStopSource(c.F.Source);
        var lease = new WaitForRestoreLease(c.F.Lease);
        var actor = new ClosedLoopTrialCoordinator(lease, source, c.F.Clock);
        await c.ObserveAsync(actor);
        var offer = c.Prepare();
        var vm = c.Main.QuickMonitor;
        var pending = vm.ApproveClosedLoopTrialCommand.ExecuteAsync(offer);
        try
        {
            await source.Started.Task.WaitAsync(UiDeadline);
            Assert.True(c.Main.TryDeferWindowClose());
            await lease.Started.Task.WaitAsync(UiDeadline);
            Assert.True(vm.IsTrialActive && vm.IsTrialStopping && vm.ShowGlobalTrialStatus);
            // Even a direct page change cannot transfer the actor or hide its
            // pending stop/restoration; the global status survives.
            c.Main.Navigate(c.Main.SettingsPage);
            Assert.True(vm.IsTrialActive && vm.ShowGlobalTrialStatus);
            Assert.False(vm.StopClosedLoopTrialCommand.CanExecute(null));
            Assert.False(vm.StartBrainCommand.CanExecute(null));
            Assert.True(c.Main.TryDeferWindowClose());
            Assert.Equal(0, c.F.Lease.Restores);
            lease.Release.TrySetResult();
            await pending.WaitAsync(UiDeadline);
            Assert.False(c.Main.TryDeferWindowClose());
            Assert.Equal(1, c.F.Lease.Restores);
            Assert.Equal(ClosedLoopTrialRestoration.Restored, vm.LastTrialReceipt?.Restoration);
            c.AssertNoMachineActions();
        }
        finally
        {
            lease.Release.TrySetResult();
            if (!pending.IsCompleted)
            {
                await actor.StopAsync().WaitAsync(UiDeadline);
                await pending.WaitAsync(UiDeadline);
            }
        }
    }

    [Fact]
    public async Task Unsettled_fake_restore_does_not_defer_standard_close_indefinitely_or_fabricate_receipt()
    {
        using var c = new UiContext();
        var source = new WaitForStopSource(c.F.Source);
        var lease = new WaitForRestoreLease(c.F.Lease);
        var actor = new ClosedLoopTrialCoordinator(lease, source, c.F.Clock);
        await c.ObserveAsync(actor);
        var offer = c.Prepare();
        var vm = c.Main.QuickMonitor;
        var pending = vm.ApproveClosedLoopTrialCommand.ExecuteAsync(offer);
        try
        {
            await source.Started.Task.WaitAsync(UiDeadline);
            Assert.True(c.Main.TryDeferWindowClose());
            await lease.Started.Task.WaitAsync(UiDeadline);
            // One bounded UI wait; the test does not execute or close a native window.
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (c.Main.TryDeferWindowClose() && watch.Elapsed < TimeSpan.FromSeconds(12))
                await Task.Delay(50);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(12));
            Assert.False(c.Main.TryDeferWindowClose());
            Assert.True(vm.IsTrialActive && vm.ShowGlobalTrialStatus);
            Assert.Null(vm.LastTrialReceipt); // still unresolved, no synthetic success
            Assert.Contains("Возврат не подтверждён", c.Main.Toast);
            Assert.Equal(0, c.F.Lease.Restores);
        }
        finally
        {
            lease.Release.TrySetResult();
            if (!pending.IsCompleted)
            {
                await actor.StopAsync().WaitAsync(UiDeadline);
                await pending.WaitAsync(UiDeadline);
            }
        }
        Assert.Equal(1, c.F.Lease.Restores);
        c.AssertNoMachineActions();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Unknown_apply_or_restore_remains_visible_without_claiming_success_and_no_navigation_trap(bool unknownApply, bool unknownRestore)
    {
        using var c = new UiContext();
        await c.ObserveAsync(c.F.Coordinator);
        c.F.Lease.UnconfirmedApply = unknownApply;
        c.F.Lease.RestoreUnconfirmed = unknownRestore;
        c.F.Source.Regression = !unknownApply && !unknownRestore;
        var offer = c.Prepare();
        var vm = c.Main.QuickMonitor;
        await vm.ApproveClosedLoopTrialCommand.ExecuteAsync(offer).WaitAsync(UiDeadline);
        Assert.False(vm.IsTrialActive);
        Assert.False(vm.HasTrialApproval);
        Assert.Contains("Модельная квитанция", vm.TrialReceiptText);
        Assert.DoesNotContain("условное улучшение", vm.TrialReceiptText);
        if (unknownApply || unknownRestore)
        {
            Assert.True(vm.HasTrialRecoveryAttention && vm.ShowGlobalTrialStatus);
            Assert.Contains("Возврат исходного значения не подтверждён", vm.TrialReceiptText);
            Assert.Contains("возврат не подтверждён", vm.TrialStatusText);
            Assert.NotNull(vm.LastTrialReceipt);
            c.Main.NavigateToCommand.Execute(Assert.Single(c.Main.Nav, item => ReferenceEquals(item.Page(), c.Main.SettingsPage)));
            Assert.Same(c.Main.SettingsPage, c.Main.CurrentPage);
            Assert.True(vm.HasTrialRecoveryAttention && vm.ShowGlobalTrialStatus);
            Assert.False(vm.StopClosedLoopTrialCommand.CanExecute(null)); // terminal attention, not a dead Stop
        }
        else
        {
            Assert.False(vm.HasTrialRecoveryAttention);
            Assert.Contains("качества не подтверждено", vm.TrialReceiptText);
            Assert.Equal(ClosedLoopTrialRestoration.Restored, vm.LastTrialReceipt?.Restoration);
        }
        Assert.False(c.Main.TryDeferWindowClose());
        Assert.True(vm.StartBrainCommand.CanExecute(null));
        Assert.Equal(1, c.F.Lease.Claims);
        c.AssertNoMachineActions();
    }
}
