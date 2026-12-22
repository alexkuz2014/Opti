using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;

namespace Opti.Tests;

public sealed class AdapterPowerSafetyTests
{
    private static readonly StateValue Enabled = StateValue.Str("Enabled");
    private static readonly StateValue Disabled = StateValue.Str("Disabled");
    private static string Target(string name) => Targets.NetAdapter(name, "AllowComputerToTurnOffDevice");
    private static NetAdapterInfo Adapter(string name, NetAdapterKind kind = NetAdapterKind.Ethernet,
        bool up = true, bool? allow = true) => new()
    {
        Name = name, Kind = kind, IsUp = up, AllowComputerToTurnOff = allow,
    };

    private sealed class Fixture : IStateBackend
    {
        public readonly SystemProfile Profile = new() { Power = { OnAcPower = true } };
        public readonly NetAdapterPowerOffFix Fix = new();
        public readonly InMemoryBackend Network = new(ChangeType.NetAdapter);
        public readonly InMemoryChangeJournal Journal = new();
        public readonly BackendRegistry Backends;
        public readonly List<string> Reads = [];
        public bool Verified = true;
        public StateValue? AfterFirstRead;

        public Fixture(params NetAdapterInfo[] adapters)
        {
            Profile.Network.AddRange(adapters);
            foreach (var a in adapters) Network.Seed(Target(a.Name), Enabled);
            Backends = new BackendRegistry([this]);
        }

        public ChangeType Type => ChangeType.NetAdapter;
        public StateValue Read(string target)
        {
            Reads.Add(target);
            var current = Network.Read(target);
            if (Reads.Count == 1 && AfterFirstRead is { } next) Network.Seed(target, next);
            return current;
        }

        public void Write(string target, StateValue value) => Network.Write(target, value);
        public bool IsCurrent(string target, StateValue value) => Verified && Network.Read(target) == value;
        public ApplyReport Apply() => new ApplyService(Backends, Journal, null).Apply(Profile, [Fix], UserGoal.LowLatency);
        public void NoWrite(FixOutcome expected)
        {
            var report = Apply();
            Assert.Empty(Network.Writes);
            Assert.Empty(Journal.GetAll());
            Assert.Equal(expected, Assert.Single(report.Results).Outcome);
        }
    }

