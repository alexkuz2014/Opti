using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;

namespace Opti.Tests;

public sealed class GpuPreferenceSafetyTests
{
    private const string First = @"D:\Games\Example\Example.exe";
    private const string Second = @"D:\Games\Example\bin\Example64.exe";
    private const string Other = @"D:\Games\Other\Other.exe";
    private static string Target(string exe) => Targets.Reg(GpuPreferenceDgpuFix.Key, exe);

    private sealed class Fixture : IStateBackend
    {
        public readonly SystemProfile Profile = TestProfiles.Load("laptop-optimus");
        public readonly GpuPreferenceDgpuFix Fix = new();
        public readonly InMemoryBackend Registry = new(ChangeType.Registry);
        public readonly InMemoryChangeJournal Journal = new();
        public readonly BackendRegistry Backends;
        public Action<string>? AfterRead;
        public bool Verify = true;

        public Fixture()
        {
            Backends = new BackendRegistry([this]);
            Profile.Games = [new GameInfo { Name = "Example", InstallDir = @"D:\Games\Example", Executables = [First, Second] }];
        }

        public ChangeType Type => ChangeType.Registry;
        public StateValue Read(string target)
        {
            var value = Registry.Read(target);
            AfterRead?.Invoke(target);
            return value;
        }

        public void Write(string target, StateValue value) => Registry.Write(target, value);
        public bool IsCurrent(string target, StateValue value) => Verify && Registry.Read(target) == value;
        public ApplyReport Apply() => new ApplyService(Backends, Journal, null).Apply(Profile, [Fix], UserGoal.MaxFps);

        public void NoWrite(FixOutcome outcome)
        {
            var result = Assert.Single(Apply().Results);
            Assert.Empty(Registry.Writes);
            Assert.Empty(Journal.GetAll());
            Assert.Equal(outcome, result.Outcome);
        }
    }

    [Fact]
    public void NativeMissingReadCannotConfuseExistingOpaquePreferenceWithAbsence()
    {
        Assert.Throws<InvalidDataException>(() => WindowsRegistryBackend.ConfirmMissingGpuPreference(First, [First.ToUpperInvariant()]));
        Assert.Equal(StateValue.Missing, WindowsRegistryBackend.ConfirmMissingGpuPreference(First, [Second]));
        Assert.Throws<InvalidDataException>(() => WindowsRegistryBackend.ConfirmMissingGpuPreference(First, null));
    }

    [Theory]
    [InlineData(@"HKCU\Software\Microsoft\DirectX\UserGpuPreferences", @"D:\Games\Example.exe", false)]
    [InlineData(@"HKEY_CURRENT_USER\SOFTWARE\MICROSOFT\DIRECTX\USERGPUPREFERENCES", @"D:\Games\EXAMPLE.EXE", false)]
    [InlineData(@"HKCU\Software\Microsoft\DirectX\UserGpuPreferences", "DirectXUserGlobalSettings", true)]
    [InlineData(@"HKCU\Software\Microsoft\DirectX\UserGpuPreferences", "", true)]
    [InlineData(@"HKCU\Software\Microsoft\DirectX\UserGpuPreferencesOther", @"D:\Games\Example.exe", true)]
    [InlineData(@"HKLM\Software\Microsoft\DirectX\UserGpuPreferences", @"D:\Games\Example.exe", true)]
    public void OnlyExactPerGamePreferenceWriteDisallowsParentCreation(string key, string name, bool mayCreate) =>
        Assert.Equal(mayCreate, WindowsRegistryBackend.MayCreateValueParent(key, name));

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void ImportedCaseSensitivePreference_ProtectsWholeGameEvenIfNoLongerVisible(int choice)
    {
        var f = new Fixture();
        f.Profile.Games[0].ExeGpuPreferences = new() { [First.ToUpperInvariant()] = choice };
        f.NoWrite(FixOutcome.NothingToChange);
        Assert.Empty(GpuPreferenceDgpuFix.Unassigned(f.Profile));
        Assert.False(f.Fix.IsAlreadyApplied(f.Profile)); // второму .exe ничего не назначали
    }

