using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;
using Opti.Native;
using Opti.ViewModels;

namespace Opti.Tests;

public sealed class LivePowerSourceGuardTests : IDisposable
{
    private const string AcLinePower = Targets.AcLinePower;
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("opti-live-power-");
    public void Dispose() => _root.Delete(true);

    private sealed class Fixture
    {
        public readonly SystemProfile Profile;
        public readonly BackendRegistry Backends;
        public readonly InMemoryBackend Power;
        public readonly InMemoryChangeJournal Journal = new();
        public string Scheme => Profile.Power.ActiveSchemeGuid!;
        public string Limit => Targets.PowerAc(Scheme, PowerGuids.SubProcessor, PowerGuids.ProcThrottleMax);
        public string Usb => Targets.PowerAc(Scheme, PowerGuids.SubUsb, PowerGuids.UsbSelectiveSuspend);

        public Fixture(string profile)
        {
            Profile = TestProfiles.Load(profile);
            Backends = ProfileSeeder.CreateEmulation(Profile, out var map);
            Power = map[ChangeType.PowerSetting];
            Power.Seed(AcLinePower, StateValue.DWord(1));
            Power.Seed(Usb, StateValue.Str("1"));
        }

        public ApplyReport Apply(params IFix[] fixes) =>
            new ApplyService(Backends, Journal, restore: null).Apply(Profile, fixes, UserGoal.MaxFps);
    }

