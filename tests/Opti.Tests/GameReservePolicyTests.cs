using System.Text.Json;
using Opti.Core.Stutter;
using Opti.Workflow.Adaptive;
using Opti.Workflow.Monitoring;

namespace Opti.Tests;

public sealed class GameReservePolicyTests
{
    private static readonly DateTimeOffset Now = new(2031, 2, 3, 5, 0, 0, TimeSpan.Zero);
    private static readonly ReplayProcessIdentity Game = new(710001, 810001);
    private static readonly Guid Session = Guid.Parse("90123456-0000-0000-0000-000000000001");
    private static readonly Guid Boot = Guid.Parse("90123456-0000-0000-0000-000000000002");
    private static readonly GameReserveRole[] ProtectedWorkload =
        [GameReserveRole.ActiveChrome, GameReserveRole.InteractiveRustDesk, GameReserveRole.SteamOrLauncher,
            GameReserveRole.AudioPlayback, GameReserveRole.ObsCapture, GameReserveRole.OtherActive];

    private static GameReserveAppApproval App(int slot, GameReserveRole role) => new(slot,
        new ReplayProcessIdentity(710100 + slot, 810100 + slot), role, true, true, true, Now.AddSeconds(-5), new(1, 4, 4), 5);

    private static GameReserveInput Fixture(IReadOnlyList<GameReserveAppApproval> apps, double cpu = 92, double ram = 91,
        double commit = 75, double pages = 0, double readOperations = 0, double? readLatency = null,
        double gpu = 93, double traffic = 150_000, double optionalCpu = 12, double optionalIo = 1024)
    {
        var owner = new GameReserveSession(Session, Game, Now.AddMinutes(-3), Now.AddMinutes(20),
            GameReserveActivity.GameForeground, true, true, false, apps, GameReserveSafetyState.NoActiveSafetyStopConfirmed);
        GameReserveWindow Window(DateTimeOffset start, int id) => new(new Guid(id, 0, 0, new byte[8]), Session, Game, start,
            start.AddSeconds(60), true, true, 0, Enumerable.Range(0, GameReservePolicy.SlotsPerWindow).Select(slot =>
                new GameReservePoll(slot, Game, true, cpu, ram, commit, pages, readOperations, readLatency, gpu, traffic,
                    apps.Select(a => new GameReserveAppPoll(a.Identity, GameReserveAppActivity.BackgroundOnly,
                        a.Role == GameReserveRole.OptionalBackground ? optionalCpu : 3,
                        1024L * 1024 * 1024, 2L * 1024 * 1024 * 1024, a.Role == GameReserveRole.OptionalBackground ? optionalIo : 1024)).ToArray())).ToArray());
        return new(GameReserveOrigin.OfflineFixture, owner, Now, [Window(Now.AddSeconds(-135), 1), Window(Now.AddSeconds(-70), 2)]);
    }

    private static void NoActivation(GameReserveReview result)
    {
        Assert.False(result.CanActivate);
        Assert.False(result.HasNativeEvidence);
    }

