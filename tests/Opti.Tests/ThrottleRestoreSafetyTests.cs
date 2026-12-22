using Opti.Native;
using Opti.Workflow.Game;

namespace Opti.Tests;

// The old name-only priority path is retired. Exercise the same custody failures against the actual game lease.
public sealed class ThrottleRestoreSafetyTests
{
    [Theory]
    [InlineData("pid")]
    [InlineData("born")]
    [InlineData("game-born")]
    [InlineData("game-window")]
    [InlineData("window")]
    [InlineData("app")]
    [InlineData("gap")]
    [InlineData("unknown")]
    [InlineData("missing")]
    [InlineData("foreground")]
    [InlineData("probe-failure")]
    public void ChangesBetweenSamplesCannotInheritThePreviousRun(string change)
    {
        var apps = new GameCpuFixture();
        var mode = new BackgroundThrottler(apps);
        mode.SetGames([]);
        for (int i = 0; i < 3; i++) mode.Tick();
        switch (change)
        {
            case "pid": apps.Identity = apps.Identity with { ProcessId = 99 }; break;
            case "born": apps.Identity = apps.Identity with { CreatedFileTime = 99 }; break;
            case "game-born": apps.Game = apps.Game with { CreatedFileTime = 99 }; break;
            case "game-window": apps.Game = apps.Game with { Window = 99 }; break;
            case "window": apps.Identity = apps.Identity with { Window = 99 }; break;
            case "app": apps.Identity = apps.Identity with { App = BackgroundFocusApp.Photos }; break;
            case "gap": apps.Modify = s => s with { At = s.At + TimeSpan.FromSeconds(15) }; break;
            case "unknown": apps.Modify = _ => null; break;
            case "missing": apps.Modify = s => s with { Background = [] }; break;
            case "foreground": apps.Foreground = false; break;
            case "probe-failure": apps.FailProbe = true; break;
        }
        mode.Tick();
        apps.FailProbe = false;
        apps.Foreground = true;
        apps.Modify = s => s;
        mode.Tick();
        mode.Tick();
        Assert.Empty(apps.Writes);
        Assert.Equal(0, apps.Reviews);
    }

    [Theory]
    [InlineData("no-id")]
    [InlineData("other-session")]
    [InlineData("same-window")]
    [InlineData("duplicate-window")]
    [InlineData("implausible-clock")]
    [InlineData("same-game")]
    [InlineData("invalid-app")]
    [InlineData("detected-game")]
    [InlineData("low-system")]
    [InlineData("low-background")]
    [InlineData("idle-game")]
    [InlineData("clock")]
    [InlineData("impossible-usage")]
    [InlineData("ambiguous")]
    [InlineData("impossible-sum")]
    [InlineData("unstable-second")]
    [InlineData("duplicate")]
    public void MissingIdentityOrAmbiguousCpuDoesNotOpenAnyTarget(string condition)
    {
        var apps = new GameCpuFixture();
        var mode = new BackgroundThrottler(apps);
        mode.SetGames(condition == "detected-game" ? [@"D:\Folder\MSPAINT.exe"] : []);
        apps.Modify = s => condition switch
        {
            "no-id" => s with { Background = [new(apps.Identity with { CreatedFileTime = 0 }, s.TotalTicks / 5)] },
            "other-session" => s with { Background = [new(apps.Identity with { SessionId = 2 }, s.TotalTicks / 5)] },
            "same-window" => s with { Game = s.Game with { Window = apps.Identity.Window } },
            "duplicate-window" => s with { Background = [.. s.Background, new(apps.Identity with { ProcessId = 99 }, s.TotalTicks / 20)] },
            "implausible-clock" => s with { At = s.At / 8 },
            "same-game" => s with { Game = s.Game with { ProcessId = apps.Identity.ProcessId } },
            "invalid-app" => s with { Background = [new(apps.Identity with { App = (BackgroundFocusApp)98 }, s.TotalTicks / 5)] },
            "low-system" => s with { IdleTicks = s.TotalTicks / 10 },
            "low-background" => s with { Background = [new(apps.Identity, s.TotalTicks * 9 / 100)] },
            "idle-game" => s with { GameTicks = 0 },
            "clock" => s with { At = TimeSpan.FromSeconds(1) },
            "impossible-usage" => s with { Background = [new(apps.Identity, s.TotalTicks)] },
            "ambiguous" => s with { Background = [.. s.Background, new(apps.Identity with { ProcessId = 98, Window = 98 }, s.TotalTicks / 8)] },
            "impossible-sum" => s with { Background = [new(apps.Identity, s.TotalTicks / 2),
                new(apps.Identity with { ProcessId = 98, Window = 98 }, s.TotalTicks * 8 / 100)] },
            "unstable-second" => s with { Background = [.. s.Background,
                new(apps.Identity with { ProcessId = 98, Window = 98, CreatedFileTime = s.TotalTicks }, s.TotalTicks / 50)] },
            "duplicate" => s with { Background = [.. s.Background, .. s.Background] },
            _ => s,
        };
        for (int i = 0; i < 8; i++) Assert.Equal(0, mode.Tick().Throttled);
        Assert.Equal(0, apps.Opens);
        Assert.Empty(apps.Writes);
    }

