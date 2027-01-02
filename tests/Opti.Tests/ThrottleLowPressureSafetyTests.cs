using Opti.Native;
using Opti.ViewModels;
using Opti.Workflow.Game;

namespace Opti.Tests;

public sealed class ThrottleLowPressureSafetyTests
{
    private sealed class TempDir : IDisposable
    {
        private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-low-pressure-");
        public string Path => _dir.FullName;
        public void Dispose() => _dir.Delete(recursive: true);
    }

    // The existing fixture exercises the actual BackgroundThrottler, live policy lease,
    // single held identity, readbacks and restore. Only the native counter endpoints are fake.
    private sealed class ActiveSamples(GameCpuFixture fixture)
    {
        private GameCpuSnapshot? _last;
        private int _busy = 70, _game = 20, _seconds = 5, _capacity = 10;
        internal int Calls { get; private set; }

        internal void Install() => fixture.Modify = sample =>
        {
            // Once the lease ends the original admission fixture is used; never share
            // synthetic relief counters with a subsequent acquisition attempt.
            if (sample.Background.Count > 0) return sample;
            Calls++;
            if (_last is null) return _last = sample;
            long elapsed = TimeSpan.FromSeconds(_seconds).Ticks, total = elapsed * _capacity;
            return _last = _last with
            {
                At = _last.At + TimeSpan.FromTicks(elapsed),
                TotalTicks = _last.TotalTicks + total,
                IdleTicks = _last.IdleTicks + total * (100 - _busy) / 100,
                GameTicks = _last.GameTicks + total * _game / 100,
            };
        };

        internal ThrottleStatus Tick(BackgroundThrottler mode, int busy = 70, int game = 20,
            int seconds = 5, int capacity = 10, bool allowStart = true)
        {
            (_busy, _game, _seconds, _capacity) = (busy, game, seconds, capacity);
            return mode.Tick(allowStart);
        }
    }

    [Fact]
    public void ConfirmedLeaseEndsEarlyAfterThreeCoveredLowPressureIntervalsAndCannotReapply()
    {
        var apps = new GameCpuFixture();
        var mode = apps.Start();
        var samples = new ActiveSamples(apps); samples.Install();
        for (int i = 0; i < 3; i++)
        {
            // First read is a post-apply baseline, then only two complete intervals.
            Assert.Equal(BackgroundFocusOutcome.Active, samples.Tick(mode).Receipt?.Outcome);
            Assert.Single(apps.Writes);
        }
        var returned = samples.Tick(mode);
        Assert.Equal(BackgroundFocusOutcome.Restored, returned.Receipt?.Outcome);
        Assert.Equal(BackgroundFocusEnd.LowCpuPressure, returned.Receipt?.End);
        Assert.Equal(0, returned.Throttled);
        Assert.Equal(4, samples.Calls); // no extra process probe for relief
        Assert.Equal([BackgroundEfficiency.EcoQoS, BackgroundEfficiency.SystemManaged], apps.Writes);
        Assert.Equal(1, apps.Disposals);
        Assert.False(apps.Gate.IsHeld);
        for (int i = 0; i < 8; i++) mode.Tick();
        mode.Shutdown();
        Assert.Equal(1, apps.Opens);
        Assert.Equal(2, apps.Writes.Count);
    }

    [Fact]
    public void ActualGamePageSwitchReturnsModeWithoutChangingUserChoiceOrClaimingFps()
    {
        using var dir = new TempDir();
        var apps = new GameCpuFixture();
        var services = new ViewModelTests.FakeServices(dir.Path, "desktop-rtx", _ => 8) { Processes = apps };
        var main = new MainViewModel(services);
        var page = main.Game;
        main.Navigate(page);
        try
        {
            Assert.Empty(apps.Writes);
            page.ThrottleBackground = true; // actual existing user opt-in
            for (int i = 0; i < 3; i++) page.Tick();
            Assert.Contains("подтвердила EcoQoS", page.ThrottleStatus);
            Assert.Single(apps.Writes);
            var samples = new ActiveSamples(apps); samples.Install();
            for (int i = 0; i < 3; i++) page.Tick();
            Assert.Single(apps.Writes);
            page.Tick();
            Assert.Contains("ЦП ≤70 % три интервала подряд", page.ThrottleStatus);
            Assert.Contains("Системный режим возвращён", page.ThrottleStatus);
            Assert.Contains("эффект EcoQoS не доказан", page.ThrottleStatus);
            Assert.Null(page.VerifyReturnText);
            Assert.True(page.ThrottleBackground);
            Assert.True(services.Settings.ThrottleBackground);
            Assert.Equal(2, apps.Writes.Count);
            Assert.Empty(services.Journal.GetAll());
            Assert.All(services.Map.Values, backend => Assert.Empty(backend.Writes));
            for (int i = 0; i < 8; i++) page.Tick();
            Assert.Equal(2, apps.Writes.Count);
        }
        finally { page.Shutdown(); }
    }