    [Fact]
    public void HeavyGamePlusActiveBrowserRemoteCodingSteamMusicAndObsStayProtected()
    {
        var input = Fixture(ProtectedWorkload.Select((r, i) => App(i + 1, r)).ToArray(), pages: 18,
            readOperations: 80, readLatency: 35);
        var result = GameReservePolicy.Evaluate(input);
        Assert.Equal(GameReserveState.NoEligibleOptionalApp, result.State);
        Assert.True(result.IsSimulated);
        Assert.Equal(GameReserveEvidenceScope.ReportedPairedSlots, result.EvidenceScope);
        Assert.Null(result.Candidate);
        Assert.Equal(ProtectedWorkload.Length, result.Ledger.Count);
        Assert.All(result.Rejected, a => Assert.Equal(GameReserveRefusal.ProtectedOrActiveRole, a.Reason));
        Assert.Equal(ProtectedWorkload.Length, result.Rejected.Count);
        foreach (var kind in new[] { GameReserveAdviceKind.ChromeInactiveTabsOnly, GameReserveAdviceKind.ObsEncoderAndRenderHeadroom,
                     GameReserveAdviceKind.RustDeskInteractiveQuality, GameReserveAdviceKind.SteamDownloadControls, GameReserveAdviceKind.PreserveAudio,
                     GameReserveAdviceKind.GameGraphicsOrFrameLimit, GameReserveAdviceKind.MemoryAndCommitCheck, GameReserveAdviceKind.StorageActivityCheck })
            Assert.Contains(result.Advice, a => a.Kind == kind);
        var advice = string.Join(" ", result.Advice.Select(a => a.Instruction));
        Assert.Contains("неиспользуемых вкладок", advice);
        Assert.Contains("задержки отрисовки и кодирования", advice);
        Assert.Contains("адаптивный битрейт", advice);
        Assert.Contains("Если в диспетчере загрузок идёт обновление", advice);
        Assert.Contains("Музыка и аудиосеанс сохраняются", advice);
        Assert.DoesNotContain("710001", JsonSerializer.Serialize(result));
        Assert.DoesNotContain("810001", JsonSerializer.Serialize(result));
        NoActivation(result);
    }

    [Fact]
    public void ActualBrainSystemEvidenceRouteGivesSpecificProtectedWorkloadChoicesNotPerAppClaims()
    {
        var end = Now.AddSeconds(-15);
        MonitoringMetricSummary Row(MonitoringMetric metric, double value) => new(metric, MonitoringAvailability.Available,
            60, 0, 0, 0, value, value, value, 100);
        var observation = new MonitoringResult(MonitoringDuration.Minutes5, end.AddMinutes(-5), end, TimeSpan.FromMinutes(5),
            TimeSpan.FromSeconds(5), 60, 60, 0, false, Enum.GetValues<MonitoringMetric>().Select(m => Row(m, m switch
            {
                MonitoringMetric.CpuPercent => 92, MonitoringMetric.MemoryUsedPercent => 91, MonitoringMetric.CommitUsedPercent => 94,
                MonitoringMetric.MemoryPagesInputPerSecond => 52, MonitoringMetric.DiskReadOperationsPerSecond => 60,
                MonitoringMetric.DiskAverageReadLatencyMilliseconds => 30, MonitoringMetric.NetworkReceivedBytesPerSecond => 800_000,
                _ => 0,
            })).ToArray());
        var reliability = new ReliabilityResult(end, observation.StartedUtc, end, Enum.GetValues<ReliabilitySource>()
            .Select(s => new ReliabilitySourceSummary(s, ReliabilityQueryState.CompleteRetained, [])).ToArray());
        var decision = DiagnosticDecisionEngine.Evaluate(new(observation, reliability, null, Now, DiagnosticDecisionScope.SystemMonitorAll));
        var result = GameReservePolicy.ReviewCurrentLimits(decision, ProtectedWorkload);
        Assert.Equal(GameReserveState.SourceUnavailable, result.State);
        Assert.Equal(GameReserveEvidenceScope.SystemOnly, result.EvidenceScope);
        Assert.False(result.IsSimulated);
        Assert.Empty(result.Ledger);
        Assert.Null(result.Candidate);
        Assert.Contains(result.Advice, a => a.Kind == GameReserveAdviceKind.MemoryAndCommitCheck);
        Assert.Contains(result.Advice, a => a.Kind == GameReserveAdviceKind.StorageActivityCheck);
        Assert.Contains(result.Advice, a => a.Kind == GameReserveAdviceKind.ChromeInactiveTabsOnly);
        Assert.Contains(result.Advice, a => a.Kind == GameReserveAdviceKind.ObsEncoderAndRenderHeadroom);
        Assert.Contains(result.Advice, a => a.Kind == GameReserveAdviceKind.RustDeskInteractiveQuality);
        Assert.Contains(result.Advice, a => a.Kind == GameReserveAdviceKind.SteamDownloadControls);
        Assert.Contains(result.Advice, a => a.Kind == GameReserveAdviceKind.PreserveAudio);
        Assert.DoesNotContain(result.Advice, a => a.Kind == GameReserveAdviceKind.GameGraphicsOrFrameLimit);
        NoActivation(result);
        Assert.Contains("два независимых 60-секундных окна", result.StatusText);
    }

