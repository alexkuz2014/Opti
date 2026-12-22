using Opti.Core.Fixes;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;

namespace Opti.Tests;

public sealed class ObsLayerDriftTests
{
    private const string Exe = @"C:\Video\Studio\bin\64bit\obs64.exe";
    private static readonly string User = Targets.Reg(ObsNoAdminFix.LayersKeyHkcu, Exe);
    private static readonly string Machine = Targets.Reg(ObsNoAdminFix.LayersKeyHklm, Exe);
    private static readonly StateValue Admin = StateValue.Str("~ RUNASADMIN");
    private static readonly StateValue WithDpi = StateValue.Str("~ RUNASADMIN HIGHDPIAWARE");
    private static readonly StateValue Dpi = StateValue.Str("~ HIGHDPIAWARE");

    [Theory]
    [InlineData("~ WIN8RTM RUNASADMIN", 1)]
    [InlineData("RUNASADMIN RUNASADMIN", 1)]
    [InlineData("~ WIN8RTM HIGHDPIAWARE", 0)]
    [InlineData("~ NOTRUNASADMIN RUNASADMIN2", 0)]
    [InlineData(null, 0)]
    public void OnlyTheReturningTokenNeedsReview_NeverReplayAnOldValue(string? live, int expected)
    {
        var f = new Fixture();
        var row = f.Add(User, WithDpi, Dpi);
        var current = live is null ? StateValue.Missing : StateValue.Str(live);
        f.Registry.Seed(User, current);
        Assert.Empty(f.Drift.Check());
        Assert.Equal(expected, f.Drift.ObsCompatibilityReviewCount);
        Assert.Equal(0, f.Drift.UnreadableCount);
        Assert.Equal(0, f.Drift.Restore([new DriftItem(row, current)]));
        Assert.Empty(f.Registry.Writes);
        Assert.Equal(current, f.Registry.Read(User));
        Assert.Single(f.Journal.GetAll());
    }

    [Fact]
    public void OldDeletionCannotDeleteNewFlags_AndCurrentUserAndMachineAreSeparate()
    {
        var f = new Fixture();
        var user = f.Add(User, Admin, StateValue.Missing);
        f.Add(Machine, WithDpi, Dpi);
        var alias = Machine.Replace("HKLM", "HKEY_LOCAL_MACHINE").ToLowerInvariant();
        var latest = f.Add(alias, StateValue.Str("~   RUNASADMIN  HIGHDPIAWARE"), Dpi, legacy: true);
        f.Registry.Seed(User, WithDpi);
        f.Registry.Seed(alias, Admin);
        Assert.Empty(f.Drift.Check());
        Assert.Equal(2, f.Reads);
        Assert.Equal(2, f.Drift.ObsCompatibilityReviewCount);
        Assert.Equal(0, f.Drift.UnreadableCount);
        Assert.Equal(0, f.Drift.Restore([new DriftItem(user, WithDpi), new DriftItem(latest, Admin)]));
        Assert.Empty(f.Registry.Writes);
        f.Registry.Seed(User, Dpi);
        f.Registry.Seed(alias, StateValue.Missing);
        Assert.Empty(f.Drift.Check());
        Assert.Equal(0, f.Drift.ObsCompatibilityReviewCount);
        Assert.Equal(0, f.Drift.UnreadableCount);
    }

