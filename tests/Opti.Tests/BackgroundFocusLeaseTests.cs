using Opti.Native;
using Opti.Workflow.Game;

namespace Opti.Tests;

public sealed class BackgroundFocusLeaseTests
{
    private static readonly BackgroundFocusProcess Photos = new(BackgroundFocusApp.Photos, 2_000_001_007, 10, 4, 101);
    private static readonly BackgroundFocusProcess Paint = new(BackgroundFocusApp.Paint, 2_000_001_008, 12, 4, 102);

    [Theory]
    [InlineData("Microsoft.Windows.Photos_8wekyb3d8bbwe", "Microsoft.Windows.Photos_8wekyb3d8bbwe!App", BackgroundFocusApp.Photos)]
    [InlineData("Microsoft.Paint_8wekyb3d8bbwe", "Microsoft.Paint_8wekyb3d8bbwe!App", BackgroundFocusApp.Paint)]
    [InlineData("Microsoft.Paint_8wekyb3d8bbwe", "Microsoft.Windows.Photos_8wekyb3d8bbwe!App", null)]
    [InlineData("Microsoft.Paint_8wekyb3d8bbwe", "Microsoft.Paint_8wekyb3d8bbwe!Unknown", null)]
    [InlineData("Microsoft.Paint_8wekyb3d8bbwe-extra", "Microsoft.Paint_8wekyb3d8bbwe!App", null)]
    [InlineData("Microsoft.WindowsTerminal_8wekyb3d8bbwe", "Microsoft.WindowsTerminal_8wekyb3d8bbwe!App", null)]
    [InlineData(null, "Microsoft.Paint_8wekyb3d8bbwe!App", null)]
    [InlineData("Microsoft.Paint_8wekyb3d8bbwe", null, null)]
    public void IdentityRequiresBothPackageAndKnownApp(string? family, string? app, BackgroundFocusApp? expected) =>
        Assert.Equal(expected, BackgroundFocusProcess.Identify(family, app));

    [Theory]
    [InlineData(1, 0, 0, BackgroundEfficiency.SystemManaged)]
    [InlineData(1, 1, 1, BackgroundEfficiency.EcoQoS)]
    [InlineData(1, 1, 0, BackgroundEfficiency.Other)]
    [InlineData(1, 5, 5, BackgroundEfficiency.Other)]
    [InlineData(1, 0, 1, BackgroundEfficiency.Unknown)]
    [InlineData(1, 8, 8, BackgroundEfficiency.Unknown)]
    [InlineData(99, 0, 0, BackgroundEfficiency.Unknown)]
    public void OffIsSystemManagedNotHighQosAndUnknownMasksAreNotDefaults(int version, int control, int state, BackgroundEfficiency expected) =>
        Assert.Equal(expected, BackgroundFocusRead.Interpret((uint)version, (uint)control, (uint)state));

    [Theory]
    [InlineData(true, false, true, true, true)]
    [InlineData(false, false, true, true, true)]
    [InlineData(true, true, true, true, false)]
    [InlineData(true, false, false, true, false)]
    [InlineData(true, false, true, false, false)]
    [InlineData(null, false, true, true, false)]
    [InlineData(true, null, true, true, false)]
    public void ExistingCallerElevationNeverSubstitutesForKnownSameOwnerAndOrdinaryTarget(
        bool? callerElevated, bool? targetElevated, bool sameSid, bool sameSession, bool allowed)
    {
        const string sid = "S-1-5-21-150-250-350-1001";
        var caller = new BackgroundFocusOwner(sid, 4, callerElevated);
        var target = new BackgroundFocusOwner(sameSid ? sid : "S-1-5-21-150-250-350-1002", sameSession ? 4u : 7u, targetElevated);
        Assert.Equal(allowed, caller.Permits(target));
        Assert.False(caller.Permits(target with { Session = 0 }));
        Assert.False(caller.Permits(target with { UserSid = null }));
    }

