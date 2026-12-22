using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;

namespace Opti.Tests;

public sealed class PowerBatchSafetyTests
{
    private const string Balanced = "381b4222-f694-41f0-9685-ff5bb260df2e";
    private static string CpuLimit(string scheme) =>
        Targets.PowerAc(scheme, PowerGuids.SubProcessor, PowerGuids.ProcThrottleMax);

    private sealed class Fixture
    {
        public readonly SystemProfile Profile;
        public readonly BackendRegistry Backends;
        public readonly InMemoryBackend Power;
        public readonly InMemoryChangeJournal Journal = new();

        public Fixture(string profile = "desktop-rtx")
        {
            Profile = TestProfiles.Load(profile);
            Backends = ProfileSeeder.CreateEmulation(Profile, out var map);
            Power = map[ChangeType.PowerSetting];
        }

        public ApplyReport Run(params IFix[] fixes) =>
            new ApplyService(Backends, Journal, null).Apply(Profile, fixes, UserGoal.MaxFps, sessionId: "same");

        public void Refused(params IFix[] fixes)
        {
            var report = Run(fixes);
            Assert.Empty(Power.Writes);
            Assert.Empty(Journal.GetAll());
            Assert.All(report.Results, r => Assert.Equal(FixOutcome.Failed, r.Outcome));
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public void NonAcOrUnknownPower_DirectCallsAndPlanningBothRefuse(bool? onAc)
    {
        var f = new Fixture();
        f.Profile.Power.OnAcPower = onAc;
        IFix[] actions = [new PowerSchemePerfFix(), new PowerAcTuningFix()];
        f.Refused(actions);
        Assert.All(actions, a => Assert.False(a.IsApplicable(f.Profile)));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void PortableHardware_DirectCallsCannotSwitchWholeScheme(bool laptop, bool battery)
    {
        var f = new Fixture();
        f.Profile.Device.IsLaptop = laptop;
        f.Profile.Device.HasBattery = battery;
        var action = new PowerSchemePerfFix();
        f.Refused(action);
        Assert.False(action.IsApplicable(f.Profile));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not a scheme")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public void MissingOrMalformedAnalysisScheme_CannotBeReplacedByAnyLiveScheme(string? scheme)
    {
        var f = new Fixture();
        f.Profile.Power.ActiveSchemeGuid = scheme;
        IFix[] actions = [new PowerSchemePerfFix(), new PowerAcTuningFix()];
        f.Refused(actions);
        Assert.All(actions, a => Assert.False(a.IsApplicable(f.Profile)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not a scheme")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData(PowerGuids.HighPerformance)]
    public void LaptopSchemeMissingOrChanged_DoesNotTouchOverlayFirst(string? live)
    {
        var f = new Fixture("laptop-optimus");
        f.Power.Seed(Targets.ActiveScheme, live is null ? StateValue.Missing : StateValue.Str(live));
        f.Refused(new PowerAcTuningFix());
    }

    [Fact]
    public void DifferentValidLiveScheme_RejectsBothOperations()
    {
        var f = new Fixture();
        f.Power.Seed(Targets.ActiveScheme, StateValue.Str(Balanced));
        f.Refused(new PowerSchemePerfFix(), new PowerAcTuningFix());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("00000000-0000-0000-0000-000000000000")] // Пользователь уже выбрал сбалансированный режим.
    public void UnknownOrChangedOverlay_IsNotReplacedFromOldProfile(string? live)
    {
        var f = new Fixture("laptop-optimus");
        f.Power.Seed(Targets.PowerOverlay, live is null ? StateValue.Missing : StateValue.Str(live));
        f.Refused(new PowerAcTuningFix());
    }

    [Fact]
    public void ConfirmedLaptop_WritesOnlyKnownAcValuesAndRestoresThem()
    {
        var f = new Fixture("laptop-optimus");
        string usb = Targets.PowerAc(Balanced, PowerGuids.SubUsb, PowerGuids.UsbSelectiveSuspend);
        f.Power.Seed(usb, StateValue.Str("1"));
        var before = f.Power.Snapshot().OrderBy(x => x.Key).ToArray();

        var report = f.Run(new PowerAcTuningFix());

        Assert.Equal(FixOutcome.Applied, Assert.Single(report.Results).Outcome);
        Assert.Equal(new[] { Targets.PowerOverlay, usb }, f.Power.Writes.Select(w => w.Target));
        Assert.All(f.Journal.GetAll(), r => Assert.True(r.Previous!.Exists));
        var rollback = new RollbackService(f.Backends, f.Journal).RollbackSession(report.SessionId);
        Assert.Empty(rollback.Errors);
        Assert.Equal(before, f.Power.Snapshot().OrderBy(x => x.Key));
    }

    [Fact]
    public void VerifiedSwitchInThisBatch_AllowsOnlyThatNewScheme_AndRestoresBothChanges()
    {
        var f = new Fixture();
        string original = f.Profile.Power.ActiveSchemeGuid!;
        string target = CpuLimit(PowerGuids.HighPerformance);
        f.Power.Seed(target, StateValue.Str("75"));
        var before = f.Power.Snapshot().OrderBy(x => x.Key).ToArray();

        var report = f.Run(new PowerSchemePerfFix(), new PowerAcTuningFix());

        Assert.All(report.Results, r => Assert.Equal(FixOutcome.Applied, r.Outcome));
        Assert.Equal(new[] { Targets.ActiveScheme, target }, f.Power.Writes.Select(w => w.Target));
        Assert.Equal("100", f.Power.Read(target).Value);
        Assert.Equal(original, f.Profile.Power.ActiveSchemeGuid);
        var rollback = new RollbackService(f.Backends, f.Journal).RollbackSession(report.SessionId);
        Assert.Empty(rollback.Errors);
        Assert.Equal(before, f.Power.Snapshot().OrderBy(x => x.Key));
    }

    [Fact]
    public void OldSwitchInSameSession_DoesNotAuthorizeAnotherBatch()
    {
        var f = new Fixture();
        string target = CpuLimit(PowerGuids.HighPerformance);
        f.Power.Seed(target, StateValue.Str("75"));
        Assert.Equal(FixOutcome.Applied, Assert.Single(f.Run(new PowerSchemePerfFix()).Results).Outcome);
        f.Power.Writes.Clear();

        var result = Assert.Single(f.Run(new PowerAcTuningFix()).Results);

        Assert.Equal(FixOutcome.Failed, result.Outcome);
        Assert.Empty(f.Power.Writes);
        Assert.Equal(Targets.ActiveScheme, Assert.Single(f.Journal.GetAll()).Target);
    }

    [Fact]
    public void FailedSwitch_DoesNotFallBackToTuningTheOldPlan()
    {
        var f = new Fixture();
        f.Power.FailWriteWhen = target => target == Targets.ActiveScheme;
        f.Refused(new PowerSchemePerfFix(), new PowerAcTuningFix());
    }

    private sealed class UnverifiedSwitch(InMemoryBackend power) : IStateBackend
    {
        public ChangeType Type => power.Type;
        public StateValue Read(string target) => power.Read(target);
        public void Write(string target, StateValue value) => power.Write(target, value);
        public bool IsCurrent(string target, StateValue value) => target != Targets.ActiveScheme && Read(target) == value;
    }

    [Fact]
    public void MatchingTargetWithoutVerifiedSwitch_DoesNotAuthorizeFurtherWrites()
    {
        var f = new Fixture();
        f.Power.Seed(CpuLimit(PowerGuids.HighPerformance), StateValue.Str("75"));
        var backends = new BackendRegistry([new UnverifiedSwitch(f.Power)]);

        var report = new ApplyService(backends, f.Journal, null).Apply(f.Profile,
            [new PowerSchemePerfFix(), new PowerAcTuningFix()], UserGoal.MaxFps);

        Assert.Equal(FixOutcome.Unverified, report.Results[0].Outcome);
        Assert.Equal(FixOutcome.Failed, report.Results[1].Outcome);
        Assert.Equal(PowerGuids.HighPerformance, f.Power.Read(Targets.ActiveScheme).Value);
        Assert.Equal(Targets.ActiveScheme, Assert.Single(f.Power.Writes).Target);
    }

    [Fact]
    public void SchemeChangesBetweenWrites_AreNotFollowed_AndPriorChangeIsCompensated()
    {
        var f = new Fixture();
        string original = f.Profile.Power.ActiveSchemeGuid!;
        f.Power.FailWriteWhen = target =>
        {
            if (target == CpuLimit(original)) f.Power.Seed(Targets.ActiveScheme, StateValue.Str(Balanced));
            return false;
        };

        var result = Assert.Single(f.Run(new PowerAcTuningFix()).Results);

        Assert.Equal(FixOutcome.Failed, result.Outcome);
        Assert.False(result.CompensationIncomplete);
        Assert.Equal(Balanced, f.Power.Read(Targets.ActiveScheme).Value);
        Assert.Equal("70", f.Power.Read(CpuLimit(original)).Value);
        Assert.True(Assert.Single(f.Journal.GetAll()).RolledBack);
        Assert.All(f.Power.Writes, w => Assert.Equal(CpuLimit(original), w.Target));
    }
}