    [Theory]
    [InlineData("read")]
    [InlineData("kind")]
    [InlineData("case")]
    [InlineData("opaque")]
    [InlineData("invalid-path")]
    [InlineData("wrong-key")]
    [InlineData("wrong-owner")]
    [InlineData("no-prior-flag")]
    [InlineData("wrong-after")]
    public void UnsupportedOrUnprovenEvidenceCannotEnableARestore(string failure)
    {
        var f = new Fixture { Denied = failure == "read" };
        var target = failure switch
        {
            "invalid-path" => Targets.Reg(ObsNoAdminFix.LayersKeyHkcu, "obs64.exe"),
            "wrong-key" => Targets.Reg(ObsNoAdminFix.LayersKeyHkcu + "Other", Exe),
            _ => User,
        };
        var row = f.Add(target, failure == "no-prior-flag" ? Dpi : Admin,
            failure == "wrong-after" ? Dpi : StateValue.Missing,
            fix: failure == "wrong-owner" ? "different" : FixIds.ObsNoAdmin);
        var current = failure switch
        {
            "kind" => new StateValue(true, "ExpandString", "~ RUNASADMIN"),
            "case" => StateValue.Str("~ RunAsAdmin"),
            "opaque" => StateValue.Str("~ RUNASADMIN\tWIN8RTM"),
            _ => Admin,
        };
        f.Registry.Seed(target, current);
        Assert.Empty(f.Drift.Check());
        Assert.Equal(0, f.Drift.ObsCompatibilityReviewCount);
        Assert.Equal(1, f.Drift.UnreadableCount);
        Assert.Equal(0, f.Drift.Restore([new DriftItem(row, current)]));
        Assert.Empty(f.Registry.Writes);
        Assert.Single(f.Journal.GetAll());
    }

    [Fact]
    public void MixedBatchLeavesTheLayerAloneAndRestoresOnlyUnrelatedSettings()
    {
        var f = new Fixture();
        f.Add(User, Admin, StateValue.Missing);
        f.Registry.Seed(User, WithDpi);
        var unrelated = Targets.Reg(@"HKCU\Software\Example\Graphics", Exe);
        f.Add(unrelated, StateValue.Missing, StateValue.DWord(1), fix: "graphics");
        var offered = f.Drift.Check();
        Assert.Equal(1, f.Drift.ObsCompatibilityReviewCount);
        Assert.Equal(unrelated, Assert.Single(offered).Record.Target);
        Assert.Equal(1, f.Drift.Restore(offered));
        Assert.Equal(unrelated, Assert.Single(f.Registry.Writes).Target);
        Assert.Equal(WithDpi, f.Registry.Read(User));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void HistoryStillRestoresExactOriginalOrPreservesUserEdit(bool edited)
    {
        var f = new Fixture();
        var before = StateValue.Str("~   RUNASADMIN  HIGHDPIAWARE");
        var after = StateValue.Str("~    HIGHDPIAWARE");
        var row = f.Add(User, before, after);
        var current = edited ? StateValue.Str("~ WIN8RTM") : after;
        f.Registry.Seed(User, current);
        Assert.Empty(f.Drift.Check());
        Assert.Equal(0, f.Drift.UnreadableCount);
        var report = new RollbackService(f.Backends, f.Journal).RollbackRecords([row]);
        Assert.Empty(report.Errors);
        Assert.Equal(edited ? 1 : 0, report.SkippedChangedExternally.Count);
        Assert.Equal(edited ? 0 : 1, report.Restored.Count);
        Assert.Equal(edited ? current : before, f.Registry.Read(User));
        Assert.Equal(!edited, row.RolledBack);
    }

    private sealed class Fixture : IStateBackend
    {
        public ChangeType Type => ChangeType.Registry;
        public BackendRegistry Backends { get; }
        public InMemoryBackend Registry { get; } = new(ChangeType.Registry);
        public InMemoryChangeJournal Journal { get; } = new();
        public DriftService Drift { get; }
        public int Reads { get; private set; }
        public bool Denied { get; set; }

        public Fixture()
        {
            Backends = new BackendRegistry([this]);
            Drift = new DriftService(Backends, Journal);
        }

        public ChangeRecord Add(string key, StateValue before, StateValue after,
            bool legacy = false, string fix = FixIds.ObsNoAdmin)
        {
            var row = new ChangeRecord
            {
                Type = Type, Target = key, FixId = fix, SessionId = "test", Before = before,
                Previous = legacy ? null : before, After = after,
            };
            Journal.Append(row);
            return row;
        }

        public StateValue Read(string target)
        {
            Reads++;
            return Denied ? throw new UnauthorizedAccessException() : Registry.Read(target);
        }

        public void Write(string target, StateValue value) => Registry.Write(target, value);
    }
}