    [Fact]
    public void OnlyOneRepeatedOptionalCpuContributorIsReviewedAndUnrelatedQosBitsArePreserved()
    {
        var apps = ProtectedWorkload.Select((role, i) => App(i + 1, role))
            .Concat([App(7, GameReserveRole.OptionalBackground), App(8, GameReserveRole.OptionalBackground)]).ToArray();
        var input = Fixture(apps);
        var result = GameReservePolicy.Evaluate(input);
        Assert.Equal(GameReserveState.ReviewCandidate, result.State);
        var candidate = Assert.IsType<GameReserveCandidate>(result.Candidate);
        Assert.Equal(7, candidate.Slot); // deterministic tie, one mechanism/app only
        Assert.Equal(GameReserveMechanism.CooperativeExecutionEcoQos, candidate.Mechanism);
        Assert.Equal(12, candidate.Evidence.CpuOverlapFirst);
        Assert.Equal(12, candidate.Evidence.CpuOverlapSecond);
        Assert.Equal(new GameReservePowerState(1, 4, 4), candidate.Original.Power);
        Assert.Equal(new GameReservePowerState(1, 5, 5), candidate.Proposed.Power);
        Assert.Equal(60, candidate.MaximumTrialSeconds);
        Assert.True(candidate.RequiresNewExplicitConsent);
        Assert.True(candidate.RequiresDurableIntentAndVerifiedRestoration);
        Assert.Contains(result.Rejected, r => r.Slot == 8 && r.Reason == GameReserveRefusal.NotSelected);
        Assert.DoesNotContain("ControlMask", JsonSerializer.Serialize(result));
        NoActivation(result);
    }

    [Theory]
    [InlineData(0u, 0u, 1u, 1u)]
    [InlineData(1u, 0u, 1u, 1u)]
    [InlineData(4u, 0u, 5u, 1u)]
    [InlineData(4u, 4u, 5u, 5u)]
    [InlineData(5u, 4u, 5u, 5u)]
    public void PublicPowerMaskPreservesOnlyExactKnownTimerPolicy(uint control, uint state, uint proposedControl, uint proposedState)
    {
        var original = new GameReservePowerState(1, control, state);
        var app = App(1, GameReserveRole.OptionalBackground) with { OriginalPower = original };
        var result = GameReservePolicy.Evaluate(Fixture([app]));
        var candidate = Assert.IsType<GameReserveCandidate>(result.Candidate);
        Assert.Equal(original, candidate.Original.Power);
        Assert.Equal(new GameReservePowerState(1, proposedControl, proposedState), candidate.Proposed.Power);
        NoActivation(result);
    }

    [Theory]
    [InlineData(1u, 2u, 0u)]
    [InlineData(1u, 2u, 2u)]
    [InlineData(1u, 3u, 2u)]
    [InlineData(1u, 6u, 4u)]
    [InlineData(1u, 7u, 5u)]
    [InlineData(1u, 8u, 0u)]
    [InlineData(1u, 5u, 2u)]
    [InlineData(1u, 4u, 1u)]
    [InlineData(2u, 0u, 0u)]
    public void UnknownSdkBitsVersionOrStateOutsideControlRefuseBudgetReview(uint version, uint control, uint state)
    {
        var app = App(1, GameReserveRole.OptionalBackground) with { OriginalPower = new(version, control, state) };
        var result = GameReservePolicy.Evaluate(Fixture([app]));
        Assert.Null(result.Candidate);
        Assert.Equal(GameReserveRefusal.OriginalSettingUnconfirmed, Assert.Single(result.Rejected).Reason);
        NoActivation(result);
    }

