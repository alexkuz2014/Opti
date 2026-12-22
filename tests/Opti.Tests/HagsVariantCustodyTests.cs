using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;
using Opti.Measure.Stats;
using Opti.Workflow;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class HagsVariantCustodyTests
{
    private sealed class Registry : IStateBackend
    {
        public ChangeType Type => ChangeType.Registry;
        public readonly InMemoryBackend Data = new(ChangeType.Registry);
        public int Reads;
        public bool Unreadable;
        public StateValue? Later;
        public StateValue Read(string target)
        {
            Reads++;
            if (Unreadable) throw new IOException();
            var current = Data.Read(target);
            if (Later is { } next)
            {
                Data.Seed(target, next);
                Later = null;
            }
            return current;
        }
        public void Write(string target, StateValue value) => Data.Write(target, value);
    }

    private static readonly string Target = Targets.Reg(HagsAbFix.Key, "HwSchMode");
    private static readonly StateValue Off = StateValue.DWord(1), On = StateValue.DWord(2);
    private readonly Registry _registry = new();
    private readonly BackendRegistry _backends;
    private readonly InMemoryChangeJournal _journal = new();
    private readonly HagsAbFix _fix = new();
    private readonly SystemProfile _profile = TestProfiles.Load("desktop-rtx");

    public HagsVariantCustodyTests()
    {
        _backends = new BackendRegistry([_registry]);
        _registry.Data.Seed(Target, Off);
    }

    private IReadOnlyList<ChangeRecord> Apply(Dictionary<string, string>? options = null) =>
        _fix.Apply(new ChangeContext(_backends, _journal, "test", _fix.Id, _profile, options));

    private void NoChanges()
    {
        Assert.Empty(_registry.Data.Writes);
        Assert.Empty(_journal.GetAll());
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(false, true)]
    [InlineData(true, null)]
    public void UnknownAOrUnsupportedGpuCannotAuthorizeDefaultOrExplicitB(bool? supported, bool? enabled)
    {
        _profile.Graphics.HagsSupported = supported;
        _profile.Graphics.HagsEnabled = enabled;
        Assert.False(_fix.IsApplicable(_profile));
        Assert.Throws<ChangeAbortedException>(() => Apply());
        Assert.Throws<ChangeAbortedException>(() => Apply(new() { ["variant"] = "on" }));
        Assert.Equal(0, _registry.Reads);
        NoChanges();
    }

    [Theory]
    [InlineData("variant", "auto")]
    [InlineData("variant", "")]
    [InlineData("variant", "off ")]
    [InlineData("Variant", "on")]
    [InlineData("mode", "off")]
    public void NonCanonicalOptionCannotSilentlyBecomeOffOrDefault(string key, string choice)
    {
        Assert.Throws<ChangeAbortedException>(() => Apply(new() { [key] = choice }));
        Assert.Equal(0, _registry.Reads);
        NoChanges();
    }

    [Theory]
    [InlineData("Variant")]
    [InlineData("mode")]
    public void AmbiguousOrAdditionalOptionsCannotSupplyAuthorization(string extra)
    {
        Assert.Throws<ChangeAbortedException>(() => Apply(new() { ["variant"] = "on", [extra] = "off" }));
        Assert.Equal(0, _registry.Reads);
        NoChanges();
    }

    [Theory]
    [InlineData("text")]
    [InlineData("system-default")]
    [InlineData("unknown")]
    [InlineData("read-error")]
    public void ExplicitAndImplicitBLeaveUnverifiedCurrentValuesAlone(string sample)
    {
        var before = sample switch
        {
            "text" => StateValue.Str("1"), "system-default" => StateValue.DWord(0),
            "unknown" => StateValue.DWord(3), _ => Off,
        };
        _registry.Data.Seed(Target, before);
        _registry.Unreadable = sample == "read-error";
        Assert.Throws<ChangeAbortedException>(() => Apply());
        Assert.Throws<ChangeAbortedException>(() => Apply(new() { ["variant"] = "on" }));
        Assert.Equal(before, _registry.Data.Read(Target));
        NoChanges();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MatchingAChangesOnlyViaItsOriginalTypedBaselineAndRollsBack(bool enabled)
    {
        _profile.Graphics.HagsEnabled = enabled;
        var before = enabled ? On : Off;
        var after = enabled ? Off : On;
        _registry.Data.Seed(Target, before);
        Assert.True(_fix.IsApplicable(_profile));
        Assert.True(_fix.RequiresAbTest);
        Assert.True(_fix.RequiresReboot);
        Assert.Equal(RiskLevel.Moderate, _fix.Risk);

        var record = Assert.Single(Apply());
        Assert.Equal((Target, before, before, after), (record.Target, record.Before, record.Previous, record.After));
        Assert.Empty(Apply());
        Assert.Single(_registry.Data.Writes);
        Assert.Single(new RollbackService(_backends, _journal).RollbackSession("test").Restored);
        Assert.Equal(before, _registry.Data.Read(Target));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("on")]
    public void FinalJournalReadRejectsAnInterveningSettingWithoutTakingOwnership(string? variant)
    {
        _registry.Later = StateValue.Missing;
        Assert.Throws<ChangeAbortedException>(() => Apply(variant is null ? null : new() { ["variant"] = variant }));
        Assert.Equal(StateValue.Missing, _registry.Data.Read(Target));
        NoChanges();
    }

    [Fact]
    public void ExplicitAbsenceCannotBeRebasedOnALaterValue()
    {
        _registry.Data.Seed(Target, StateValue.Missing);
        _registry.Later = Off;
        Assert.Throws<ChangeAbortedException>(() => Apply(new() { ["variant"] = "on" }));
        Assert.Equal(Off, _registry.Data.Read(Target));
        NoChanges();
    }

    [Fact]
    public void UndoDoesNotOverwriteANewerPersonalChoice()
    {
        Assert.Single(Apply());
        _registry.Data.Seed(Target, StateValue.Missing);
        var report = new RollbackService(_backends, _journal).RollbackSession("test");
        Assert.Empty(report.Restored);
        Assert.Single(report.SkippedChangedExternally);
        Assert.Equal(StateValue.Missing, _registry.Data.Read(Target));
        Assert.Single(_registry.Data.Writes);
    }

    [Fact]
    public void ExplicitChoicesMayOwnAnAbsentSettingAndUndoTheWholeChain()
    {
        _registry.Data.Seed(Target, StateValue.Missing);
        var first = Assert.Single(Apply(new() { ["variant"] = "ON" }));
        var second = Assert.Single(Apply(new() { ["variant"] = "Off" }));
        Assert.Equal(StateValue.Missing, first.Before);
        Assert.Equal(StateValue.Missing, first.Previous);
        Assert.Equal(On, first.After);
        Assert.Equal(StateValue.Missing, second.Before);
        Assert.Equal(first.Id, second.ParentId);
        Assert.Equal(On, second.Previous);
        Assert.Equal(Off, second.After);

        var report = new RollbackService(_backends, _journal).RollbackSession("test");
        Assert.Empty(report.Errors);
        Assert.Equal(StateValue.Missing, _registry.Data.Read(Target));
        Assert.All(_journal.GetAll(), row => Assert.True(row.RolledBack));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("off")]
    [InlineData("on")]
    public void ReopenedAbUsesOnlyAnExplicitDifferentChoiceOverAbsence(string? variant)
    {
        var dir = Directory.CreateTempSubdirectory("opti-hags-choice-");
        try
        {
            _registry.Data.Seed(Target, StateValue.Missing);
            var workflow = new TuneWorkflow(new OptiSettings(), new SessionStore(dir.FullName), _backends, _journal);
            var session = new TuneSession { Goal = UserGoal.LowLatency, Profile = _profile };
            workflow.StartAb(session, _fix.Id, variant);
            workflow.RecordAbA(session, Enumerable.Range(1, 2).Select(i => new MeasurementRun
            {
                Label = $"A{i}", Source = "Opti.Bench",
                Conditions = new RunConditions { ProcessName = "Opti.Bench", OnAcPower = true },
                FrameTimesMs = Enumerable.Repeat(10d, 1000).ToList(),
            }));
            var reopened = workflow.Store.Load(session.Id)!;
            if (variant == "on")
            {
                var report = workflow.ApplyAbB(reopened);
                Assert.True(report.RebootRequired);
                var record = Assert.Single(_journal.GetAll());
                Assert.Equal(TuneWorkflow.AbSessionId(reopened, workflow.CurrentAb(reopened)), record.SessionId);
                Assert.Equal(StateValue.Missing, record.Before);
                Assert.Equal(On, _registry.Data.Read(Target));
                Assert.Single(new RollbackService(_backends, _journal).RollbackSession(record.SessionId).Restored);
                Assert.Equal(StateValue.Missing, _registry.Data.Read(Target));
                return;
            }
            Assert.Throws<InvalidOperationException>(() => workflow.ApplyAbB(reopened));
            var ab = Assert.Single(workflow.Store.Load(session.Id)!.AbTests);
            Assert.Equal(AbPhase.Decided, ab.Phase);
            Assert.Equal(Verdict.Insufficient, ab.Verdict);
            Assert.False(ab.KeptB);
            Assert.Contains(variant is null ? "Ошибка применения" : "уже установлен", ab.Summary);
            NoChanges();
        }
        finally { dir.Delete(true); }
    }
}
