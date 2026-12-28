using Microsoft.Data.Sqlite;
using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;
using Opti.Workflow;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class ApplyReadbackEvidenceTests
{
    private const string Display = "fixture-display";
    private static readonly StateValue Original = StateValue.Str("60");
    private static readonly StateValue Proposed = StateValue.Str("120");

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void OrdinaryApplyRequiresActualReadbackAndStartsWithUnknownIntent(bool ignoreWrite, bool failReadback)
    {
        using var fixture = new Fixture();
        var backend = new DisplayProbe { IgnoreWrite = ignoreWrite, FailReadback = failReadback };
        backend.BeforeWrite = () => Assert.Equal<ChangeReadbackEvidence?>(ChangeReadbackEvidence.Unknown,
            fixture.Journal.GetReadbackEvidence(Assert.Single(fixture.Journal.GetAll())));

        var (result, _) = fixture.Apply(backend, SetDisplay);
        var observed = !ignoreWrite && !failReadback;
        var fix = Assert.Single(result.Results);
        Assert.Equal(observed ? FixOutcome.Applied : FixOutcome.Unverified, fix.Outcome);
        Assert.Equal(observed ? 0 : 1, fix.Unverified.Count);
        Assert.Equal(2, backend.Reads);
        Assert.Equal(1, backend.Writes);
        Assert.Null(result.ReadbackEvidenceWarning);

        using var reopened = new SqliteChangeJournal(fixture.Database);
        var stored = Assert.Single(reopened.GetAll());
        Assert.Equal<ChangeReadbackEvidence?>(observed ? ChangeReadbackEvidence.Verified : ChangeReadbackEvidence.Unknown,
            reopened.GetReadbackEvidence(stored));
    }

    [Fact]
    public void OrdinaryFileApplyUsesTheExistingByteReadbackWithoutAnotherBackup()
    {
        using var fixture = new Fixture();
        var file = Path.Combine(fixture.Root, "fixture.cfg");
        var backups = Path.Combine(fixture.Root, "backups");
        File.WriteAllText(file, "theme=old\n");
        var backend = new FileBackend(backups);
        var (result, _) = fixture.Apply(backend,
            ctx => ctx.Set(ChangeType.File, file, new StateValue(true, "Text", "theme=new\n")));

        Assert.Equal(FixOutcome.Applied, Assert.Single(result.Results).Outcome);
        Assert.Equal("theme=new\n", File.ReadAllText(file));
        var stored = Assert.Single(fixture.Journal.GetAll());
        var backup = Assert.Single(Directory.GetFiles(backups));
        Assert.Equal(backup, stored.Previous?.Value);
        Assert.Equal("theme=old\n", File.ReadAllText(backup));
        Assert.Equal<ChangeReadbackEvidence?>(ChangeReadbackEvidence.Verified, fixture.Journal.GetReadbackEvidence(stored));
    }

    [Fact]
    public void StorageFailureStaysUnknownAndDoesNotCompensateOrReapplyTheSetting()
    {
        using var fixture = new Fixture();
        const string privateFault = "fixture-only evidence storage fault";
        fixture.ExecuteSql($"""
            CREATE TRIGGER fixture_fail_evidence BEFORE UPDATE OF readback_evidence ON changes
            BEGIN SELECT RAISE(FAIL, '{privateFault}'); END;
            """);
        var backend = new DisplayProbe();

        var (result, session) = fixture.Apply(backend, SetDisplay);

        var fix = Assert.Single(result.Results);
        Assert.Equal(FixOutcome.Applied, fix.Outcome);
        Assert.False(fix.CompensationIncomplete);
        Assert.Null(fix.Compensation);
        Assert.Empty(fix.Unverified);
        Assert.Null(fix.Error);
        Assert.Equal(1, result.UnrecordedReadbackCount);
        var warning = Assert.IsType<string>(result.ReadbackEvidenceWarning);
        Assert.Contains("неизвестен", warning);
        Assert.DoesNotContain(privateFault, warning);
        Assert.Empty(session.FailedFixes);
        Assert.Equal(fix.FixId, Assert.Single(session.AppliedFixIds));
        Assert.Contains(warning, fixture.Store.Load(session.Id)!.Notes);
        Assert.Contains(warning, Assert.Single(fixture.Journal.GetSessions()).Notes);

        // Once storage is available again, opening the journal is not permission to retry anything.
        fixture.ExecuteSql("DROP TRIGGER fixture_fail_evidence;");
        using var reopened = new SqliteChangeJournal(fixture.Database);
        var stored = Assert.Single(reopened.GetAll());
        Assert.False(stored.RolledBack);
        Assert.Equal<ChangeReadbackEvidence?>(ChangeReadbackEvidence.Unknown, reopened.GetReadbackEvidence(stored));
        Assert.Equal(Proposed, backend.Value);
        Assert.Equal(1, backend.Writes);
        Assert.Equal(2, backend.Reads);
    }

    [Fact]
    public void SupersededReadbackIsNotCreditedToTheCurrentLayer()
    {
        using var fixture = new Fixture();
        var later = StateValue.Str("144");
        var backend = new DisplayProbe();
        var (result, _) = fixture.Apply(backend, ctx =>
        {
            SetDisplay(ctx);
            ctx.Set(ChangeType.Display, Display, later);
        });

        var fix = Assert.Single(result.Results);
        Assert.Equal(FixOutcome.Applied, fix.Outcome);
        Assert.Empty(fix.Unverified);
        Assert.Null(fix.Compensation);
        Assert.Equal(1, result.UnrecordedReadbackCount);
        Assert.Collection(fixture.Journal.GetAll(),
            earlier =>
            {
                Assert.Equal(Proposed, earlier.After);
                Assert.Equal((long)ChangeReadbackEvidence.Unknown, fixture.StoredEvidence(earlier.Id));
            },
            current =>
            {
                Assert.Equal(later, current.After);
                Assert.Equal<ChangeReadbackEvidence?>(ChangeReadbackEvidence.Verified,
                    fixture.Journal.GetReadbackEvidence(current));
            });
        Assert.Equal(later, backend.Value);
        Assert.Equal(2, backend.Writes);
        Assert.Equal(4, backend.Reads);
    }

    [Fact]
    public void CanceledFixDoesNotPublishEvidenceBeforeCompensation()
    {
        using var fixture = new Fixture();
        var backend = new DisplayProbe();
        var (result, _) = fixture.Apply(backend, ctx =>
        {
            SetDisplay(ctx);
            throw new OperationCanceledException("fixture cancellation");
        });

        var fix = Assert.Single(result.Results);
        Assert.Equal(FixOutcome.Failed, fix.Outcome);
        Assert.Single(fix.Compensation!.Restored);
        var retired = Assert.Single(fixture.Journal.GetAll());
        Assert.True(retired.RolledBack);
        Assert.Equal((long)ChangeReadbackEvidence.Unknown, fixture.StoredEvidence(retired.Id));
        Assert.Null(result.ReadbackEvidenceWarning);
        Assert.Equal(Original, backend.Value);
        Assert.Equal(2, backend.Writes);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void AutomaticAndMaximumWorkflowDoNotOptIn(bool autoMode, bool maximum)
    {
        using var fixture = new Fixture();
        var (result, _) = fixture.Apply(new DisplayProbe(), SetDisplay, autoMode, maximum);

        Assert.Equal(FixOutcome.Applied, Assert.Single(result.Results).Outcome);
        var stored = Assert.Single(fixture.Journal.GetAll());
        Assert.Equal<ChangeReadbackEvidence?>(ChangeReadbackEvidence.Unknown, fixture.Journal.GetReadbackEvidence(stored));
        Assert.Null(result.ReadbackEvidenceWarning);
    }

    [Fact]
    public void UnoptedApplyServiceAndExplicitDryRunDoNotRecordReadbackEvidence()
    {
        using var fixture = new Fixture();
        var backend = new DisplayProbe();
        var registry = new BackendRegistry([backend]);
        var profile = new SystemProfile();
        var defaultReport = new ApplyService(registry, fixture.Journal, null)
            .Apply(profile, [new FixtureFix(SetDisplay)], UserGoal.Smoothness, sessionId: "default-fixture");
        Assert.Equal(FixOutcome.Applied, Assert.Single(defaultReport.Results).Outcome);

        // The overlay supplies a matching emulated readback, not a readback from the setting.
        var dryRun = new DryRunBackendRegistry(registry);
        var dryReport = new ApplyService(dryRun, fixture.Journal, null).Apply(profile,
            [new FixtureFix(ctx => ctx.Set(ChangeType.Display, Display, StateValue.Str("144")))],
            UserGoal.Smoothness, sessionId: "preview-fixture", recordReadbackEvidence: true);
        Assert.Equal(FixOutcome.Applied, Assert.Single(dryReport.Results).Outcome);
        Assert.Equal(1, backend.Writes);
        Assert.Equal(Proposed, backend.Value);
        Assert.All(fixture.Journal.GetAll(), row =>
            Assert.Equal((long)ChangeReadbackEvidence.Unknown, fixture.StoredEvidence(row.Id)));
    }

    private static void SetDisplay(ChangeContext ctx) => ctx.Set(ChangeType.Display, Display, Proposed);

    private sealed class FixtureFix(Action<ChangeContext> run) : FixBase
    {
        public override string Id => "fixture-display-refresh";
        public override string Title => Id;
        public override string Explanation => Id;
        public override FixCategory Category => FixCategory.Display;
        public override bool IsAlreadyApplied(SystemProfile p) => false;
        protected override void Execute(ChangeContext context) => run(context);
    }

    private sealed class DisplayProbe : IStateBackend
    {
        public ChangeType Type => ChangeType.Display;
        public StateValue Value { get; private set; } = Original;
        public int Reads { get; private set; }
        public int Writes { get; private set; }
        public bool IgnoreWrite { get; init; }
        public bool FailReadback { get; init; }
        public Action? BeforeWrite { get; set; }

        public StateValue Read(string target)
        {
            Reads++;
            if (Writes != 0 && FailReadback) throw new IOException("fixture readback unavailable");
            return Value;
        }

        public void Write(string target, StateValue value)
        {
            BeforeWrite?.Invoke();
            Writes++;
            if (!IgnoreWrite) Value = value;
        }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("opti-apply-readback-");
        public string Root => _root.FullName;
        public string Database => Path.Combine(Root, "journal.db");
        public SqliteChangeJournal Journal { get; }
        public SessionStore Store { get; }

        public Fixture()
        {
            Journal = new SqliteChangeJournal(Database);
            Store = new SessionStore(Path.Combine(Root, "sessions"));
        }

        public (ApplyReport Report, TuneSession Session) Apply(IStateBackend backend, Action<ChangeContext> run,
            bool autoMode = false, bool maximum = false)
        {
            var session = new TuneSession { Profile = new SystemProfile(), AutoMode = autoMode, Maximum = maximum };
            var workflow = new TuneWorkflow(new OptiSettings(), Store, new BackendRegistry([backend]), Journal);
            return (workflow.Apply(session, [new FixtureFix(run)]), session);
        }

        private SqliteConnection OpenFixtureDatabase()
        {
            var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
            connection.Open();
            return connection;
        }

        public void ExecuteSql(string text)
        {
            using var db = OpenFixtureDatabase();
            using var command = db.CreateCommand();
            command.CommandText = text;
            command.ExecuteNonQuery();
        }

        public long StoredEvidence(long id)
        {
            using var db = OpenFixtureDatabase();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT readback_evidence FROM changes WHERE id=$id";
            command.Parameters.AddWithValue("$id", id);
            return Assert.IsType<long>(command.ExecuteScalar());
        }

        public void Dispose()
        {
            Journal.Dispose();
            _root.Delete(recursive: true);
        }
    }
}
