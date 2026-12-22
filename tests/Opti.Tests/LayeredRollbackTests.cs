using System.Text;
using Microsoft.Data.Sqlite;
using Opti.Core.Fixes;
using Opti.Core.Json;
using Opti.Core.Profile;
using Opti.Fixes.Backends;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;

namespace Opti.Tests;

public class LayeredRollbackTests
{
    private const ChangeType Type = ChangeType.Registry;
    private const string Target = @"HKCU\Software\Test|Value";
    private static readonly StateValue Zero = StateValue.DWord(0);
    private static readonly StateValue One = StateValue.DWord(1);
    private static readonly StateValue Two = StateValue.DWord(2);

    private static ChangeRecord Set(IBackendRegistry backends, IChangeJournal journal, string fix,
        StateValue value, string? session = null, string target = Target) =>
        new ChangeContext(backends, journal, session ?? fix, fix, new SystemProfile()).Set(Type, target, value)!;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EitherOrder_AcrossSqliteRestarts_PreservesActualPreviousAndBaseline(bool olderFirst)
    {
        using var temp = new TempDir();
        var db = Path.Combine(temp.Path, "journal.db");
        var reg = InMemoryBackend.CreateRegistry(out var map);
        var backend = map[Type];
        backend.Seed(Target, Zero);
        ChangeRecord b;
        using (var journal = new SqliteChangeJournal(db))
        {
            Set(reg, journal, "A", One);
            b = Set(reg, journal, "B", Two, target: Target.ToUpperInvariant());
        }
        backend.Writes.Clear();
        using (var journal = new SqliteChangeJournal(db))
        {
            var layers = journal.GetAll();
            Assert.Equal(Zero, layers[0].Previous);
            Assert.Equal(One, layers[1].Previous);
            Assert.Equal(layers[0].Id, layers[1].ParentId);
            Assert.All(layers, r => Assert.Equal(Zero, r.Before));
            var report = new RollbackService(reg, journal).RollbackFix(olderFirst ? "A" : "B");
            Assert.Empty(report.Errors);
            if (olderFirst)
            {
                Assert.Single(report.SkippedSupersededBy);
                Assert.Empty(backend.Writes);
                Assert.Equal(Two, backend.Read(Target));
            }
            else
            {
                Assert.Equal(One, report.RestoredValues[b.Id]);
                Assert.Equal(One, backend.Read(Target));
            }
        }
        using (var journal = new SqliteChangeJournal(db))
        {
            var rollback = new RollbackService(reg, journal);
            var report = rollback.RollbackSession(olderFirst ? "B" : "A");
            Assert.Equal(Zero, report.RestoredValues[Assert.Single(report.Restored).Id]);
            Assert.Equal(Zero, backend.Read(Target));
            Assert.All(journal.GetAll(), r => Assert.True(r.RolledBack));
            Assert.Empty(rollback.RollbackRecords([b]).Restored); // устаревшая запись не воскресает
        }
    }

