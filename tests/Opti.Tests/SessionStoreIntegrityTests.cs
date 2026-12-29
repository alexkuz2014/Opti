using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class SessionStoreIntegrityTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-session-integrity-");
    private SessionStore Store => new(_dir.FullName);
    public void Dispose() => _dir.Delete(recursive: true);

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"id\":\"incomplete\",")]
    [InlineData("""{"id":"incomplete","stage":"Analyzed"}""")]
    [InlineData("""{"id":"incomplete","createdAt":"2025-02-15T12:00:00Z"}""")]
    [InlineData("""{"id":"incomplete","createdAt":"2025-02-15T12:00:00Z","stage":999}""")]
    public void InvalidMetadata_DoesNotCreateANewSessionOrDisplaceGenuineHistory(string broken)
    {
        var store = Store;
        const string earlier = """{"id":"early","createdAt":"2024-01-01T10:00:00Z","stage":"MeasuredBefore"}""";
        File.WriteAllText(store.PathOf("early"), earlier);
        File.WriteAllText(store.PathOf("incomplete"), broken);
        store.Save(new TuneSession { Id = "closed", CreatedAt = DateTimeOffset.Parse("2024-02-01T10:00:00Z"), Stage = SessionStage.Closed });

        var error = Assert.Throws<InvalidOperationException>(() => store.LatestOpen());
        Assert.Contains("Автоматическое продолжение приостановлено", error.Message);
        Assert.DoesNotContain(_dir.FullName, error.Message);
        Assert.Equal(new[] { "closed", "early" }, store.All().Select(s => s.Id));
        Assert.Throws<InvalidDataException>(() => store.Load("incomplete"));
        Assert.Null(store.Load("missing"));
        Assert.Empty(store.Load("early")!.Notes);
        Assert.Equal(earlier, File.ReadAllText(store.PathOf("early")));
        Assert.Equal(broken, File.ReadAllText(store.PathOf("incomplete")));
        Assert.Equal(3, _dir.GetFileSystemInfos().Length);
    }

    [Fact]
    public void RenamedCopy_IsNotASecondRecordForTheOriginalJournal()
    {
        var store = Store;
        var session = new TuneSession { Id = "session-01", Stage = SessionStage.Applied };
        store.Save(session);
        var original = store.PathOf(session.Id);
        var copy = store.PathOf("imported-copy");
        File.Copy(original, copy);
        var snapshot = File.ReadAllText(original);

        Assert.Equal(session.Id, Assert.Single(store.All()).Id);
        Assert.Throws<InvalidDataException>(() => store.Load("imported-copy"));
        Assert.Equal(session.Id, store.Load(session.Id)!.Id);
        Assert.Equal(snapshot, File.ReadAllText(original));
        Assert.Equal(snapshot, File.ReadAllText(copy));
    }

    [Fact]
    public void BrainOriginRoundTripsAndOldMonitoringOriginRemainsCompatible()
    {
        var store = Store;
        var brain = new TuneSession { Id = "brain", MonitoringReviewOnly = true, BrainReviewOnly = true };
        store.Save(brain);
        var loaded = store.Load(brain.Id)!;
        Assert.True(loaded.MonitoringReviewOnly);
        Assert.True(loaded.BrainReviewOnly);
        Assert.NotSame(brain, loaded);
        File.WriteAllText(store.PathOf("legacy"),
            """{"id":"legacy","createdAt":"2024-01-01T10:00:00Z","stage":"Analyzed","monitoringReviewOnly":true}""");
        var legacy = store.Load("legacy")!;
        Assert.True(legacy.MonitoringReviewOnly);
        Assert.False(legacy.BrainReviewOnly);
        Assert.Throws<InvalidDataException>(() => store.Save(new TuneSession { Id = "invalid", BrainReviewOnly = true }));
        Assert.False(File.Exists(store.PathOf("invalid")));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("spring/morning")]
    [InlineData(@"spring\morning")]
    public void SessionIdMustBeOneFileName_BeforeAnyDirectoryIsCreated(string id)
    {
        var store = new SessionStore(Path.Combine(_dir.FullName, "new-sessions"));

        Assert.Throws<ArgumentException>(() => store.PathOf(id));
        Assert.Throws<ArgumentException>(() => store.Load(id));
        Assert.Throws<ArgumentException>(() => store.Save(new TuneSession { Id = id }));
        Assert.Empty(_dir.GetFileSystemInfos());
    }
}
