using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;

namespace Opti.Tests;

public sealed class WindowedSettingsApplyGuardTests
{
    private static readonly string Target = Targets.Reg(GpuPreferenceDgpuFix.Key, WindowedOptimizationsFix.ValueName);
    private const string Before = "AutoHDREnable=0;SwapEffectUpgradeEnable=0;VRROptimizeEnable=1;";
    private const string After = "AutoHDREnable=0;SwapEffectUpgradeEnable=1;VRROptimizeEnable=1;";

    private sealed class Fixture : IStateBackend
    {
        public readonly SystemProfile Profile = new()
        {
            Os = { Build = 26100 },
            Graphics = { WindowedOptimizationsEnabled = false, VrrOptimizationsEnabled = true },
        };
        public readonly WindowedOptimizationsFix Fix = new();
        public readonly InMemoryBackend Registry = new(ChangeType.Registry);
        public readonly InMemoryChangeJournal Journal = new();
        public readonly BackendRegistry Backends;
        public StateValue? ChangeAfterRead;
        public int Reads, FailRead;

        public Fixture()
        {
            Backends = new BackendRegistry([this]);
            Registry.Seed(Target, StateValue.Str(Before));
        }

        public ChangeType Type => ChangeType.Registry;
        public StateValue Read(string target)
        {
            if (++Reads == FailRead) throw new UnauthorizedAccessException();
            var value = Registry.Read(target);
            if (ChangeAfterRead is { } external)
            {
                Registry.Seed(target, external);
                ChangeAfterRead = null;
            }
            return value;
        }
        public void Write(string target, StateValue value) => Registry.Write(target, value);
        public ApplyReport Apply() => new ApplyService(Backends, Journal, null).Apply(Profile, [Fix], UserGoal.MaxFps);
        public void NoWrite(FixOutcome expected = FixOutcome.Failed)
        {
            var result = Assert.Single(Apply().Results);
            Assert.Equal(expected, result.Outcome);
            Assert.Empty(result.Changes);
            Assert.Empty(Registry.Writes);
            Assert.Empty(Journal.GetAll());
        }
    }

    [Theory]
    [InlineData(19045, false, true)]
    [InlineData(0, false, true)]
    [InlineData(26100, null, true)]
    [InlineData(26100, false, null)]
    [InlineData(26100, null, null)]
    [InlineData(26100, null, false)]
    [InlineData(26100, true, true)]
    public void DirectApplyCannotBypassAnalysis(int build, bool? windowed, bool? vrr)
    {
        var f = new Fixture();
        f.Profile.Os.Build = build;
        f.Profile.Graphics.WindowedOptimizationsEnabled = windowed;
        f.Profile.Graphics.VrrOptimizationsEnabled = vrr;
        f.Profile.Displays.Add(new DisplayInfo { VrrSupported = true });
        Assert.False(f.Fix.IsApplicable(f.Profile));
        f.NoWrite(windowed == true && vrr == true ? FixOutcome.NothingToChange : FixOutcome.Failed);
        Assert.Equal(0, f.Reads);
    }

    [Fact]
    public void EnablingGlobalVrrRequiresNonemptyUnanimousSupport()
    {
        var f = new Fixture();
        f.Profile.Graphics.VrrOptimizationsEnabled = false;
        f.Registry.Seed(Target, StateValue.Str("SwapEffectUpgradeEnable=0;VRROptimizeEnable=0;"));
        f.NoWrite();
        f.Profile.Displays.Add(new DisplayInfo { VrrSupported = true });
        f.Profile.Displays.Add(new DisplayInfo());
        f.NoWrite();
        f.Profile.Displays[1].VrrSupported = false;
        f.NoWrite();
        Assert.False(f.Fix.IsApplicable(f.Profile));
        Assert.Equal(0, f.Reads);
    }

    [Fact]
    public void MissingOrOpaqueCurrentValueDoesNotBecomeAString()
    {
        foreach (var value in new[] { StateValue.Missing, StateValue.DWord(0), new StateValue(true, "String", null),
                     new StateValue(true, "ExpandString", Before), new StateValue(true, "MultiString", Before) })
        {
            var f = new Fixture();
            f.Registry.Seed(Target, value);
            f.NoWrite();
            Assert.Equal(value, f.Registry.Read(Target));
        }
    }