    [Fact]
    public void ExclusiveOptiWorkReturnsExistingLeaseWithoutSamplingOrReapplying()
    {
        var apps = new GameCpuFixture();
        var mode = apps.Start();
        int probes = 0;
        apps.Modify = sample => { probes++; return sample; };
        var returned = mode.Tick(false);
        Assert.Equal(BackgroundFocusOutcome.Restored, returned.Receipt?.Outcome);
        Assert.Equal(BackgroundFocusEnd.OtherOptiWork, returned.Receipt?.End);
        Assert.Equal(0, probes);
        Assert.Equal([BackgroundEfficiency.EcoQoS, BackgroundEfficiency.SystemManaged], apps.Writes);
        Assert.Equal(1, apps.Disposals);
        Assert.False(apps.Gate.IsHeld);
        for (int i = 0; i < 3; i++) mode.Tick(false);
        Assert.Equal(0, probes);
        for (int i = 0; i < 8; i++) mode.Tick();
        mode.Shutdown();
        Assert.Equal(1, apps.Opens);
        Assert.Equal(2, apps.Writes.Count);
    }

    [Theory]
    [InlineData(BackgroundEfficiency.Other, BackgroundFocusOutcome.ExternalPolicyLeftAlone)]
    [InlineData(BackgroundEfficiency.SystemManaged, BackgroundFocusOutcome.OriginalObserved)]
    [InlineData(BackgroundEfficiency.Exited, BackgroundFocusOutcome.Exited)]
    public void ExclusiveWorkLeavesExternalPolicyAndExitedTargetAlone(BackgroundEfficiency policy, BackgroundFocusOutcome expected)
    {
        var apps = new GameCpuFixture();
        var mode = apps.Start();
        apps.Mode = policy;
        Assert.Equal(expected, mode.Tick(false).Receipt?.Outcome);
        mode.Shutdown();
        Assert.Single(apps.Writes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ExclusiveWorkUncertainReturnDoesNotAutomaticallyRetry(bool unreadable)
    {
        var apps = new GameCpuFixture();
        var mode = apps.Start();
        apps.FailRead = unreadable;
        apps.IgnoreRestore = !unreadable;
        var pending = mode.Tick(false).Receipt;
        Assert.Equal(BackgroundFocusOutcome.RestoreUnconfirmed, pending?.Outcome);
        Assert.Equal(unreadable ? BackgroundFocusFollowUp.CheckThenRestore : BackgroundFocusFollowUp.CheckOnly, pending?.FollowUp);
        apps.FailRead = apps.IgnoreRestore = false;
        for (int i = 0; i < 3; i++) { mode.Tick(false); mode.Tick(); }
        Assert.Equal(unreadable ? 1 : 2, apps.Writes.Count);
        var checkedResult = mode.Restore();
        if (unreadable) Assert.Equal(BackgroundFocusOutcome.Restored, checkedResult.Receipt?.Outcome);
        mode.Shutdown();
        Assert.Equal(2, apps.Writes.Count);
    }

    [Theory]
    [InlineData("busy")]
    [InlineData("idle-game")]
    [InlineData("gap")]
    [InlineData("capacity")]
    public void InterruptedReliefNeedsFreshConsecutiveCoverage(string interruption)
    {
        var apps = new GameCpuFixture();
        var mode = apps.Start();
        var samples = new ActiveSamples(apps); samples.Install();
        for (int i = 0; i < 3; i++) Assert.Equal(1, samples.Tick(mode).Throttled);
        var broken = interruption switch
        {
            "busy" => samples.Tick(mode, busy: 71),
            "idle-game" => samples.Tick(mode, game: 0),
            "gap" => samples.Tick(mode, seconds: 9),
            "capacity" => samples.Tick(mode, capacity: 20),
            _ => throw new ArgumentOutOfRangeException(nameof(interruption)),
        };
        Assert.Equal(1, broken.Throttled);
        Assert.Single(apps.Writes);
        for (int i = 0; i < 2; i++) Assert.Equal(1, samples.Tick(mode).Throttled);
        Assert.Single(apps.Writes);
        ThrottleStatus returned = samples.Tick(mode);
        if (interruption is "idle-game" or "gap" or "capacity")
        {
            // Invalid/blocked observation clears the baseline too; a new baseline plus
            // the complete three intervals are required, not just three samples.
            Assert.Equal(1, returned.Throttled);
            returned = samples.Tick(mode);
        }
        Assert.Equal(BackgroundFocusOutcome.Restored, returned.Receipt?.Outcome);
        Assert.Equal(BackgroundFocusEnd.LowCpuPressure, returned.Receipt?.End);
        Assert.Equal(2, apps.Writes.Count);
        mode.Shutdown();
        Assert.Equal(2, apps.Writes.Count);
    }

    [Theory]
    [InlineData(BackgroundEfficiency.Other, BackgroundFocusOutcome.ExternalPolicyLeftAlone)]
    [InlineData(BackgroundEfficiency.SystemManaged, BackgroundFocusOutcome.OriginalObserved)]
    [InlineData(BackgroundEfficiency.Exited, BackgroundFocusOutcome.Exited)]
    public void LowPressureDoesNotOverwriteExternalChangeOrExitedTarget(BackgroundEfficiency policy, BackgroundFocusOutcome expected)
    {
        var apps = new GameCpuFixture();
        var mode = apps.Start();
        var samples = new ActiveSamples(apps); samples.Install();
        for (int i = 0; i < 3; i++) Assert.Equal(1, samples.Tick(mode).Throttled);
        apps.Mode = policy;
        Assert.Equal(expected, samples.Tick(mode).Receipt?.Outcome);
        Assert.Single(apps.Writes);
        Assert.False(apps.Gate.IsHeld);
        mode.Shutdown();
        Assert.Single(apps.Writes);
    }

    [Fact]
    public void UnknownHeldTargetAtReliefBoundaryDoesNotAuthorizeARestore()
    {
        var apps = new GameCpuFixture();
        var mode = apps.Start();
        var samples = new ActiveSamples(apps); samples.Install();
        for (int i = 0; i < 3; i++) Assert.Equal(1, samples.Tick(mode).Throttled);
        apps.FailRead = true;
        Assert.Equal(BackgroundFocusOutcome.ApplyUnconfirmed, samples.Tick(mode).Receipt?.Outcome);
        Assert.Single(apps.Writes);
        apps.FailRead = false;
        // This read establishes Active again, then a distinct fresh CPU baseline.
        Assert.Equal(1, samples.Tick(mode).Throttled);
        for (int i = 0; i < 3; i++) Assert.Equal(1, samples.Tick(mode).Throttled);
        Assert.Single(apps.Writes);
        var returned = samples.Tick(mode);
        Assert.Equal(BackgroundFocusOutcome.Restored, returned.Receipt?.Outcome);
        Assert.Equal(BackgroundFocusEnd.LowCpuPressure, returned.Receipt?.End);
        mode.Shutdown();
        Assert.Equal(2, apps.Writes.Count);
    }

    [Fact]
    public void OriginalDeadlineTakesPrecedenceOverLowPressure()
    {
        var apps = new GameCpuFixture();
        var mode = apps.Start();
        var samples = new ActiveSamples(apps); samples.Install();
        for (int i = 0; i < 3; i++) Assert.Equal(1, samples.Tick(mode).Throttled);
        apps.Clock.Ticks += BackgroundFocus.Duration.Ticks;
        var returned = samples.Tick(mode);
        Assert.Equal(BackgroundFocusOutcome.Restored, returned.Receipt?.Outcome);
        Assert.Equal(BackgroundFocusEnd.Elapsed, returned.Receipt?.End);
        mode.Shutdown();
        Assert.Equal(2, apps.Writes.Count);
    }

    [Fact]
    public void UnconfirmedEarlyReturnDoesNotRetryAndKeepsExistingRecovery()
    {
        var apps = new GameCpuFixture { IgnoreRestore = true };
        var mode = apps.Start();
        var samples = new ActiveSamples(apps); samples.Install();
        for (int i = 0; i < 3; i++) Assert.Equal(1, samples.Tick(mode).Throttled);
        var status = samples.Tick(mode);
        Assert.Equal(BackgroundFocusOutcome.RestoreUnconfirmed, status.Receipt?.Outcome);
        Assert.Equal(BackgroundFocusEnd.LowCpuPressure, status.Receipt?.End);
        Assert.Equal(BackgroundFocusFollowUp.CheckOnly, status.Receipt?.FollowUp);
        for (int i = 0; i < 5; i++) mode.Tick();
        mode.Restore();
        Assert.Equal(2, apps.Writes.Count);
        Assert.True(apps.Gate.IsHeld);
        mode.Shutdown();
        Assert.Equal(2, apps.Writes.Count);
        Assert.False(apps.Gate.IsHeld);
    }
}
