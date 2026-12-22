using Opti.Core.Fixes;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;

namespace Opti.Tests;

public sealed class AppGpuPreferenceDriftTests
{
    private const string Exe = @"D:\Games\Example\Game.exe";
    private static readonly string Target = Targets.Reg(GpuPreferenceDgpuFix.Key, Exe);
    private static readonly string Alias = Target.Replace("HKCU", "HKEY_CURRENT_USER").ToUpperInvariant();
    private static readonly StateValue Applied = StateValue.Str("GpuPreference=2;");

    [Theory]
    [InlineData(null, 1)]
    [InlineData("GpuPreference=0;", 1)]
    [InlineData("GpuPreference=1;AutoHDREnable=1;", 1)]
    [InlineData("AutoHDREnable=1;", 1)]
    [InlineData("GpuPreference=2;", 0)]
    [InlineData("GpuPreference=2;AutoHDREnable=1;", 0)]
    [InlineData("AutoHDREnable=0;gpupreference=2", 0)]
    public void ReviewOnlyTheSettingOptiOwns_NeverReplayTheString(string? text, int review)
    {
        var f = new Fixture();
        var row = f.Record(Target, previous: StateValue.Missing);
        var live = text is null ? StateValue.Missing : StateValue.Str(text);
        f.Registry.Seed(Target, live);
        var supplied = new DriftItem(row, live);
        Assert.Equal(0, f.Drift.Restore([supplied]));
        Assert.Empty(f.Reads);

        Assert.Empty(f.Drift.Check());
        Assert.Equal(review, f.Drift.AppGpuReviewCount);
        Assert.Equal(0, f.Drift.UnreadableCount);
        Assert.Equal(0, f.Drift.Restore([supplied]));
        Assert.Equal(Target, Assert.Single(f.Reads));
        Assert.Equal(live, f.Registry.Read(Target));
        f.Untouched(row);
    }

    [Theory]
    [InlineData("")]
    [InlineData("GpuPreference=3;")]
    [InlineData("GpuPreference=;")]
    [InlineData("GpuPreference=2;GpuPreference=1;")]
    [InlineData("GpuPreference=2;gpupreference=2;")]
    [InlineData("GpuPreference=1;opaque")]
    [InlineData("AutoHDREnable=1;;")]
    [InlineData("GpuPreference=1=2;")]
    public void AmbiguousPreferencesAreNotAssumedToBeMissing(string value)
    {
        var f = new Fixture();
        var row = f.Record(Alias);
        f.Registry.Seed(Alias, StateValue.Str(value));
        f.Unknown(row);
    }

    [Theory]
    [InlineData("read")]
    [InlineData("wrong-kind")]
    [InlineData("wrong-owner")]
    [InlineData("wrong-key")]
    [InlineData("incomplete-name")]
    [InlineData("no-prior")]
    [InlineData("previous-choice")]
    [InlineData("wrong-after")]
    public void OnlyConfirmedCatalogEvidenceCanShowAChange(string fault)
    {
        var f = new Fixture { Denied = fault == "read" };
        var target = fault switch
        {
            "wrong-key" => Targets.Reg(GpuPreferenceDgpuFix.Key + "Other", Exe),
            "incomplete-name" => Targets.Reg(GpuPreferenceDgpuFix.Key, "Game.exe"),
            _ => Target,
        };
        var row = f.Record(target,
            fix: fault == "wrong-owner" ? "other" : FixIds.GpuPrefDgpu,
            previous: fault == "previous-choice" ? StateValue.Str("GpuPreference=1;") : null,
            parent: fault == "no-prior" ? 17 : null,
            after: fault == "wrong-after" ? StateValue.Str("GpuPreference=1;") : Applied);
        f.Registry.Seed(target, fault == "wrong-kind" ? StateValue.DWord(1) : StateValue.Str("GpuPreference=0;"));
        f.Unknown(row);
        Assert.Equal(fault is "read" or "wrong-kind" ? 1 : 0, f.Reads.Count);
    }

    [Fact]
    public void LatestAcrossUserAliasesAndSeparateExecutablesAreCountedOncePerFile()
    {
        var f = new Fixture();
        f.Record(Target);
        var latest = f.Record(Alias);
        var other = Targets.Reg(GpuPreferenceDgpuFix.Key, @"D:\Games\Example\Other.exe");
        f.Record(other);
        f.Registry.Seed(Target, Applied);
        Assert.Empty(f.Drift.Check());
        Assert.Equal(new[] { Alias, other }, f.Reads);
        Assert.Equal(2, f.Drift.AppGpuReviewCount);
        Assert.Equal(0, f.Drift.UnreadableCount);
        f.Journal.MarkRolledBack(latest.Id, DateTimeOffset.UtcNow);
        f.Registry.Seed(other, StateValue.Str("GpuPreference=2;AutoHDREnable=1;"));
        Assert.Empty(f.Drift.Check());
        Assert.Equal(0, f.Drift.AppGpuReviewCount);
        Assert.Equal(0, f.Drift.UnreadableCount);
        Assert.Empty(f.Registry.Writes);
    }

    [Fact]
    public void GlobalSettingsAndUnrelatedExecutableNamesDoNotBelongToThisGuard()
    {
        var f = new Fixture();
        var global = Targets.Reg(GpuPreferenceDgpuFix.Key, WindowedOptimizationsFix.ValueName);
        var flags = StateValue.Str("SwapEffectUpgradeEnable=1;VRROptimizeEnable=1;");
        f.Record(global, fix: FixIds.WindowedOptimizations, after: flags);
        f.Registry.Seed(global, flags);
        var other = f.Record(Targets.Reg("other", Exe), fix: "other");
        Assert.Same(other, Assert.Single(f.Drift.Check()).Record);
        Assert.Equal(0, f.Drift.AppGpuReviewCount);
        Assert.Equal(0, f.Drift.UnreadableCount);
        Assert.Empty(f.Registry.Writes);
    }

    private sealed class Fixture : IStateBackend
    {
        public ChangeType Type => ChangeType.Registry;
        public InMemoryBackend Registry { get; } = new(ChangeType.Registry);
        public InMemoryChangeJournal Journal { get; } = new();
        public DriftService Drift { get; }
        public List<string> Reads { get; } = [];
        public bool Denied { get; init; }

        public Fixture() => Drift = new DriftService(new BackendRegistry([this]), Journal);

        public ChangeRecord Record(string target, string fix = FixIds.GpuPrefDgpu,
            StateValue? previous = null, long? parent = null, StateValue? after = null)
        {
            var row = new ChangeRecord
            {
                SessionId = "test", Type = Type, Target = target, FixId = fix, ParentId = parent,
                Before = StateValue.Missing, Previous = previous, After = after ?? Applied,
            };
            Journal.Append(row);
            return row;
        }

        public StateValue Read(string target)
        {
            Reads.Add(target);
            return Denied ? throw new UnauthorizedAccessException() : Registry.Read(target);
        }

        public void Write(string target, StateValue value) => Registry.Write(target, value);

        public void Unknown(ChangeRecord row)
        {
            Assert.Empty(Drift.Check());
            Assert.Equal(1, Drift.UnreadableCount);
            Assert.Equal(0, Drift.AppGpuReviewCount);
            Assert.Equal(0, Drift.Restore([new DriftItem(row, Registry.Read(row.Target))]));
            Untouched(row);
        }

        public void Untouched(ChangeRecord row)
        {
            Assert.Empty(Registry.Writes);
            Assert.Same(row, Assert.Single(Journal.GetAll()));
            Assert.False(row.RolledBack);
        }
    }
}