    [Theory]
    [InlineData("GpuPreference=0;")]
    [InlineData("GpuPreference=1;")]
    [InlineData("GpuPreference=2;")]
    [InlineData("AutoHDREnable=1;")]
    public void ChoiceAddedAfterAnalysis_ProtectsAllSiblingsAndDoesNotBlockOtherGames(string live)
    {
        var f = new Fixture();
        f.Profile.Games.Add(new GameInfo { Name = "Other", InstallDir = @"D:\Games\Other", Executables = [Other] });
        f.Registry.Seed(Target(Second), StateValue.Str(live));
        var before = f.Registry.Snapshot().ToArray();

        var report = f.Apply();

        Assert.Equal(FixOutcome.Applied, Assert.Single(report.Results).Outcome);
        var change = Assert.Single(f.Journal.GetAll());
        Assert.Equal(Target(Other), change.Target);
        Assert.Equal(StateValue.Missing, change.Previous);
        Assert.Equal(StateValue.Str("GpuPreference=2;"), f.Registry.Read(Target(Other)));
        var rollback = new RollbackService(f.Backends, f.Journal).RollbackSession(report.SessionId);
        Assert.Empty(rollback.Errors);
        Assert.Single(rollback.Restored);
        Assert.All(f.Registry.Writes, w => Assert.Equal(Target(Other), w.Target));
        Assert.Equal(before, f.Registry.Snapshot().ToArray());
    }

    [Theory]
    [InlineData(First, "GpuPreference=1;AutoHDREnable=1;")]
    [InlineData(Second, "GpuPreference=0;")]
    [InlineData(Second, "GpuPreference=2;")]
    public void PreferenceAppearingAtJournalRead_IsNeverOverwrittenOrOwned(string exe, string live)
    {
        var f = new Fixture();
        f.AfterRead = t =>
        {
            if (t != Target(exe)) return;
            f.AfterRead = null;
            f.Registry.Seed(t, StateValue.Str(live));
        };

        var result = Assert.Single(f.Apply().Results);

        Assert.Equal(FixOutcome.Failed, result.Outcome);
        Assert.False(result.CompensationIncomplete);
        Assert.DoesNotContain(f.Registry.Writes, w => w.Target == Target(exe));
        Assert.Equal(StateValue.Str(live), f.Registry.Read(Target(exe)));
        Assert.All(f.Journal.GetAll(), r => Assert.True(r.RolledBack));
        if (exe == First) Assert.Empty(f.Registry.Writes);
        else
        {
            Assert.Equal(Target(First), Assert.Single(result.Compensation!.Restored).Target);
            Assert.Equal(StateValue.Missing, f.Registry.Read(Target(First)));
        }
    }

    [Theory]
    [InlineData("matching", true)]
    [InlineData("different", false)]
    [InlineData("configured", false)]
    [InlineData("multiple", false)]
    [InlineData("live-present", false)]
    public void SupplyingExactGpuOptionToOrdinaryApplyOnlyNarrowsCanonicalMissingTarget(string scenario, bool applied)
    {
        var f = new Fixture();
        f.Profile.Games[0].Executables = [First];
        f.Profile.Games[0].Launcher = GameLauncher.Steam;
        f.Profile.Power.OnAcPower = true;
        f.Profile.Device.FormFactorUnverified = false;
        f.Profile.Device.IsVirtualMachine = false;
        f.Profile.Os.Build = 22621;
        var path = scenario == "different" || scenario == "configured" ? Other : First;
        if (scenario is "configured" or "multiple")
        {
            var other = new GameInfo { Name = "Other synthetic", InstallDir = @"D:\Games\Other",
                Executables = [Other] };
            if (scenario == "configured")
            {
                other.ExeGpuPreferences.Add(Other, 1);
                f.Registry.Seed(Target(Other), StateValue.Str("GpuPreference=1;AutoHDREnable=1;"));
            }
            f.Profile.Games.Add(other);
        }
        if (scenario == "live-present")
            f.Registry.Seed(Target(First), StateValue.Str("GpuPreference=2;"));
        var before = f.Registry.Snapshot().ToArray();
        var options = new Dictionary<string, IReadOnlyDictionary<string,string>>
        {
            [FixIds.GpuPrefDgpu] = new Dictionary<string,string> { [GpuPreferenceDgpuFix.BrainExactTargetOption] = path }
        };
        var report = new ApplyService(f.Backends, f.Journal, null).Apply(f.Profile, [f.Fix], UserGoal.MaxFps, options);
        var row = Assert.Single(report.Results);
        if (applied)
        {
            Assert.Equal(FixOutcome.Applied, row.Outcome);
            Assert.Equal(Target(First), Assert.Single(f.Registry.Writes).Target);
            Assert.Equal(Target(First), Assert.Single(f.Journal.GetAll()).Target);
            var rolledBack = new RollbackService(f.Backends, f.Journal).RollbackSession(report.SessionId);
            Assert.Empty(rolledBack.Errors);
            Assert.Single(rolledBack.Restored);
        }
        else
        {
            Assert.Equal(FixOutcome.Failed, row.Outcome);
            Assert.Empty(f.Registry.Writes);
            Assert.Empty(f.Journal.GetAll());
        }
        Assert.Equal(before, f.Registry.Snapshot().ToArray());
    }