    [Fact]
    public void OnlyColdPrivateResidentPressureWithoutPageCommitOrActiveIoQualifiesMemoryHint()
    {
        var optional = App(1, GameReserveRole.OptionalBackground);
        var result = GameReservePolicy.Evaluate(Fixture([optional], optionalCpu: 0.5));
        var candidate = Assert.IsType<GameReserveCandidate>(result.Candidate);
        Assert.Equal(GameReserveMechanism.CooperativeMemoryPriority, candidate.Mechanism);
        Assert.Equal(5, candidate.Original.MemoryPriority);
        Assert.Equal(4, candidate.Proposed.MemoryPriority);
        Assert.Equal(1024L * 1024 * 1024, candidate.Evidence.MaxObservedPrivateResidentBytes);
        Assert.Equal(2L * 1024 * 1024 * 1024, candidate.Evidence.MaxObservedPrivateCommitBytes);
        Assert.Equal(12, candidate.Evidence.MemoryOverlapFirst);
        Assert.Contains("не гарантировано", candidate.Explanation);
        foreach (var denied in new[]
        {
            Fixture([optional], optionalCpu: 0.5, pages: 1),
            Fixture([optional], optionalCpu: 0.5, commit: 91),
            Fixture([optional], optionalCpu: 0.5, readOperations: 20, readLatency: 25),
            Fixture([optional], optionalCpu: 0.5, optionalIo: 1_000_000),
        })
        {
            var no = GameReservePolicy.Evaluate(denied);
            Assert.Null(no.Candidate);
            NoActivation(no);
        }
        NoActivation(result);
    }

    [Theory]
    [InlineData("unapproved")]
    [InlineData("other-owner")]
    [InlineData("unknown-role")]
    [InlineData("unsafe-role")]
    [InlineData("old-state")]
    [InlineData("already-eco")]
    [InlineData("invalid-state")]
    public void UnapprovedOrUnrestorableCandidateIsRefused(string issue)
    {
        var app = App(1, GameReserveRole.OptionalBackground);
        app = issue switch
        {
            "unapproved" => app with { UserAllowsBudgetReview = false }, "other-owner" => app with { SameUserConfirmed = false },
            "unknown-role" => app with { Role = GameReserveRole.Unknown }, "unsafe-role" => app with { Role = GameReserveRole.AntiCheat },
            "old-state" => app with { StateReadAtUtc = Now.AddMinutes(-1) }, "already-eco" => app with { OriginalPower = new(1, 1, 1) },
            _ => app with { OriginalPower = new(1, 0, 1) },
        };
        var result = GameReservePolicy.Evaluate(Fixture([app]));
        Assert.Null(result.Candidate);
        Assert.Single(result.Rejected);
        NoActivation(result);
    }

    [Theory]
    [InlineData("overlap")]
    [InlineData("duplicate-window")]
    [InlineData("loss")]
    [InlineData("stale")]
    [InlineData("pid-reused")]
    [InlineData("foreground-app")]
    [InlineData("game-unfocused")]
    [InlineData("paused")]
    [InlineData("invalid-activity")]
    [InlineData("recovery")]
    [InlineData("unknown-stability")]
    [InlineData("stability-stop")]
    [InlineData("expired")]
    public void RepeatedCurrentExactForegroundOwnershipAndLifecycleAreRequired(string issue)
    {
        var input = Fixture([App(1, GameReserveRole.OptionalBackground)]);
        var w = input.IndependentWindows.ToArray();
        var session = input.Session;
        switch (issue)
        {
            case "overlap": w[0] = w[0] with { StartedUtc = w[1].StartedUtc.AddSeconds(-30), EndedUtc = w[1].StartedUtc.AddSeconds(30) }; break;
            case "duplicate-window": w[0] = w[0] with { Window = w[1].Window }; break;
            case "loss": w[0] = w[0] with { MissingSlots = null }; break;
            case "stale": w[0] = w[0] with { StartedUtc = Now.AddMinutes(-12), EndedUtc = Now.AddMinutes(-11) }; break;
            case "pid-reused": ChangePoll(a => a with { Identity = new(a.Identity.Pid, a.Identity.CreationToken + 1) }); break;
            case "foreground-app": ChangePoll(a => a with { Activity = GameReserveAppActivity.ForegroundOrInteractive }); break;
            case "game-unfocused": w[0] = w[0] with { Polls = w[0].Polls.Select(p => p.Slot == 0 ? p with { ForegroundConfirmed = false } : p).ToArray() }; break;
            case "paused": session = session with { Activity = GameReserveActivity.Paused }; break;
            case "invalid-activity": session = session with { Activity = (GameReserveActivity)100 }; break;
            case "recovery": session = session with { RecoveryOutstanding = true }; break;
            case "unknown-stability": session = session with { Safety = GameReserveSafetyState.Unknown }; break;
            case "stability-stop": session = session with { Safety = GameReserveSafetyState.StabilityStop }; break;
            case "expired": session = session with { ExpiresAtUtc = Now.AddSeconds(-1) }; break;
        }
        var result = GameReservePolicy.Evaluate(input with { Session = session, IndependentWindows = w });
        Assert.Null(result.Candidate);
        NoActivation(result);
        void ChangePoll(Func<GameReserveAppPoll, GameReserveAppPoll> change) => w[0] = w[0] with
        { Polls = w[0].Polls.Select(p => p.Slot == 0 ? p with { Apps = p.Apps.Select(change).ToArray() } : p).ToArray() };
    }