    [Fact]
    public void NoAutomaticActivation_ReviewAndPollingDoNotOpenWriteHandles()
    {
        var fixture = new Fixture();
        Assert.Equal(BackgroundFocusOutcome.Idle, fixture.Focus.Poll().Outcome);
        Assert.Equal(BackgroundFocusOutcome.Idle, fixture.Focus.Stop().Outcome);
        Assert.Equal(BackgroundFocusReviewOutcome.Ready, fixture.Focus.Review().Outcome);
        fixture.Clock.Elapse(TimeSpan.FromHours(1));
        Assert.Equal(BackgroundFocusOutcome.Idle, fixture.Focus.Poll().Outcome);
        Assert.Equal(BackgroundFocusOutcome.Idle, fixture.Focus.Shutdown().Outcome);
        Assert.Equal(0, fixture.Opens);
        Assert.Empty(fixture.Target.Writes);
        Assert.Equal(BackgroundFocusReviewOutcome.Unavailable, fixture.Focus.Review().Outcome);
    }

    [Theory]
    [InlineData("wrong-platform")]
    [InlineData("no-window")]
    [InlineData("duplicates")]
    [InlineData("wrong-session")]
    [InlineData("invalid-kind")]
    public void UnknownOrAmbiguousReviewHasNoAction(string problem)
    {
        var host = new Fixture();
        host.Rows = problem switch
        {
            "wrong-platform" => null,
            "no-window" => [Photos with { Window = 0 }],
            "duplicates" => [Photos, Photos with { Window = 103 }],
            "wrong-session" => [Photos with { SessionId = 0 }],
            _ => [Photos with { App = (BackgroundFocusApp)999 }],
        };
        var review = host.Focus.Review();
        Assert.Equal(problem == "wrong-platform" ? BackgroundFocusReviewOutcome.Unavailable : BackgroundFocusReviewOutcome.Empty,
            review.Outcome);
        Assert.Empty(review.Choices);
        Assert.Equal(0, host.Opens);
        Assert.Empty(host.Target.Writes);
    }

    [Theory]
    [InlineData("refresh")]
    [InlineData("expired")]
    [InlineData("foreign-review")]
    [InlineData("clear")]
    public void ReviewedChoiceCannotBeReusedAfterRefreshOrTimeout(string old)
    {
        var f = new Fixture();
        var c = old == "foreign-review" ? new Fixture().ReviewOne() : f.ReviewOne();
        if (old == "refresh") f.Focus.Review();
        if (old == "clear") f.Focus.ClearReview();
        if (old == "expired") f.Clock.Elapse(TimeSpan.FromMinutes(2));
        Assert.Equal(BackgroundFocusOutcome.NotStarted, f.Focus.Start(c).Outcome);
        Assert.Equal(0, f.Opens);
        Assert.Empty(f.Target.Writes);
    }

    [Theory]
    [InlineData("denied")]
    [InlineData("reused-pid")]
    [InlineData("different-session")]
    [InlineData("different-window")]
    [InlineData("foreground")]
    [InlineData("unknown-policy")]
    [InlineData("already-efficient")]
    [InlineData("custom-policy")]
    public void ActivationMustReconfirmExactInstanceBackgroundAndRecognizedPrior(string change)
    {
        var f = new Fixture();
        var c = f.ReviewOne();
        switch (change)
        {
            case "denied": f.Blocked = true; break;
            case "reused-pid": f.Target.Identity = Photos with { CreatedFileTime = 500 }; break;
            case "different-session": f.Target.Identity = Photos with { SessionId = 2 }; break;
            case "different-window": f.Target.Identity = Photos with { Window = 91 }; break;
            case "foreground": f.Target.Background = false; break;
            case "unknown-policy": f.Target.Policy = BackgroundEfficiency.Unknown; break;
            case "already-efficient": f.Target.Policy = BackgroundEfficiency.EcoQoS; break;
            case "custom-policy": f.Target.Policy = BackgroundEfficiency.Other; break;
        }
        Assert.Equal(BackgroundFocusOutcome.NotStarted, f.Focus.Start(c).Outcome);
        Assert.Equal(1, f.Opens);
        Assert.Empty(f.Target.Writes);
        Assert.Equal(BackgroundFocusOutcome.NotStarted, f.Focus.Start(c).Outcome);
        Assert.Equal(1, f.Opens);
    }