    [Theory]
    [InlineData("pid-reuse")]
    [InlineData("new-window")]
    [InlineData("new-package")]
    [InlineData("unavailable")]
    [InlineData("duplicate")]
    [InlineData("other-policy")]
    [InlineData("app-foreground")]
    [InlineData("game-replaced")]
    [InlineData("alt-tab")]
    [InlineData("guard-busy")]
    public void FreshReviewAndFinalForegroundCheckMustStillMatchBeforeAWrite(string condition)
    {
        var apps = new GameCpuFixture();
        var mode = new BackgroundThrottler(apps);
        mode.SetGames([]);
        using var holder = condition == "guard-busy" ? apps.Gate.TryAcquire() : null;
        apps.Review = target => condition switch
        {
            "pid-reuse" => [target with { CreatedFileTime = target.CreatedFileTime + 1 }],
            "new-window" => [target with { Window = 98 }],
            "new-package" => [target with { App = BackgroundFocusApp.Photos }],
            "unavailable" => null,
            "duplicate" => [target, target],
            _ => [target],
        };
        apps.OnOpen = () =>
        {
            if (condition == "game-replaced") apps.Game = apps.Game with { CreatedFileTime = 98 };
            if (condition == "alt-tab") apps.Foreground = false;
            if (condition == "app-foreground") apps.Background = false;
            if (condition == "other-policy") apps.Mode = BackgroundEfficiency.Other;
        };
        for (int i = 0; i < 4; i++) Assert.Equal(0, mode.Tick().Throttled);
        Assert.Empty(apps.Writes);
        Assert.Equal(apps.Opens, apps.Disposals);
    }

    [Theory]
    [InlineData("game-exit")]
    [InlineData("new-game")]
    [InlineData("foreground")]
    [InlineData("timer")]
    [InlineData("read-error")]
    [InlineData("disable")]
    [InlineData("shutdown")]
    public void ReturnsOnceWhenContextEndsAndDoesNotReapplyOnTheSameGame(string reason)
    {
        var apps = new GameCpuFixture();
        var mode = apps.Start();
        switch (reason)
        {
            case "game-exit": apps.Foreground = false; break;
            case "new-game": apps.Game = apps.Game with { CreatedFileTime = 98 }; break;
            case "foreground": apps.Background = false; break;
            case "timer": apps.Clock.Ticks += BackgroundFocus.Duration.Ticks; break;
            case "read-error": apps.FailProbe = true; break;
            case "disable": mode.Restore(); break;
            case "shutdown": mode.Shutdown(); break;
        }
        mode.Tick();
        apps.Foreground = apps.Background = true;
        apps.FailProbe = false;
        if (reason != "new-game") for (int i = 0; i < 6; i++) mode.Tick();
        mode.Shutdown();
        mode.Shutdown();
        Assert.Equal([BackgroundEfficiency.EcoQoS, BackgroundEfficiency.SystemManaged], apps.Writes);
        Assert.Equal(1, apps.Disposals);
        Assert.False(apps.Gate.IsHeld);
    }

    [Theory]
    [InlineData(BackgroundEfficiency.Other, BackgroundFocusOutcome.ExternalPolicyLeftAlone)]
    [InlineData(BackgroundEfficiency.SystemManaged, BackgroundFocusOutcome.OriginalObserved)]
    [InlineData(BackgroundEfficiency.Exited, BackgroundFocusOutcome.Exited)]
    public void ExternalChangesAndProcessExitAreNeverOverwritten(BackgroundEfficiency observed, BackgroundFocusOutcome expected)
    {
        var apps = new GameCpuFixture();
        var mode = apps.Start();
        apps.Mode = observed;
        Assert.Equal(expected, mode.Tick().Receipt?.Outcome);
        mode.Restore();
        mode.Shutdown();
        Assert.Single(apps.Writes);
        Assert.Equal(1, apps.Disposals);
    }

    [Fact]
    public void ANewWindowOfTheSameGameCannotRenewAnEndedLease()
    {
        var apps = new GameCpuFixture();
        var mode = apps.Start();
        apps.Game = apps.Game with { Window = 90 };
        for (int i = 0; i < 10; i++) mode.Tick();
        Assert.Equal([BackgroundEfficiency.EcoQoS, BackgroundEfficiency.SystemManaged], apps.Writes);
        Assert.Equal(1, apps.Opens);
    }

    [Fact]
    public void RecycledPidAfterStartNeverInheritsRestoration()
    {
        var apps = new GameCpuFixture();
        var mode = apps.Start();
        apps.Identity = apps.Identity with { CreatedFileTime = 77 };
        var pending = mode.Restore();
        Assert.Equal(BackgroundFocusOutcome.RestoreUnconfirmed, pending.Receipt?.Outcome);
        mode.Tick();
        mode.Shutdown();
        Assert.Single(apps.Writes);
    }

    [Fact]
    public void SuccessfulSetterWithoutReadbackIsNotAClaimOfChange()
    {
        var apps = new GameCpuFixture { IgnoreApply = true };
        var mode = new BackgroundThrottler(apps);
        mode.SetGames([]);
        for (int i = 0; i < 12; i++) Assert.Equal(0, mode.Tick().Throttled);
        Assert.Single(apps.Writes);
        Assert.Equal(1, apps.Opens);
    }
}
