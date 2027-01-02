using Opti.Native;
using Opti.ViewModels;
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

    [Fact]
    public void ActualGamePage_AThenBThenSameLifetimeA_DoesNotReacquireOrMisattributeReceipt()
    {
        var folder = Directory.CreateTempSubdirectory("opti-consumed-game-");
        try
        {
            var apps = new GameCpuFixture();
            var a = apps.Game;
            var services = new ViewModelTests.FakeServices(folder.FullName, "desktop-rtx", _ => 8) { Processes = apps };
            var main = new MainViewModel(services);
            var page = main.Game;
            main.Navigate(page);
            try
            {
                page.ThrottleBackground = true; // actual existing user opt-in
                for (int i = 0; i < 3; i++) page.Tick();
                Assert.Single(apps.Writes);
                Assert.Contains("подтвердила EcoQoS", page.ThrottleStatus);
                apps.Game = a with { Name = "GTA5", ProcessId = a.ProcessId + 1, CreatedFileTime = a.CreatedFileTime + 1, Window = 300 };
                page.Tick(); // exact prior lease restored
                Assert.Equal(2, apps.Writes.Count);
                for (int i = 0; i < 4; i++) page.Tick();
                Assert.Equal(3, apps.Writes.Count);
                Assert.Contains("подтвердила EcoQoS", page.ThrottleStatus);
                apps.Game = a with { Window = 301 }; // still original game lifetime
                page.Tick(); // exact second lease restored
                for (int i = 0; i < 8; i++) page.Tick();
                Assert.Equal([BackgroundEfficiency.EcoQoS, BackgroundEfficiency.SystemManaged,
                    BackgroundEfficiency.EcoQoS, BackgroundEfficiency.SystemManaged], apps.Writes);
                Assert.Equal(2, apps.Opens);
                Assert.Contains("Повторных изменений нет", page.ThrottleStatus);
                Assert.DoesNotContain("подтвердила EcoQoS", page.ThrottleStatus);
                Assert.True(services.Settings.ThrottleBackground);
                Assert.Empty(services.Journal.GetAll());
                Assert.All(services.Map.Values, backend => Assert.Empty(backend.Writes));
                Assert.False(apps.Gate.IsHeld);
            }
            finally { page.Shutdown(); }
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void ProvenNoWriteRefusalCanRetryOnlyWithFreshPressureEvidence()
    {
        var apps = new GameCpuFixture { RefuseApply = true };
        var mode = new BackgroundThrottler(apps);
        mode.SetGames([]);
        for (int i = 0; i < 3; i++) mode.Tick();
        Assert.Equal(BackgroundFocusOutcome.NotStarted, mode.Tick().Receipt?.Outcome);
        Assert.Empty(apps.Writes);
        Assert.Equal(1, apps.Opens);
        apps.RefuseApply = false;
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(0, mode.Tick().Throttled);
            Assert.Empty(apps.Writes);
        }
        Assert.Equal(BackgroundFocusOutcome.Active, mode.Tick().Receipt?.Outcome);
        Assert.Single(apps.Writes);
        Assert.Equal(2, apps.Opens);
        mode.Shutdown();
        Assert.Equal(2, apps.Writes.Count);
    }

    [Fact]
    public void ConfirmedExternalPolicyForSameTargetLifetimeIsPreservedAcrossDifferentGameAndWindow()
    {
        var apps = new GameCpuFixture();
        var mode = apps.Start();
        var target = apps.Identity;
        apps.Mode = BackgroundEfficiency.Other;
        Assert.Equal(BackgroundFocusOutcome.ExternalPolicyLeftAlone, mode.Tick().Receipt?.Outcome);
        Assert.Single(apps.Writes);
        Assert.False(apps.Gate.IsHeld);
        // Later a user/Windows policy changes again. No authority for Opti to
        // overwrite that same exact process lifetime under another game or window.
        apps.Mode = BackgroundEfficiency.SystemManaged;
        apps.Identity = target with { Window = 101 };
        apps.Game = apps.Game with { Name = "GTA5", CreatedFileTime = 87, Window = 200 };
        for (int i = 0; i < 3; i++) mode.Tick();
        var blocked = mode.Tick();
        Assert.Equal(ThrottleSuppression.ExternalTargetPolicy, blocked.Suppression);
        Assert.Null(blocked.Receipt);
        Assert.Single(apps.Writes);
        Assert.Equal(1, apps.Opens);
        Assert.Equal(1, apps.Reviews);

        // A genuinely new target lifetime isn't inferred to have the old external
        // policy. The original, unchanged eligibility/readback guards still apply.
        apps.Identity = target with { CreatedFileTime = 88 };
        for (int i = 0; i < 3; i++) mode.Tick();
        Assert.Equal(BackgroundFocusOutcome.Active, mode.Tick().Receipt?.Outcome);
        Assert.Equal(2, apps.Opens);
        Assert.Equal(2, apps.Writes.Count);
        mode.Shutdown();
    }

    [Fact]
    public void BoundNeverEvictsStillLiveGameLifetimesOrAllowsAdditionalMutationAtCap()
    {
        var apps = new GameCpuFixture();
        var mode = new BackgroundThrottler(apps);
        mode.SetGames([]);
        var first = apps.Game;
        for (int trial = 0; trial < BackgroundThrottler.MaximumConsumedGameLifetimes; trial++)
        {
            apps.Game = first with { CreatedFileTime = first.CreatedFileTime + trial };
            for (int i = 0; i < 3; i++) mode.Tick();
            Assert.Equal(BackgroundFocusOutcome.Active, mode.Tick().Receipt?.Outcome);
            Assert.Equal(BackgroundFocusOutcome.Restored, mode.Restore().Receipt?.Outcome);
        }
        int count = apps.Writes.Count;
        int reviews = apps.Reviews;
        apps.Game = first with { CreatedFileTime = 9999 };
        Assert.Equal(ThrottleSuppression.HistoryFull, mode.Tick().Suppression);
        for (int i = 0; i < 8; i++) mode.Tick();
        Assert.Equal(count, apps.Writes.Count);
        Assert.Equal(reviews, apps.Reviews);
        apps.Game = first;
        Assert.Equal(ThrottleSuppression.AlreadyTriedGameLifetime, mode.Tick().Suppression);
        Assert.Equal(count, apps.Writes.Count);
        Assert.False(apps.Gate.IsHeld);
        mode.Shutdown();
    }

    [Fact]
    public void AcceptedSetterWithoutEffectConsumesGameEvenAfterAnotherLifetime()
    {
        var apps = new GameCpuFixture { IgnoreApply = true };
        var mode = new BackgroundThrottler(apps);
        mode.SetGames([]);
        var first = apps.Game;
        for (int i = 0; i < 3; i++) mode.Tick();
        Assert.Equal(BackgroundFocusOutcome.OriginalObserved, mode.Tick().Receipt?.Outcome);
        Assert.Single(apps.Writes);
        apps.IgnoreApply = false;
        apps.Game = first with { CreatedFileTime = 71 };
        for (int i = 0; i < 4; i++) mode.Tick();
        Assert.Equal(2, apps.Writes.Count);
        mode.Restore();
        apps.Game = first;
        for (int i = 0; i < 8; i++) mode.Tick();
        Assert.Equal(3, apps.Writes.Count);
        Assert.Equal(2, apps.Opens);
        mode.Shutdown();
    }


    [Fact]
    public void ExceptionAfterPossibleWriteBlocksAnyNewGameWithoutInventingReceipt()
    {
        var apps = new GameCpuFixture { IgnoreApply = true, ThrowOnNextDispose = true };
        var mode = new BackgroundThrottler(apps);
        mode.SetGames([]);
        for (int i = 0; i < 3; i++) mode.Tick();
        // Native setter returned Accepted, but the original-state observation
        // could not complete its target disposal. No trusted terminal receipt.
        Assert.Throws<Exception>(() => mode.Tick());
        Assert.Single(apps.Writes);
        Assert.False(apps.Gate.IsHeld);
        var unknown = mode.Tick();
        Assert.Equal(BackgroundFocusOutcome.ApplyUnconfirmed, unknown.Receipt?.Outcome);
        Assert.False(unknown.Receipt!.CanStop);
        Assert.Equal(0, unknown.Throttled);
        apps.IgnoreApply = false;
        apps.Game = apps.Game with { CreatedFileTime = 87, Window = 300 };
        for (int i = 0; i < 8; i++) mode.Tick();
        Assert.Single(apps.Writes);
        Assert.Equal(1, apps.Opens);
        mode.Shutdown();
    }

    [Fact]
    public void DisposalExceptionBeforeAnyWriteDoesNotConsumeGame()
    {
        var apps = new GameCpuFixture { RefuseApply = true, ThrowOnNextDispose = true };
        var mode = new BackgroundThrottler(apps);
        mode.SetGames([]);
        for (int i = 0; i < 3; i++) mode.Tick();
        Assert.Throws<Exception>(() => mode.Tick());
        Assert.Empty(apps.Writes);
        Assert.False(apps.Gate.IsHeld);
        apps.RefuseApply = false;
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(0, mode.Tick().Throttled);
            Assert.Empty(apps.Writes);
        }
        Assert.Equal(1, mode.Tick().Throttled);
        Assert.Single(apps.Writes);
        mode.Shutdown();
    }


    [Fact]
    public void InterruptedStartKeepsActualHeldLeaseForSingleExistingRestore()
    {
        var apps = new GameCpuFixture { ThrowOnReadAfterApply = true };
        var first = apps.Game;
        var mode = new BackgroundThrottler(apps);
        mode.SetGames([]);
        for (int i = 0; i < 3; i++) mode.Tick();
        Assert.Throws<Exception>(() => mode.Tick());
        Assert.Single(apps.Writes);
        Assert.True(apps.Gate.IsHeld);
        Assert.Equal(0, apps.Disposals);
        var returned = mode.Restore();
        Assert.Equal(BackgroundFocusOutcome.Restored, returned.Receipt?.Outcome);
        Assert.Equal([BackgroundEfficiency.EcoQoS, BackgroundEfficiency.SystemManaged], apps.Writes);
        Assert.Equal(1, apps.Disposals);
        Assert.False(apps.Gate.IsHeld);
        for (int i = 0; i < 8; i++) mode.Tick();
        Assert.Equal(2, apps.Writes.Count);
        apps.Game = first with { CreatedFileTime = 87, Window = 300 };
        for (int i = 0; i < 4; i++) mode.Tick();
        Assert.Equal(3, apps.Writes.Count); // resolved original lease, fresh B only
        mode.Shutdown();
        Assert.Equal(4, apps.Writes.Count);
    }

}