    [Theory]
    [InlineData(BackgroundFocusEnd.Requested)]
    [InlineData(BackgroundFocusEnd.Elapsed)]
    [InlineData(BackgroundFocusEnd.Shutdown)]
    [InlineData(BackgroundFocusEnd.NotBackground)]
    public void ExplicitOneInstanceLeaseEndsWithVerifiedExactOriginal(BackgroundFocusEnd end)
    {
        var f = new Fixture();
        f.Rows = [Photos, Paint];
        var review = f.Focus.Review();
        var c = review.Choices.Single(x => x.ProcessId == Photos.ProcessId);
        Assert.Equal(2, review.Choices.Count);
        Assert.Equal(0, f.Opens);
        Assert.Equal(BackgroundFocusOutcome.Active, f.Focus.Start(c).Outcome);
        Assert.Equal(BackgroundFocusApp.Photos, f.Target.Identity.App);
        Assert.Equal(BackgroundEfficiency.EcoQoS, Assert.Single(f.Target.Writes));
        Assert.Equal(BackgroundFocusReviewOutcome.LeaseInUse, f.Focus.Review().Outcome);
        var blocked = f.Focus.Start(review.Choices.Single(x => x.ProcessId == Paint.ProcessId));
        Assert.Equal(BackgroundFocusOutcome.LeaseInUse, blocked.Outcome);
        Assert.Same(c, blocked.Choice);
        Assert.Equal(BackgroundFocusFollowUp.Stop, blocked.FollowUp);
        Assert.Single(f.Target.Writes);
        if (end == BackgroundFocusEnd.Elapsed)
        {
            f.Clock.Elapse(BackgroundFocus.Duration - TimeSpan.FromSeconds(1));
            Assert.Equal(BackgroundFocusOutcome.Active, f.Focus.Poll().Outcome);
            f.Clock.Elapse(TimeSpan.FromSeconds(1));
        }
        if (end == BackgroundFocusEnd.NotBackground) f.Target.Background = false;
        var done = end switch
        {
            BackgroundFocusEnd.Requested => f.Focus.Stop(),
            BackgroundFocusEnd.Shutdown => f.Focus.Shutdown(),
            _ => f.Focus.Poll(),
        };
        Assert.Equal(BackgroundFocusOutcome.Restored, done.Outcome);
        Assert.Equal(end, done.End);
        Assert.False(done.CanStop);
        Assert.Equal(BackgroundEfficiency.SystemManaged, f.Target.Policy);
        Assert.Equal(new[] { BackgroundEfficiency.EcoQoS, BackgroundEfficiency.SystemManaged }, f.Target.Writes);
        Assert.Equal(1, f.Opens);
        Assert.Equal(1, f.Target.Disposals);
        Assert.Equal(done, f.Focus.Stop());
        Assert.Equal(done, f.Focus.Poll());
        Assert.Equal(done, f.Focus.Shutdown());
        Assert.Equal(2, f.Target.Writes.Count);
    }

    [Theory]
    [InlineData(BackgroundEfficiency.Exited, BackgroundFocusOutcome.Exited)]
    [InlineData(BackgroundEfficiency.Other, BackgroundFocusOutcome.ExternalPolicyLeftAlone)]
    [InlineData(BackgroundEfficiency.SystemManaged, BackgroundFocusOutcome.OriginalObserved)]
    public void StopDoesNotCreditOrOverwriteAnyStateBesidesExactOwnedValue(BackgroundEfficiency current, BackgroundFocusOutcome outcome)
    {
        var f = new Fixture();
        Assert.Equal(BackgroundFocusOutcome.Active, f.Focus.Start(f.ReviewOne()).Outcome);
        f.Target.Policy = current;
        var result = f.Focus.Stop();
        Assert.Equal(outcome, result.Outcome);
        Assert.False(result.CanStop);
        Assert.Single(f.Target.Writes);
        Assert.Equal(1, f.Opens);
        Assert.Equal(1, f.Target.Disposals);
    }