    [Fact]
    public void ReviewFreezesOnlyBoundedIndexRangesAndDoesNotEnumerateUntrustedLists()
    {
        var input = Fixture([App(1, GameReserveRole.OptionalBackground)]);
        var windows = input.IndependentWindows.Select(w => w with
        { Polls = new IndexOnly<GameReservePoll>(w.Polls.Select(p => p with { Apps = new IndexOnly<GameReserveAppPoll>(p.Apps) }).ToArray()) }).ToArray();
        var result = GameReservePolicy.Evaluate(input with
        {
            Session = input.Session with { Workload = new IndexOnly<GameReserveAppApproval>(input.Session.Workload) },
            IndependentWindows = new IndexOnly<GameReserveWindow>(windows),
        });
        Assert.NotNull(result.Candidate);
        NoActivation(result);
        var bounded = GameReservePolicy.ReviewCurrentLimits(null, new IndexOnly<GameReserveRole>(ProtectedWorkload));
        Assert.NotEmpty(bounded.Advice);
        Assert.Null(bounded.Candidate);
        var oversized = new IndexOnly<GameReserveRole>([], 10000);
        Assert.Empty(GameReservePolicy.ReviewCurrentLimits(null, oversized).Advice);
        Assert.Equal(0, oversized.Reads);
    }

    private sealed class IndexOnly<T>(IReadOnlyList<T> values, int? overrideCount = null) : IReadOnlyList<T>
    {
        public int Reads { get; private set; }
        public int Count => overrideCount ?? values.Count;
        public T this[int index] { get { Reads++; return values[index]; } }
        public IEnumerator<T> GetEnumerator() => throw new InvalidOperationException("The policy must freeze bounded indexes first.");
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static GameReserveLeaseIntent Lease() => new(Guid.Parse("90123456-0000-0000-0000-000000000003"), Session, Boot,
        App(1, GameReserveRole.OptionalBackground).Identity, GameReserveMechanism.CooperativeExecutionEcoQos,
        new(Power: new(1, 4, 4)), new(Power: new(1, 5, 5)), Now.AddSeconds(-30), Now.AddSeconds(30), true, true);

    [Theory]
    [InlineData(GameReserveRecoveryTrigger.FocusLost)]
    [InlineData(GameReserveRecoveryTrigger.Pause)]
    [InlineData(GameReserveRecoveryTrigger.Stop)]
    [InlineData(GameReserveRecoveryTrigger.GameExited)]
    [InlineData(GameReserveRecoveryTrigger.Deadline)]
    [InlineData(GameReserveRecoveryTrigger.Shutdown)]
    [InlineData(GameReserveRecoveryTrigger.StartupRecovery)]
    public void EveryStopTriggerRequiresExactOwnedRestoreReviewAndNeverWrites(GameReserveRecoveryTrigger trigger)
    {
        var lease = Lease();
        var current = new GameReserveRecoveryObservation(Boot, lease.Identity, false, true, lease.Proposed, Now);
        var result = GameReserveRecoveryPolicy.Review(lease, current, trigger);
        Assert.Equal(GameReserveRecoveryDisposition.RestoreReviewRequired, result.Disposition);
        Assert.False(result.CanWrite);
        Assert.False(result.CanRetireJournal);
    }