    [Fact]
    public void FirstAssignmentUnverified_StopsBeforeNextExecutable()
    {
        var f = new Fixture { Verify = false };
        var result = Assert.Single(f.Apply().Results);
        Assert.Equal(FixOutcome.Unverified, result.Outcome);
        Assert.Equal(Target(First), Assert.Single(result.Unverified).Target);
        Assert.Equal(Target(First), Assert.Single(f.Registry.Writes).Target);
        Assert.Single(f.Journal.GetAll());
    }

    [Fact]
    public void KnownPairWithTwoOutputs_AppliesOncePerFileAndReplaysAsNoOp()
    {
        var f = new Fixture();
        f.Profile.Displays.Add(new DisplayInfo { AdapterName = f.Profile.DiscreteGpu!.Name, IsInternal = false });
        f.Profile.Games[0].Executables.Add(First.ToUpperInvariant());
        Assert.True(f.Fix.IsApplicable(f.Profile));
        Assert.Equal(new[] { First, Second }, GpuPreferenceDgpuFix.Unassigned(f.Profile));

        var report = f.Apply();

        Assert.Equal(FixOutcome.Applied, Assert.Single(report.Results).Outcome);
        Assert.Equal(FixOutcome.NothingToChange, Assert.Single(f.Apply().Results).Outcome);
        Assert.Equal(new[] { Target(First), Target(Second) }, f.Registry.Writes.Select(w => w.Target));
        var rollback = new RollbackService(f.Backends, f.Journal).RollbackSession(report.SessionId);
        Assert.Empty(rollback.Errors);
        Assert.Equal(2, rollback.Restored.Count);
        Assert.Empty(f.Registry.Snapshot());
    }

    [Theory]
    [InlineData("basic")]
    [InlineData("unknown vendor")]
    [InlineData("conflicting output")]
    [InlineData("another gpu")]
    [InlineData("unknown output")]
    [InlineData("not hybrid")]
    [InlineData("unknown install")]
    [InlineData("old preference")]
    [InlineData("shared executable")]
    public void AmbiguousProfile_BlocksPlanningAndDirectReplay(string scenario)
    {
        var f = new Fixture();
        var p = f.Profile;
        switch (scenario)
        {
            case "basic": p.IntegratedGpu!.UsingBasicDriver = true; break;
            case "unknown vendor": p.DiscreteGpu!.Vendor = GpuVendor.Other; break;
            case "conflicting output": p.Hybrid.InternalDisplayOnIntegrated = false; break;
            case "another gpu": p.Gpus.Add(new GpuInfo { Name = "Dock GPU" }); break;
            case "unknown output": p.Displays[0].AdapterName = null; break;
            case "not hybrid": p.Hybrid.IsHybrid = false; break;
            case "unknown install": p.Games[0].InstallDir = null; break;
            case "old preference": p.Games[0].ExeGpuPreferences[@"D:\Old\Example.exe"] = 1; break;
            case "shared executable": p.Games.Add(new GameInfo
                { Name = "Duplicate", InstallDir = p.Games[0].InstallDir, Executables = [First.ToUpperInvariant()] }); break;
        }
        f.NoWrite(FixOutcome.Failed);
        Assert.False(f.Fix.IsApplicable(p));
        Assert.False(f.Fix.IsAlreadyApplied(p));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Example.exe")]
    [InlineData(@"D:\Games\Example2\Other.exe")]
    [InlineData(@"D:\Games\Example\..\Other.exe")]
    [InlineData(@"D:\Games\Example\app.txt")]
    [InlineData(@"D:\Games\Example\app|helper.exe")]
    public void InvalidSecondTarget_BlocksBeforeFirstWrite(string path)
    {
        var f = new Fixture();
        f.Profile.Games[0].Executables[1] = path;
        f.NoWrite(FixOutcome.Failed);
        Assert.False(f.Fix.IsApplicable(f.Profile));
    }
}
