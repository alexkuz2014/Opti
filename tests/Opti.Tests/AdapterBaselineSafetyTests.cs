using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;

namespace Opti.Tests;

public sealed class AdapterBaselineSafetyTests
{
    private static NetAdapterInfo Adapter(string name) => new()
    {
        Name = name, Kind = NetAdapterKind.Ethernet, IsUp = true, RssEnabled = false,
        EnergySavingKeywords = ["*EEE"],
    };

    private sealed class Fixture
    {
        public readonly SystemProfile Profile = new() { Cpu = { Threads = 8 } };
        public readonly BackendRegistry Backends;
        public readonly InMemoryBackend Network;
        public readonly InMemoryChangeJournal Journal = new();
        public readonly IFix Fix;

        public Fixture(bool rss, params NetAdapterInfo[] adapters)
        {
            Profile.Network.AddRange(adapters);
            Fix = rss ? new NetRssOnFix() : new NetEeeOffFix();
            Backends = ProfileSeeder.CreateEmulation(Profile, out var map);
            Network = map[ChangeType.NetAdapter];
        }

        public string Target(string name) => Fix is NetRssOnFix
            ? Targets.NetAdapter(name, "Rss") : Targets.NetAdapterAdvanced(name, "*EEE");

        public ApplyReport Apply() => new ApplyService(Backends, Journal, null).Apply(Profile, [Fix], UserGoal.LowLatency);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(false, "2")]
    [InlineData(false, "Automatic")]
    [InlineData(true, null)]
    [InlineData(true, "NotSupported")]
    [InlineData(true, "")]
    public void UnrestorableDriverState_RejectsWholeFixBeforeFirstWrite(bool rss, string? reading)
    {
        var f = new Fixture(rss, Adapter("LAN"), Adapter("Dock"));
        f.Network.Seed(f.Target("Dock"), reading is null ? StateValue.Missing : StateValue.Str(reading));

        var report = f.Apply();

        Assert.Equal(FixOutcome.Failed, Assert.Single(report.Results).Outcome);
        Assert.Empty(f.Network.Writes);
        Assert.Empty(f.Journal.GetAll());
        Assert.False(report.RebootRequired);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AlreadySatisfiedAdapter_IsNotClaimedOrTouchedDuringRollback(bool rss)
    {
        var f = new Fixture(rss, Adapter("LAN"), Adapter("Dock"));
        var desired = StateValue.Str(rss ? "Enabled" : "0");
        f.Network.Seed(f.Target("LAN"), desired);
        var before = f.Network.Snapshot().OrderBy(kv => kv.Key).ToArray();

        var report = f.Apply();

        Assert.Equal(FixOutcome.Applied, Assert.Single(report.Results).Outcome);
        Assert.Equal(!rss, report.RebootRequired);
        Assert.Equal(f.Target("Dock"), Assert.Single(f.Journal.GetAll()).Target);
        Assert.Equal(desired, f.Network.Read(f.Target("Dock")));
        var rollback = new RollbackService(f.Backends, f.Journal).RollbackSession(report.SessionId);
        Assert.Empty(rollback.Errors);
        Assert.Single(rollback.Restored);
        Assert.All(f.Network.Writes, w => Assert.Equal(f.Target("Dock"), w.Target));
        Assert.Equal(before, f.Network.Snapshot().OrderBy(kv => kv.Key));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DuplicateOrAmbiguousNames_NeverReachTheDriver(bool rss)
    {
        var disconnected = Adapter("dock");
        disconnected.IsUp = false;
        var f = new Fixture(rss, Adapter("Dock"), disconnected, Adapter(""), Adapter("  LAN"),
            Adapter("Adapter [2]"), Adapter("LAN|2"), Adapter("Ethernet 3"));

        Assert.Equal(FixOutcome.Applied, Assert.Single(f.Apply().Results).Outcome);

        Assert.Equal(f.Target("Ethernet 3"), Assert.Single(f.Network.Writes).Target);
        Assert.Single(f.Journal.GetAll());
    }

    [Fact]
    public void Rss_ThreadRequirementAlsoAppliesToDirectCalls()
    {
        var f = new Fixture(true, Adapter("LAN"));
        f.Profile.Cpu.Threads = 2;

        Assert.False(f.Fix.IsApplicable(f.Profile));
        f.Apply();

        Assert.Empty(f.Network.Writes);
        Assert.Empty(f.Journal.GetAll());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnknownCapability_IsNotEvidenceThatTheFixWasAlreadyApplied(bool rss)
    {
        var unknown = Adapter("LAN");
        unknown.RssEnabled = null;
        unknown.EnergySavingKeywords.Clear();
        var down = Adapter("Dock");
        down.IsUp = false;
        var f = new Fixture(rss, unknown, down);

        Assert.False(f.Fix.IsApplicable(f.Profile));
        Assert.False(f.Fix.IsAlreadyApplied(f.Profile));
        Assert.Equal(FixOutcome.Failed, Assert.Single(f.Apply().Results).Outcome);

        Assert.Empty(f.Network.Writes);
        Assert.Empty(f.Journal.GetAll());
    }

    [Fact]
    public void Eee_OnlyRecognizedPowerOptionsOnEthernetCanChange()
    {
        var ethernet = Adapter("LAN");
        ethernet.EnergySavingKeywords = ["*EEE", "*eee", "EEELinkAdvertisement", "VendorOption"];
        var wifi = Adapter("Wi-Fi");
        wifi.Kind = NetAdapterKind.WiFi;
        var f = new Fixture(false, ethernet, wifi);

        var result = Assert.Single(f.Apply().Results);

        Assert.Equal(FixOutcome.Applied, result.Outcome);
        Assert.Equal(new[] { f.Target("LAN"), Targets.NetAdapterAdvanced("LAN", "EEELinkAdvertisement") },
            f.Network.Writes.Select(w => w.Target));
        Assert.Equal(StateValue.Str("1"), f.Network.Read(Targets.NetAdapterAdvanced("LAN", "VendorOption")));
        Assert.Equal(StateValue.Str("1"), f.Network.Read(f.Target("Wi-Fi")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DriverDisappearsAfterFirstWrite_StopAndCompensateRatherThanRecreate(bool rss)
    {
        var f = new Fixture(rss, Adapter("LAN"), Adapter("Dock"));
        f.Network.FailWriteWhen = target =>
        {
            if (target == f.Target("LAN")) f.Network.Seed(f.Target("Dock"), StateValue.Missing);
            return false;
        };

        var result = Assert.Single(f.Apply().Results);

        Assert.Equal(FixOutcome.Failed, result.Outcome);
        Assert.False(result.CompensationIncomplete);
        Assert.True(Assert.Single(f.Journal.GetAll()).RolledBack);
        Assert.Equal(StateValue.Str(rss ? "Disabled" : "1"), f.Network.Read(f.Target("LAN")));
        Assert.Equal(StateValue.Missing, f.Network.Read(f.Target("Dock")));
        Assert.All(f.Network.Writes, w => Assert.Equal(f.Target("LAN"), w.Target));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AlreadyInDesiredLiveState_IsNeutralWithoutWritesOrReboot(bool rss)
    {
        var f = new Fixture(rss, Adapter("LAN"));
        f.Network.Seed(f.Target("LAN"), StateValue.Str(rss ? "Enabled" : "0"));

        var report = f.Apply();

        Assert.Equal(FixOutcome.NothingToChange, Assert.Single(report.Results).Outcome);
        Assert.Empty(f.Network.Writes);
        Assert.Empty(f.Journal.GetAll());
        Assert.False(report.RebootRequired);
    }

    private sealed class UnverifiedAdapter(InMemoryBackend backend) : IStateBackend
    {
        public ChangeType Type => backend.Type;
        public StateValue Read(string target) => backend.Read(target);
        public void Write(string target, StateValue value) => backend.Write(target, value);
        public bool IsCurrent(string target, StateValue value) => false;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnverifiedFirstAdapter_DoesNotProceedToTheNextOne(bool rss)
    {
        var f = new Fixture(rss, Adapter("LAN"), Adapter("Dock"));
        var backends = new BackendRegistry([new UnverifiedAdapter(f.Network)]);

        var report = new ApplyService(backends, f.Journal, null).Apply(f.Profile, [f.Fix], UserGoal.LowLatency);

        var result = Assert.Single(report.Results);
        Assert.Equal(FixOutcome.Unverified, result.Outcome);
        Assert.Equal(f.Target("LAN"), Assert.Single(result.Unverified).Target);
        Assert.Equal(f.Target("LAN"), Assert.Single(f.Network.Writes).Target);
        Assert.Single(f.Journal.GetAll());
    }
}