    [Fact]
    public void UnknownPublicPowerBitNeverCreatesRestorationAuthority()
    {
        var lease = Lease();
        var current = new GameReserveRecoveryObservation(Boot, lease.Identity, false, true, lease.Proposed, Now);
        var legacyInvalid = lease with { Original = new(Power: new(1, 2, 2)), Proposed = new(Power: new(1, 3, 3)) };
        var invalidReceipt = GameReserveRecoveryPolicy.Review(legacyInvalid, current, GameReserveRecoveryTrigger.StartupRecovery);
        Assert.Equal(GameReserveRecoveryDisposition.JournalUnconfirmed, invalidReceipt.Disposition);
        Assert.False(invalidReceipt.CanWrite);
        Assert.False(invalidReceipt.CanRetireJournal);
        var invalidReadback = GameReserveRecoveryPolicy.Review(lease,
            current with { Current = new(Power: new(1, 7, 5)) }, GameReserveRecoveryTrigger.Stop);
        Assert.Equal(GameReserveRecoveryDisposition.AppliedStateUnconfirmed, invalidReadback.Disposition);
        Assert.False(invalidReadback.CanWrite);
        Assert.False(invalidReadback.CanRetireJournal);
    }

    [Fact]
    public void CrashRebootReadbackAndExternalStateAreNotGuessedOrTransferredToNewProcess()
    {
        var lease = Lease();
        var applied = new GameReserveRecoveryObservation(Boot, lease.Identity, false, true, lease.Proposed, Now);
        GameReserveRecoveryDisposition Review(GameReserveLeaseIntent intent, GameReserveRecoveryObservation current,
            GameReserveRecoveryTrigger trigger = GameReserveRecoveryTrigger.StartupRecovery)
        {
            var result = GameReserveRecoveryPolicy.Review(intent, current, trigger);
            Assert.False(result.CanWrite);
            Assert.False(result.CanRetireJournal);
            return result.Disposition;
        }
        Assert.Equal(GameReserveRecoveryDisposition.ContinueObservationOnly, Review(lease, applied, GameReserveRecoveryTrigger.ActiveForeground));
        Assert.Equal(GameReserveRecoveryDisposition.RestoreReviewRequired, Review(lease, applied with { NowUtc = Now.AddMinutes(2) }, GameReserveRecoveryTrigger.ActiveForeground));
        Assert.Equal(GameReserveRecoveryDisposition.OriginalObservedNoWrite, Review(lease, applied with { Current = lease.Original }));
        Assert.Equal(GameReserveRecoveryDisposition.AppliedStateUnconfirmed, Review(lease with { AppliedReadbackConfirmed = false }, applied));
        Assert.Equal(GameReserveRecoveryDisposition.JournalUnconfirmed, Review(lease with { IntentDurable = false }, applied));
        Assert.Equal(GameReserveRecoveryDisposition.ExternalChangeDoNotOverwrite, Review(lease, applied with { Current = new(Power: new(1, 1, 1)) }));
        Assert.Equal(GameReserveRecoveryDisposition.IdentityUnconfirmed, Review(lease, applied with { Identity = new(lease.Identity.Pid, lease.Identity.CreationToken + 1) }));
        Assert.Equal(GameReserveRecoveryDisposition.IdentityUnconfirmed, Review(lease, applied with { SameOwnerConfirmed = false }));
        Assert.Equal(GameReserveRecoveryDisposition.OriginalProcessEndedNoWrite, Review(lease,
            applied with { Boot = Guid.NewGuid(), Identity = new(lease.Identity.Pid, lease.Identity.CreationToken + 10), OriginalProcessExitConfirmed = true }));
    }
}