    [Theory]
    [InlineData("laptop-optimus")]
    [InlineData("weak-pc")]
    public void DeviceSetting_IsAnExplicitChoiceEvenWhenPluggedIn(string machine)
    {
        var profile = TestProfiles.Load(machine);
        var engine = new StrategyEngine(FixCatalog.All());
        var findings = TestProfiles.Findings(profile);
        var plan = engine.Build(profile, findings, UserGoal.LowLatency);
        var item = Assert.Single(plan.Fixes, x => x.Fix.Id == FixIds.NetAdapterPowerOff);
        Assert.True(AutoFixPolicy.IsCandidate(item));
        item.Selected = true;
        Assert.False(AutoFixPolicy.IsUnattended(item));

        profile.Power.OnAcPower = false;
        Assert.DoesNotContain(engine.Build(profile, findings, UserGoal.LowLatency).Fixes, x => x.Fix.Id == item.Fix.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(null)]
    public void BatteryOrUnconfirmedPower_RejectsDirectApplyBeforeDriverRead(bool? onAc)
    {
        var f = new Fixture(Adapter("Wi-Fi", NetAdapterKind.WiFi));
        f.Profile.Device.IsLaptop = f.Profile.Device.HasBattery = true;
        f.Profile.Power.OnAcPower = onAc;
        f.NoWrite(FixOutcome.Failed);
        Assert.False(f.Fix.IsApplicable(f.Profile));
        Assert.Empty(f.Reads);
    }

    [Fact]
    public void NoSupportedConnectedReading_IsNotEvidenceOfSuccess()
    {
        var f = new Fixture(Adapter("Unknown", allow: null), Adapter("Cable", up: false),
            Adapter("Virtual", NetAdapterKind.Other), Adapter("No media", NetAdapterKind.Unknown));
        Assert.False(f.Fix.IsApplicable(f.Profile));
        Assert.False(f.Fix.IsAlreadyApplied(f.Profile));
        f.NoWrite(FixOutcome.Failed);
        Assert.Empty(f.Reads);
    }

    [Fact]
    public void OnlyUniqueLiteralConnectedAndEnabledTargets_AreReadOrChanged()
    {
        var f = new Fixture(Adapter("LAN"), Adapter("lan", up: false), Adapter("Dock*"),
            Adapter("Wired [2]"), Adapter("  Wired"), Adapter("Bad|Name"), Adapter("Wi-Fi", NetAdapterKind.WiFi),
            Adapter("Virtual", NetAdapterKind.Other), Adapter("Disabled", allow: false), Adapter("Unknown", allow: null));

        var result = Assert.Single(f.Apply().Results);

        Assert.Equal(FixOutcome.Applied, result.Outcome);
        Assert.All(f.Reads, target => Assert.Equal(Target("Wi-Fi"), target));
        Assert.Equal(Target("Wi-Fi"), Assert.Single(f.Network.Writes).Target);
        Assert.Equal(Target("Wi-Fi"), Assert.Single(f.Journal.GetAll()).Target);
    }

    [Fact]
    public void UnrestorableSecondState_PreventsFirstWrite()
    {
        foreach (var state in new[] { StateValue.Missing, StateValue.Str("NotSupported"), StateValue.Str("enabled"),
                     StateValue.Str("Enabled\nDisabled"), StateValue.DWord(1) })
        {
            var f = new Fixture(Adapter("LAN"), Adapter("Dock"));
            f.Network.Seed(Target("Dock"), state);
            f.NoWrite(FixOutcome.Failed);
            Assert.Equal(state, f.Network.Read(Target("Dock")));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AlreadyDisabledAtAnalysisOrApply_DoesNotAcquireOwnership(bool atAnalysis)
    {
        var f = new Fixture(Adapter("LAN", allow: !atAnalysis));
        if (!atAnalysis) f.Network.Seed(Target("LAN"), Disabled);
        Assert.Equal(atAnalysis, f.Fix.IsAlreadyApplied(f.Profile));
        f.NoWrite(FixOutcome.NothingToChange);
        if (atAnalysis) Assert.Empty(f.Reads);
    }

    [Fact]
    public void DisappearingPropertyAtJournalRead_IsNotRecreated()
    {
        var f = new Fixture(Adapter("LAN")) { AfterFirstRead = StateValue.Missing };
        f.NoWrite(FixOutcome.Failed);
        Assert.Equal(StateValue.Missing, f.Network.Read(Target("LAN")));
    }

    [Fact]
    public void DriverChangesBetweenWrites_CompensatesOnlyTheConfirmedFirstAdapter()
    {
        var f = new Fixture(Adapter("LAN"), Adapter("Dock"));
        f.Network.FailWriteWhen = target =>
        {
            if (target == Target("LAN")) f.Network.Seed(Target("Dock"), StateValue.Missing);
            return false;
        };

        var result = Assert.Single(f.Apply().Results);

        Assert.Equal(FixOutcome.Failed, result.Outcome);
        Assert.False(result.CompensationIncomplete);
        Assert.True(Assert.Single(f.Journal.GetAll()).RolledBack);
        Assert.All(f.Network.Writes, w => Assert.Equal(Target("LAN"), w.Target));
        Assert.Equal(Enabled, f.Network.Read(Target("LAN")));
        Assert.Equal(StateValue.Missing, f.Network.Read(Target("Dock")));
    }

    [Fact]
    public void Rollback_TracksOnlyActualChangesAndPreservesExternalEdits()
    {
        var f = new Fixture(Adapter("LAN"), Adapter("Dock"), Adapter("Wi-Fi", NetAdapterKind.WiFi));
        f.Network.Seed(Target("Dock"), Disabled);

        var report = f.Apply();
        Assert.Equal(FixOutcome.Applied, Assert.Single(report.Results).Outcome);
        Assert.Equal(new[] { Target("LAN"), Target("Wi-Fi") }, f.Network.Writes.Select(w => w.Target));
        Assert.All(f.Journal.GetAll(), record =>
        {
            Assert.Equal(Enabled, record.Before);
            Assert.Equal(Enabled, record.Previous);
            Assert.Equal(Disabled, record.After);
        });
        f.Network.Seed(Target("LAN"), StateValue.Missing);

        var rollback = new RollbackService(f.Backends, f.Journal).RollbackSession(report.SessionId);
        Assert.Empty(rollback.Errors);
        Assert.Equal(Target("Wi-Fi"), Assert.Single(rollback.Restored).Target);
        Assert.Equal(Target("LAN"), Assert.Single(rollback.SkippedChangedExternally).Target);
        Assert.Equal(Enabled, f.Network.Read(Target("Wi-Fi")));
        Assert.Equal(StateValue.Missing, f.Network.Read(Target("LAN")));
        Assert.Equal(Disabled, f.Network.Read(Target("Dock")));
    }

    [Fact]
    public void UnconfirmedFirstWrite_DoesNotProceedToAnotherAdapter()
    {
        var f = new Fixture(Adapter("LAN"), Adapter("Dock")) { Verified = false };
        var result = Assert.Single(f.Apply().Results);
        Assert.Equal(FixOutcome.Unverified, result.Outcome);
        Assert.Equal(Target("LAN"), Assert.Single(result.Unverified).Target);
        Assert.Equal(Target("LAN"), Assert.Single(f.Network.Writes).Target);
        Assert.Single(f.Journal.GetAll());
    }
}