    [Theory]
    [InlineData("AutoHDREnable=1;")]
    [InlineData("VRROptimizeEnable=1;")]
    [InlineData("SwapEffectUpgradeEnable=0;")]
    [InlineData("SwapEffectUpgradeEnable=1;VRROptimizeEnable=0;")]
    [InlineData("SwapEffectUpgradeEnable=0;VRROptimizeEnable=0;")]
    [InlineData("SwapEffectUpgradeEnable=2;VRROptimizeEnable=1;")]
    [InlineData("SwapEffectUpgradeEnable=0;VRROptimizeEnable=01;")]
    [InlineData("SwapEffectUpgradeEnable=0;VRROptimizeEnable= 1;")]
    [InlineData("SwapEffectUpgradeEnable=0;VRROptimizeEnable=1=0;")]
    [InlineData(Before + "SWAPEFFECTUPGRADEENABLE=0;")]
    [InlineData(Before + "vrroptimizeenable=0;")]
    [InlineData(Before + "vrroptimizeenable =0;")]
    [InlineData(Before + "VRROptimizeEnable;")]
    [InlineData(Before + "\0Other=1;")]
    public void OneStaleOrAmbiguousFlagBlocksTheWholeChange(string raw)
    {
        var f = new Fixture();
        f.Registry.Seed(Target, StateValue.Str(raw));
        f.NoWrite();
        Assert.Equal(1, f.Reads);
        Assert.Equal(StateValue.Str(raw), f.Registry.Read(Target));
    }

    [Fact]
    public void UserAlreadyEnabledBothSoNoOwnershipIsClaimed()
    {
        var f = new Fixture();
        f.Registry.Seed(Target, StateValue.Str(After));
        f.NoWrite(FixOutcome.NothingToChange);
        Assert.Equal(1, f.Reads);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void UnreadableAtEitherCheckStopsBeforeWriting(int read) => new Fixture { FailRead = read }.NoWrite();

    [Fact]
    public void JournalSnapshotMustMatchEvenForUnrelatedTextOrTypeDrift()
    {
        foreach (var later in new[] { StateValue.Missing, StateValue.Str(After), StateValue.Str(Before + "Extra=1;"),
                     new StateValue(true, "ExpandString", Before) })
        {
            var f = new Fixture { ChangeAfterRead = later };
            f.NoWrite();
            Assert.Equal(2, f.Reads);
            Assert.Equal(later, f.Registry.Read(Target));
        }
    }

    [Theory]
    [InlineData(false, true, Before, After)]
    [InlineData(true, false, "VRROptimizeEnable=0;SwapEffectUpgradeEnable=1", "VRROptimizeEnable=1;SwapEffectUpgradeEnable=1")]
    [InlineData(false, false,
        "X=0;;  vrroptimizeenable=0  ;Другое=А=Б;  SwapEffectUpgradeEnable=0 ;X=0;opaque",
        "X=0;;  vrroptimizeenable=1  ;Другое=А=Б;  SwapEffectUpgradeEnable=1 ;X=0;opaque")]
    public void OnlyFlagDigitsChangeOnceAndRollbackRestoresExactText(bool windowed, bool vrr, string before, string after)
    {
        var f = new Fixture();
        f.Profile.Graphics.WindowedOptimizationsEnabled = windowed;
        f.Profile.Graphics.VrrOptimizationsEnabled = vrr;
        if (!vrr) f.Profile.Displays.AddRange([new() { VrrSupported = true }, new() { VrrSupported = true }]);
        f.Registry.Seed(Target, StateValue.Str(before));
        Assert.True(f.Fix.IsApplicable(f.Profile));
        var report = f.Apply();
        Assert.Equal(FixOutcome.Applied, Assert.Single(report.Results).Outcome);
        Assert.Equal(3, f.Reads);
        Assert.Equal(FixOutcome.NothingToChange, Assert.Single(f.Apply().Results).Outcome);
        Assert.Equal((Target, StateValue.Str(after)), Assert.Single(f.Registry.Writes));
        var change = Assert.Single(f.Journal.GetAll());
        Assert.Equal(StateValue.Str(before), change.Before);
        Assert.Equal(change.Before, change.Previous);
        Assert.Equal(StateValue.Str(after), change.After);
        var undo = new RollbackService(f.Backends, f.Journal).RollbackSession(report.SessionId);
        Assert.Empty(undo.Errors);
        Assert.Equal(Target, Assert.Single(undo.Restored).Target);
        Assert.Equal(StateValue.Str(before), f.Registry.Read(Target));
    }

    [Fact]
    public void FailedVerificationIsNotReportedAsSuccess()
    {
        var f = new Fixture { FailRead = 3 };
        var result = Assert.Single(f.Apply().Results);
        Assert.Equal(FixOutcome.Unverified, result.Outcome);
        Assert.Equal(Target, Assert.Single(result.Unverified).Target);
        Assert.Single(f.Registry.Writes);
        Assert.Single(f.Journal.GetAll());
    }
}