    [Fact]
    public void NoncontiguousSelection_RevealsTheRemainingLayer_ThenSkipsRemovedParent()
    {
        var reg = InMemoryBackend.CreateRegistry(out var map);
        var journal = new InMemoryChangeJournal();
        var rollback = new RollbackService(reg, journal);
        Set(reg, journal, "A", One, "s1"); // изначально ключа нет
        Set(reg, journal, "B", Two, "s2");
        Set(reg, journal, "A", StateValue.DWord(3), "s3");
        map[Type].Writes.Clear();

        Assert.Single(rollback.RollbackFix("A").Restored);
        Assert.Equal(Two, Assert.Single(map[Type].Writes).Value);
        Assert.Single(rollback.RollbackAll().Restored);
        Assert.Equal(StateValue.Missing, map[Type].Read(Target));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(7)]
    public void ExternalEdit_EvenIfEqualToAnOlderLayer_NeverFallsThroughToAnotherWrite(int external)
    {
        var reg = InMemoryBackend.CreateRegistry(out var map);
        var journal = new InMemoryChangeJournal();
        var rollback = new RollbackService(reg, journal);
        map[Type].Seed(Target, Zero);
        Set(reg, journal, "A", One);
        Set(reg, journal, "B", Two);
        map[Type].Writes.Clear();
        map[Type].Seed(Target, StateValue.DWord((uint)external));

        var report = rollback.RollbackAll();
        Assert.Equal(2, report.SkippedChangedExternally.Count);
        Assert.Empty(map[Type].Writes);
        Assert.All(journal.GetAll(), r => Assert.False(r.RolledBack));
        map[Type].Seed(Target, Two);
        Assert.Single(rollback.RollbackAll().Restored);
        Assert.Equal(Zero, Assert.Single(map[Type].Writes).Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ManualEditBetweenWrites_IsNotMistakenForAnOlderFix(bool removeOlderFirst)
    {
        var reg = InMemoryBackend.CreateRegistry(out var map);
        var journal = new InMemoryChangeJournal();
        var rollback = new RollbackService(reg, journal);
        map[Type].Seed(Target, Zero);
        Set(reg, journal, "A", One);
        var manual = StateValue.DWord(7);
        map[Type].Seed(Target, manual);
        var b = Set(reg, journal, "B", Two);
        Assert.Equal(manual, b.Previous);
        Assert.Null(b.ParentId);
        if (removeOlderFirst) Assert.Single(rollback.RollbackFix("A").SkippedSupersededBy);
        Assert.Single(rollback.RollbackFix("B").Restored);
        if (!removeOlderFirst) Assert.Single(rollback.RollbackFix("A").SkippedChangedExternally);
        Assert.Equal(manual, map[Type].Read(Target));
    }

    [Theory]
    [InlineData("read")]
    [InlineData("write")]
    [InlineData("ignore")]
    public void Failure_DoesNotMarkLayersOrTryOlderWrites_AndCanBeRetried(string failure)
    {
        var backend = new FallibleBackend();
        var reg = new BackendRegistry([backend]);
        var journal = new InMemoryChangeJournal();
        Set(reg, journal, "A", One);
        Set(reg, journal, "B", Two);
        var rollback = new RollbackService(reg, journal);
        backend.Failure = failure;
        backend.Attempts = 0;
        var report = rollback.RollbackAll();
        Assert.Single(report.Errors);
        Assert.Empty(report.Restored);
        Assert.Equal(failure == "read" ? 0 : 1, backend.Attempts);
        Assert.All(journal.GetAll(), r => Assert.False(r.RolledBack));
        backend.Failure = null;
        Assert.Single(rollback.RollbackAll().Restored);
        Assert.Equal(Zero, backend.Read(Target));
    }

    [Fact]
    public void LegacyMigration_DoesNotInventPrevious_OrGuessAnAmbiguousSelectiveRestore()
    {
        using var temp = new TempDir();
        var db = Path.Combine(temp.Path, "journal.db");
        using (var old = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Pooling = false }.ToString()))
        {
            old.Open();
            using var cmd = old.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE changes(id INTEGER PRIMARY KEY AUTOINCREMENT, fix_id TEXT, type TEXT, target TEXT COLLATE NOCASE,
                  before_json TEXT, after_json TEXT, ts TEXT, session_id TEXT, rolled_back INTEGER DEFAULT 0, rolled_back_at TEXT);
                INSERT INTO changes(fix_id,type,target,before_json,after_json,ts,session_id)
                VALUES('A','Registry',$target,$zero,$one,$ts,'s1'),('B','Registry',$target,$zero,$two,$ts,'s2');
                """;
            cmd.Parameters.AddWithValue("$target", Target);
            cmd.Parameters.AddWithValue("$zero", OptiJson.Serialize(Zero));
            cmd.Parameters.AddWithValue("$one", OptiJson.Serialize(One));
            cmd.Parameters.AddWithValue("$two", OptiJson.Serialize(Two));
            cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();
        }
        var reg = InMemoryBackend.CreateRegistry(out var map);
        map[Type].Seed(Target, Two);
        using var journal = new SqliteChangeJournal(db);
        var rollback = new RollbackService(reg, journal);
        Assert.All(journal.GetAll(), r => Assert.Null(r.Previous));
        Assert.Single(rollback.RollbackFix("B").Errors);
        Assert.Empty(map[Type].Writes);
        Assert.All(journal.GetAll(), r => Assert.False(r.RolledBack));
        Set(reg, journal, "C", StateValue.DWord(3));
        Assert.Single(rollback.RollbackSession("C").Restored);
        Assert.Equal(Two, map[Type].Read(Target));
        Assert.Single(rollback.RollbackAll().Restored);
        Assert.Equal(Zero, map[Type].Read(Target));
    }

    [Fact]
    public void FileRollback_ComparesExactBytes_WithoutCreatingMoreBackups()
    {
        using var temp = new TempDir();
        var path = Path.Combine(temp.Path, "scene.json");
        var backups = Path.Combine(temp.Path, "backups");
        var reg = new BackendRegistry([new FileBackend(backups)]);
        var journal = new InMemoryChangeJournal();
        var ctx = new ChangeContext(reg, journal, "s", "OBS", new SystemProfile());
        File.WriteAllText(path, "исходный", new UTF8Encoding(true));
        var original = File.ReadAllBytes(path);
        ctx.Set(ChangeType.File, path, new StateValue(true, "Text", "новый"));
        Assert.Empty(ctx.Unverified);
        var rollback = new RollbackService(reg, journal);
        File.WriteAllText(path, "новый", new UTF8Encoding(true)); // тот же текст, но добавлен BOM
        Assert.Single(rollback.RollbackAll().SkippedChangedExternally);
        File.WriteAllText(path, "новый");
        Assert.Single(rollback.RollbackAll().Restored);
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Single(Directory.GetFiles(backups));
    }

    private sealed class FallibleBackend : IStateBackend
    {
        public ChangeType Type => ChangeType.Registry;
        private StateValue _current = Zero;
        public string? Failure { get; set; }
        public int Attempts { get; set; }
        public StateValue Read(string target) => Failure == "read" ? throw new IOException("read") : _current;
        public void Write(string target, StateValue value)
        {
            Attempts++;
            if (Failure == "write") throw new IOException("write");
            if (Failure != "ignore") _current = value;
        }
    }

    private sealed class TempDir : IDisposable
    {
        private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-layers-");
        public string Path => _dir.FullName;
        public void Dispose() => _dir.Delete(true);
    }
}