    [Fact]
    public void LostIdentityNeverReopensPidOrRestoresInDifferentProcess()
    {
        var f = new Fixture();
        Assert.Equal(BackgroundFocusOutcome.Active, f.Focus.Start(f.ReviewOne()).Outcome);
        f.Target.Identity = Photos with { CreatedFileTime = Photos.CreatedFileTime + 1 };
        Assert.Equal(BackgroundFocusOutcome.RestoreUnconfirmed, f.Focus.Shutdown().Outcome);
        Assert.Single(f.Target.Writes);
        Assert.Equal(1, f.Opens);
        Assert.Equal(1, f.Target.Disposals);
    }

    [Fact]
    public void UnreadableAtDeadlineReportsElapsedAndCanOnlyRetryAfterExplicitAction()
    {
        var f = new Fixture();
        Assert.Equal(BackgroundFocusOutcome.Active, f.Focus.Start(f.ReviewOne()).Outcome);
        f.Target.DenyRead = true;
        f.Clock.Elapse(BackgroundFocus.Duration);
        var due = f.Focus.Poll();
        Assert.Equal(BackgroundFocusOutcome.RestoreUnconfirmed, due.Outcome);
        Assert.Equal(BackgroundFocusEnd.Elapsed, due.End);
        Assert.Equal(BackgroundFocusFollowUp.CheckThenRestore, due.FollowUp);
        f.Target.DenyRead = false;
        Assert.Equal(due, f.Focus.Poll());
        Assert.Single(f.Target.Writes);
        var done = f.Focus.Stop();
        Assert.Equal(BackgroundFocusOutcome.Restored, done.Outcome);
        Assert.Equal(BackgroundFocusEnd.Elapsed, done.End);
        Assert.Equal(2, f.Target.Writes.Count);
    }

    [Fact]
    public void UnexpectedRestoreExceptionCannotAuthorizeASecondWrite()
    {
        var f = new Fixture();
        Assert.Equal(BackgroundFocusOutcome.Active, f.Focus.Start(f.ReviewOne()).Outcome);
        f.Target.OnRestore = _ => throw new Exception("synthetic restore transport fault");
        Assert.Throws<Exception>(() => f.Focus.YieldToOtherOptiWork());
        var result = f.Focus.Stop();
        Assert.Equal(BackgroundFocusOutcome.RestoreUnconfirmed, result.Outcome);
        Assert.Equal(BackgroundFocusFollowUp.CheckOnly, result.FollowUp);
        Assert.Equal(result, f.Focus.Poll());
        Assert.Equal(2, f.Target.Writes.Count);
    }