    [Theory]
    [InlineData("desktop-rtx", "offline")]
    [InlineData("desktop-rtx", "unknown")]
    [InlineData("desktop-rtx", "invalid-type")]
    [InlineData("gta-majestic-pc", "unknown")]
    [InlineData("laptop-optimus", "offline")]
    [InlineData("laptop-optimus", "unknown")]
    [InlineData("laptop-optimus", "invalid-value")]
    public void StalePluggedInSnapshotDoesNotAuthorizeCurrentWrite(string profile, string live)
    {
        var f = new Fixture(profile);
        f.Power.Seed(AcLinePower, live switch
        {
            "offline" => StateValue.DWord(0),
            "invalid-type" => StateValue.Str("1"),
            "invalid-value" => StateValue.DWord(255),
            _ => StateValue.Missing,
        });
        IFix action = profile == "laptop-optimus" ? new PowerAcTuningFix() : new PowerSchemePerfFix();
        Assert.True(action.IsApplicable(f.Profile)); // снимок годится для плана, но не разрешает запись

        var result = Assert.Single(f.Apply(action).Results);

        Assert.Equal(FixOutcome.Failed, result.Outcome);
        Assert.Contains("питание от сети", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(f.Power.Writes);
        Assert.Empty(f.Journal.GetAll());
        Assert.True(f.Profile.Power.OnAcPower);
    }

    [Theory]
    [InlineData(true, (byte)1, true)]
    [InlineData(true, (byte)0, false)]
    [InlineData(true, (byte)255, null)]
    [InlineData(true, (byte)2, null)]
    [InlineData(false, (byte)1, null)]
    public void ReadOnlyBackendExposesAReportedStateNotAWritableSetting(bool success, byte raw, bool? expected)
    {
        int reads = 0;
#pragma warning disable CA1416 // Только подставное состояние; никаких WinAPI или powercfg.
        var backend = new WindowsPowerBackend(runner: null, observeAcLinePower: () =>
        {
            reads++;
            return PowerNative.ReadStatus(() => (success, raw, (byte)255, (byte)255), out _).OnAc;
        });
        Assert.Equal(expected is { } ac ? StateValue.DWord(ac ? 1u : 0u) : StateValue.Missing, backend.Read(AcLinePower));
        Assert.Throws<ArgumentException>(() => backend.Write(AcLinePower, StateValue.DWord(1)));
#pragma warning restore CA1416
        Assert.Equal(1, reads);
    }

    private sealed class DeniedAcRead(InMemoryBackend state) : IStateBackend
    {
        public ChangeType Type => state.Type;
        public StateValue Read(string target) => target == AcLinePower
            ? throw new UnauthorizedAccessException("fixture-private") : state.Read(target);
        public void Write(string target, StateValue value) => state.Write(target, value);
    }

    [Fact]
    public void FailedReadIsNotBatteryOrACAndDoesNotAuthorizeWrite()
    {
        var f = new Fixture("desktop-rtx");
        var reg = new BackendRegistry([new DeniedAcRead(f.Power)]);
        var report = new ApplyService(reg, f.Journal, restore: null)
            .Apply(f.Profile, [new PowerSchemePerfFix()], UserGoal.MaxFps);
        var result = Assert.Single(report.Results);
        Assert.Equal(FixOutcome.Failed, result.Outcome);
        Assert.Contains("Не удалось подтвердить питание от сети", result.Error);
        Assert.DoesNotContain("fixture-private", result.Error);
        Assert.Empty(f.Power.Writes);
        Assert.Empty(f.Journal.GetAll());
    }

    [Fact]
    public void AlreadySelectedSchemeIsANoOpEvenWhenAcIsUnconfirmed()
    {
        var f = new Fixture("desktop-rtx");
        f.Profile.Power.ActiveSchemeGuid = PowerGuids.HighPerformance;
        f.Power.Seed(Targets.ActiveScheme, StateValue.Str(PowerGuids.HighPerformance));
        var reg = new BackendRegistry([new DeniedAcRead(f.Power)]);

        var report = new ApplyService(reg, f.Journal, restore: null)
            .Apply(f.Profile, [new PowerSchemePerfFix()], UserGoal.MaxFps);

        Assert.Equal(FixOutcome.NothingToChange, Assert.Single(report.Results).Outcome);
        Assert.Empty(f.Power.Writes);
        Assert.Empty(f.Journal.GetAll());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LossOfAcBetweenSettingsStopsLaterWritesWithoutChangingRollbackRules(bool unknown)
    {
        var f = new Fixture("desktop-rtx");
        var limit = f.Limit;
        f.Power.FailWriteWhen = target =>
        {
            if (target == limit) f.Power.Seed(AcLinePower, unknown ? StateValue.Missing : StateValue.DWord(0));
            return false;
        };

        var result = Assert.Single(f.Apply(new PowerAcTuningFix()).Results);

        Assert.Equal(FixOutcome.Failed, result.Outcome);
        Assert.False(result.CompensationIncomplete);
        Assert.Empty(result.Changes);
        Assert.Equal(limit, Assert.Single(result.Compensation!.Restored).Target);
        Assert.True(Assert.Single(f.Journal.GetAll()).RolledBack);
        Assert.Equal(new[] { (limit, StateValue.Str("100")), (limit, StateValue.Str("70")) }, f.Power.Writes);
        Assert.Equal(StateValue.Str("1"), f.Power.Read(f.Usb));
    }

    [Fact]
    public void VerifiedSwitchDoesNotAuthorizeAcTuningAfterSupplyChanges()
    {
        var f = new Fixture("desktop-rtx");
        var tuned = Targets.PowerAc(PowerGuids.HighPerformance, PowerGuids.SubProcessor, PowerGuids.ProcThrottleMax);
        f.Power.Seed(tuned, StateValue.Str("75"));
        f.Power.FailWriteWhen = target =>
        {
            if (target == Targets.ActiveScheme) f.Power.Seed(AcLinePower, StateValue.DWord(0));
            return false;
        };

        var report = f.Apply(new PowerSchemePerfFix(), new PowerAcTuningFix());

        Assert.Equal(FixOutcome.Applied, report.Results[0].Outcome);
        Assert.Equal(FixOutcome.Failed, report.Results[1].Outcome);
        Assert.Equal((Targets.ActiveScheme, StateValue.Str(PowerGuids.HighPerformance)), Assert.Single(f.Power.Writes));
        Assert.Equal(StateValue.Str("75"), f.Power.Read(tuned));
        var row = Assert.Single(f.Journal.GetAll());
        Assert.Equal(Targets.ActiveScheme, row.Target);
        var rollback = new RollbackService(f.Backends, f.Journal).RollbackSession(report.SessionId);
        Assert.Empty(rollback.Errors);
        Assert.Equal(row.Id, Assert.Single(rollback.Restored).Id);
        Assert.Equal(StateValue.Str(f.Scheme), f.Power.Read(Targets.ActiveScheme));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnplugOrUnavailableDuringGuiConfirmation_LeavesSettingsAndReportsWhy(bool unknown)
    {
        var svc = new ViewModelTests.FakeServices(_root.FullName, "desktop-rtx", _ => throw new InvalidOperationException("Не запускать тест"));
        var power = svc.Map[ChangeType.PowerSetting];
        power.Seed(AcLinePower, StateValue.DWord(1));
        var main = new MainViewModel(svc);
        await main.Home.AnalyzeCommand.ExecuteAsync(null);
        main.Analysis.SkipToStrategyCommand.Execute(null);
        var page = Assert.IsType<StrategyViewModel>(main.CurrentPage);
        foreach (var f in page.Fixes) f.IsSelected = f.Id is FixIds.PowerSchemePerf or FixIds.PowerAcTuning;
        Assert.Equal(2, page.SelectedFixes().Count);
        int confirmations = 0;
        svc.Confirm = (_, _) =>
        {
            confirmations++;
            power.Seed(AcLinePower, unknown ? StateValue.Missing : StateValue.DWord(0));
            return Task.FromResult(true);
        };
        await page.ApplyCommand.ExecuteAsync(null);

        Assert.Equal(1, confirmations);
        var applied = Assert.IsType<ApplyViewModel>(main.CurrentPage);
        Assert.Equal(2, applied.Log.Count);
        Assert.All(applied.Log, row => Assert.Equal(Palette.Bad, row.Color));
        Assert.Contains("питание от сети", applied.Log[0].Details[0], StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, main.Session!.FailedFixes.Count);
        Assert.Empty(main.Session.AppliedFixIds);
        Assert.Empty(main.Session.Before);
        Assert.Empty(main.Session.After);
        Assert.Empty(svc.Journal.GetAll());
        Assert.All(svc.Map.Values, backend => Assert.Empty(backend.Writes));
        Assert.False(svc.Restarted);
    }
}
