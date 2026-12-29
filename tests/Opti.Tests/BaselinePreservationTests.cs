using Opti.Analysis;
using Opti.Core.Findings;
using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Registry;
using Opti.Core.Strategy;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;

namespace Opti.Tests;

public sealed class BaselinePreservationTests
{
    private const string Cache = "LARGE_SYSTEM_CACHE", Priority = "WIN32_PRIORITY_SEPARATION",
        Update = "WU_DISABLED_POLICY", Drivers = "WU_DRIVERS_EXCLUDED", Service = "WUAUSERV_DISABLED";
    private static string Target(string id)
    {
        var r = RegistryAuditCatalog.Find(id)!;
        return Targets.Reg(r.Key, r.ValueName);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DeliberateRegistryAndPagefileBaselineNeverSelectedByDefaultOrAutomatic(bool trulyDisabled)
    {
        var p = TestProfiles.Load("desktop-rtx");
        p.Memory.PageFileDisabled = trulyDisabled;
        p.RegistryAudit[Cache] = "1";
        p.RegistryAudit[Priority] = "26";
        p.RegistryAudit[Update] = "1";
        p.RegistryAudit[Drivers] = "1";
        p.RegistryAudit[Service] = "4";
        var findings = SystemAnalyzer.FromProfile(p).Findings;
        Assert.Equal(Severity.Advice, Assert.Single(findings, f => f.Id == "REGISTRY_TWEAKS").Severity);
        Assert.Equal(Severity.Important, Assert.Single(findings, f => f.Id == "REGISTRY_SECURITY").Severity);
        var fixIds = new HashSet<string> { FixIds.RegistryPerfDefaults, FixIds.RegistrySecurityDefaults };
        if (trulyDisabled) fixIds.Add(FixIds.PageFileAuto);
        foreach (var goal in Enum.GetValues<UserGoal>())
        {
            var plan = new StrategyEngine(FixCatalog.All()).Build(p, findings, goal);
            foreach (var id in fixIds)
            {
                var item = Assert.Single(plan.Fixes, f => f.Fix.Id == id);
                Assert.False(item.Selected);
                Assert.False(AutoFixPolicy.IsCandidate(item));
                // A stale saved selection cannot override the manual-only boundary.
                item.Selected = true;
                Assert.False(AutoFixPolicy.IsCandidate(item));
                Assert.False(AutoFixPolicy.IsUnattended(item));
            }
            if (!trulyDisabled) Assert.DoesNotContain(plan.Fixes, f => f.Fix.Id == FixIds.PageFileAuto);
            var mpo = plan.Fixes.SingleOrDefault(f => f.Fix.Id == FixIds.MpoReset);
            if (mpo is not null) { Assert.False(mpo.Selected); Assert.False(AutoFixPolicy.IsUnattended(mpo)); }
        }
        // Merely discovering a non-default configuration is not a recorded Opti change.
        var reg = ProfileSeeder.CreateEmulation(p, out var map);
        var journal = new InMemoryChangeJournal();
        var registry = map[ChangeType.Registry];
        var before = registry.Snapshot();
        Assert.Empty(new RollbackService(reg, journal).RollbackAll().Restored);
        Assert.Empty(registry.Writes);
        Assert.Equal(before.OrderBy(kv => kv.Key), registry.Snapshot().OrderBy(kv => kv.Key));
    }

    private sealed class Fixture
    {
        internal readonly SystemProfile Profile = new() { RegistryAudit = { [Cache] = "1", [Priority] = "26", [Update] = "1", [Drivers] = "1", [Service] = "4" } };
        internal readonly InMemoryBackend Registry = new(ChangeType.Registry);
        internal readonly InMemoryChangeJournal Journal = new();
        internal readonly BackendRegistry Backends;
        internal Fixture()
        {
            foreach (var (id, value) in Profile.RegistryAudit) Registry.Seed(Target(id), StateValue.DWord(uint.Parse(value!)));
            Backends = new([Registry]);
        }
        internal ApplyReport Apply(bool security, string? rules, bool unknownKey = false)
        {
            IFix fix = security ? new RegistrySecurityDefaultsFix() : new RegistryPerfDefaultsFix();
            var selected = new Dictionary<string, string>();
            if (rules is not null) selected.Add("Rules", rules);
            if (unknownKey) selected.Add("unknown", Cache);
            return new ApplyService(Backends, Journal, null).Apply(Profile, [fix], UserGoal.MaxFps,
                new Dictionary<string, IReadOnlyDictionary<string, string>> { [fix.Id] = selected });
        }
        internal void AssertNoWrites(ApplyReport result)
        {
            Assert.Equal(FixOutcome.Failed, Assert.Single(result.Results).Outcome);
            Assert.Empty(Journal.GetAll()); Assert.Empty(Registry.Writes); Assert.False(result.RebootRequired);
        }
    }

    [Theory]
    [InlineData(false, null, false)] [InlineData(true, null, false)]
    [InlineData(false, "", false)] [InlineData(true, "", false)]
    [InlineData(false, Cache + ",", false)] [InlineData(true, Update + ",", false)]
    [InlineData(false, Cache + "," + Cache, false)] [InlineData(true, Update + "," + Update, false)]
    [InlineData(false, Update, false)] [InlineData(true, Cache, false)]
    [InlineData(false, Cache, true)] [InlineData(true, Update, true)]
    public void MissingMalformedOrCrossGroupSelectionNeverRestoresImplicitDefaults(bool security, string? rules, bool unknown)
    {
        var f = new Fixture(); f.AssertNoWrites(f.Apply(security, rules, unknown));
    }

    [Fact]
    public void SpecificExplicitPolicyActionPreservesOtherUserChoicesAndRollsBackOnlyOptiChange()
    {
        var f = new Fixture(); var report = f.Apply(true, Update);
        var row = Assert.Single(f.Journal.GetAll());
        Assert.Equal(FixOutcome.Applied, Assert.Single(report.Results).Outcome);
        Assert.Equal(Target(Update), row.Target); Assert.Equal(StateValue.DWord(1), row.Before); Assert.Equal(StateValue.Missing, row.After);
        Assert.False(f.Registry.Read(Target(Update)).Exists);
        Assert.Equal(StateValue.DWord(1), f.Registry.Read(Target(Drivers)));
        Assert.Equal(StateValue.DWord(4), f.Registry.Read(Target(Service)));
        Assert.Equal(StateValue.DWord(26), f.Registry.Read(Target(Priority)));
        // The user subsequently chooses another value; rollback cannot overwrite it.
        f.Registry.Seed(Target(Update), StateValue.DWord(0));
        var undo = new RollbackService(f.Backends, f.Journal).RollbackSession(report.SessionId);
        Assert.Empty(undo.Restored); Assert.Single(undo.SkippedChangedExternally);
        Assert.Equal(StateValue.DWord(0), f.Registry.Read(Target(Update))); Assert.Single(f.Registry.Writes);
    }

    [Theory]
    [InlineData(false, Priority, "4", "DWord")]
    [InlineData(false, Priority, "26", "String")]
    [InlineData(false, Priority, "26", "QWord")]
    [InlineData(true, Service, "2", "DWord")]
    [InlineData(true, Service, "4", "String")]
    [InlineData(true, Update, "0", "DWord")]
    public void EverySelectedRulePreflightRefusesDriftOrUnknownTypeBeforeFirstWrite(bool security, string driftId, string value, string kind)
    {
        var f = new Fixture(); var changed = new StateValue(true, kind, value);
        f.Registry.Seed(Target(driftId), changed);
        string rules = security ? Update + "," + Service : Cache + "," + Priority;
        f.AssertNoWrites(f.Apply(security, rules));
        Assert.Equal(changed, f.Registry.Read(Target(driftId)));
    }

    [Fact]
    public void PolicyAlreadyChangedToProposedValueIsNeutralAndNeverOwned()
    {
        var f = new Fixture(); f.Registry.Seed(Target(Update), StateValue.Missing);
        var result = f.Apply(true, Update);
        Assert.Equal(FixOutcome.NothingToChange, Assert.Single(result.Results).Outcome);
        Assert.Empty(f.Registry.Writes); Assert.Empty(f.Journal.GetAll());
    }

    [Fact]
    public void FreshReviewDoesNotAllowAbsentOrNoncanonicalOptions()
    {
        var f = new Fixture(); var fix = new RegistryPerfDefaultsFix();
        Assert.Throws<ChangeAbortedException>(() => fix.ReviewSelection(f.Profile, null));
        Assert.Equal(Priority, Assert.Single(fix.ReviewSelection(f.Profile,
            new Dictionary<string, string> { ["RuLeS"] = Priority.ToLowerInvariant() })).Id);
        f.Profile.RegistryAudit[Priority] = "026";
        Assert.Throws<ChangeAbortedException>(() => fix.ReviewSelection(f.Profile,
            new Dictionary<string, string> { ["rules"] = Priority }));
    }

    [Theory]
    [InlineData("performance", false, false)]
    [InlineData("security", true, false)]
    [InlineData("pagefile", true, false)]
    [InlineData("performance", true, true)]
    [InlineData("security", false, true)]
    [InlineData("pagefile", false, true)]
    public void LegacyBaselineDriftIsReviewOnlyEvenIfCallerSuppliesRestoreItem(string kind, bool alias, bool wrongOwner)
    {
        var target = kind switch { "performance" => Target(Cache), "security" => Target(Update),
            _ => Targets.Reg(PageFileAutoFix.Key, "PagingFiles") };
        if (alias) target = target.Replace(@"HKLM\", @"HKEY_LOCAL_MACHINE\", StringComparison.OrdinalIgnoreCase).ToLowerInvariant();
        var fix = wrongOwner ? "legacy" : kind switch { "performance" => FixIds.RegistryPerfDefaults,
            "security" => FixIds.RegistrySecurityDefaults, _ => FixIds.PageFileAuto };
        var before = kind == "pagefile" ? new StateValue(true, "MultiString", "") : StateValue.DWord(1);
        var after = kind switch { "performance" => StateValue.DWord(0), "security" => StateValue.Missing,
            _ => new StateValue(true, "MultiString", @"?:\pagefile.sys") };
        var current = kind == "pagefile" ? new StateValue(true, "MultiString", @"D:\pagefile.sys 1000 8000") : StateValue.DWord(1);
        var journal = new InMemoryChangeJournal();
        var row = new ChangeRecord { FixId = fix, Type = ChangeType.Registry, Target = target, SessionId = "legacy", Before = before,
            Previous = before, After = after };
        journal.Append(row);
        var registry = new InMemoryBackend(ChangeType.Registry);
        registry.Seed(target, current);
        var drift = new DriftService(new BackendRegistry([registry]), journal);
        Assert.Empty(drift.Check());
        Assert.Equal(wrongOwner ? 0 : 1, drift.BaselineReviewCount);
        Assert.Equal(wrongOwner ? 1 : 0, drift.UnreadableCount);
        Assert.Equal(0, drift.Restore([new DriftItem(row, current)]));
        Assert.Empty(registry.Writes); Assert.Single(journal.GetAll()); Assert.Equal(current, registry.Read(target));
        registry.Seed(target, after);
        Assert.Empty(drift.Check()); Assert.Equal(0, drift.BaselineReviewCount);
    }

    [Theory]
    [InlineData(FixIds.RegistryPerfDefaults)] [InlineData(FixIds.RegistrySecurityDefaults)] [InlineData(FixIds.PageFileAuto)]
    public void UnknownLegacyTargetWithSensitiveOwnerCannotBeRestored(string fix)
    {
        var journal = new InMemoryChangeJournal();
        var row = new ChangeRecord { FixId = fix, Target = "unknown", Type = ChangeType.Registry,
            SessionId = "legacy", Before = StateValue.DWord(1), After = StateValue.DWord(0) };
        journal.Append(row);
        var registry = new InMemoryBackend(ChangeType.Registry);
        var drift = new DriftService(new BackendRegistry([registry]), journal);
        Assert.Empty(drift.Check()); Assert.Equal(1, drift.UnreadableCount);
        Assert.Equal(0, drift.Restore([new DriftItem(row, StateValue.DWord(1))]));
        Assert.Empty(registry.Writes); Assert.Single(journal.GetAll());
    }

}