    [Theory]
    [InlineData("native-refused")]
    [InlineData("no-readback")]
    [InlineData("silent-no-change")]
    public void AnUnverifiedNativeRestoreIsNeverRetriedOrCreditedLater(string problem)
    {
        var f = new Fixture();
        Assert.Equal(BackgroundFocusOutcome.Active, f.Focus.Start(f.ReviewOne()).Outcome);
        f.Target.OnRestore = t =>
        {
            if (problem == "no-readback") { t.Policy = BackgroundEfficiency.SystemManaged; t.DenyRead = true; }
            return problem == "native-refused" ? BackgroundFocusWrite.Unconfirmed : BackgroundFocusWrite.Accepted;
        };
        var result = f.Focus.Stop();
        Assert.Equal(BackgroundFocusOutcome.RestoreUnconfirmed, result.Outcome);
        Assert.Equal(BackgroundFocusFollowUp.CheckOnly, result.FollowUp);
        Assert.Equal(result, f.Focus.Stop());
        Assert.Equal(2, f.Target.Writes.Count);
        f.Target.DenyRead = false;
        f.Target.Policy = BackgroundEfficiency.SystemManaged;
        Assert.Equal(BackgroundFocusOutcome.OriginalObserved, f.Focus.Poll().Outcome);
        Assert.Equal(2, f.Target.Writes.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnknownApplyOnlyKeepsUndoCustodyAfterNativeAcknowledgement(bool accepted)
    {
        var f = new Fixture();
        f.Target.OnEnable = t =>
        {
            t.Policy = BackgroundEfficiency.EcoQoS;
            t.DenyRead = true;
            return accepted ? BackgroundFocusWrite.Accepted : BackgroundFocusWrite.Unconfirmed;
        };
        var result = f.Focus.Start(f.ReviewOne());
        Assert.Equal(BackgroundFocusOutcome.ApplyUnconfirmed, result.Outcome);
        Assert.Equal(accepted, result.CanStop);
        f.Target.DenyRead = false;
        Assert.Equal(accepted ? BackgroundFocusOutcome.Restored : BackgroundFocusOutcome.ApplyUnconfirmed,
            f.Focus.Stop().Outcome);
        Assert.Equal(accepted ? 2 : 1, f.Target.Writes.Count);
        Assert.Equal(1, f.Target.Disposals);
    }

    [Fact]
    public void ShutdownDoesNotAutomaticallyRetryAnElapsedUnverifiedRestoration()
    {
        var f = new Fixture();
        f.Focus.Start(f.ReviewOne());
        f.Clock.Elapse(BackgroundFocus.Duration);
        f.Target.DenyRead = true;
        Assert.Equal(BackgroundFocusOutcome.RestoreUnconfirmed, f.Focus.Poll().Outcome);
        f.Target.DenyRead = false;
        var final = f.Focus.Shutdown();
        Assert.Equal(BackgroundFocusOutcome.RestoreUnconfirmed, final.Outcome);
        Assert.False(final.CanStop);
        Assert.Single(f.Target.Writes);
        Assert.Equal(1, f.Target.Disposals);
    }

    private sealed class Fixture
    {
        public ManualClock Clock { get; } = new();
        public Target Target { get; } = new();
        public BackgroundFocus Focus { get; }
        public IReadOnlyList<BackgroundFocusProcess>? Rows { get; set; } = [Photos];
        public int Opens { get; private set; }
        public bool Blocked { get; set; }
        public Fixture()
        {
            Focus = new(() => Rows, expected =>
            {
                Opens++;
                Assert.Equal(Photos, expected); // Not the other reviewed row, app group, or future PID.
                return Blocked ? null : Target;
            }, Clock);
        }

        public BackgroundFocusChoice ReviewOne() => Assert.Single(Focus.Review().Choices);
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Elapse(TimeSpan elapsed) => _ticks += elapsed.Ticks;
    }

    private sealed class Target : IBackgroundFocusTarget
    {
        public BackgroundFocusProcess Identity { get; set; } = Photos;
        public BackgroundEfficiency Policy { get; set; } = BackgroundEfficiency.SystemManaged;
        public bool Background { get; set; } = true;
        public bool DenyRead { get; set; }
        public int Disposals { get; private set; }
        public List<BackgroundEfficiency> Writes { get; } = [];
        public Func<Target, BackgroundFocusWrite>? OnEnable { get; set; }
        public Func<Target, BackgroundFocusWrite>? OnRestore { get; set; }

        public BackgroundFocusRead Read() => DenyRead ? throw new UnauthorizedAccessException("fixture-private") : new(Policy, Background);

        public BackgroundFocusWrite EnableFromSystemManaged()
        {
            Assert.Equal(BackgroundEfficiency.SystemManaged, Policy);
            Assert.True(Background);
            Writes.Add(BackgroundEfficiency.EcoQoS);
            if (OnEnable is not null) return OnEnable(this);
            Policy = BackgroundEfficiency.EcoQoS;
            return BackgroundFocusWrite.Accepted;
        }

        public BackgroundFocusWrite RestoreSystemManaged()
        {
            Assert.Equal(Photos, Identity);
            Assert.Equal(BackgroundEfficiency.EcoQoS, Policy);
            Writes.Add(BackgroundEfficiency.SystemManaged);
            if (OnRestore is not null) return OnRestore(this);
            Policy = BackgroundEfficiency.SystemManaged;
            return BackgroundFocusWrite.Accepted;
        }

        public void Dispose() => Disposals++;
    }
}
