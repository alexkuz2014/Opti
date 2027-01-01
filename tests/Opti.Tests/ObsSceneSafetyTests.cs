using Opti.Native;
using Opti.Analysis.Collectors;
using System.Text.Json;
using System.Text;
using System.Text.Json.Nodes;
using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;

namespace Opti.Tests;

public sealed class ObsSceneSafetyTests : IDisposable, IStateBackend
{
    private const string DefaultScene = """
        {"name":"Тест","sources":[
          {"id":"monitor_capture","versioned_id":"monitor_capture","name":"Экран","settings":{},"filters":[{"id":"color_filter"}]},
          {"id":"wasapi_input_capture","name":"Микрофон"}]}
        """;

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("opti-obs-review-");
    private readonly SystemProfile _profile = TestProfiles.Load("laptop-optimus");
    private readonly ObsGameCaptureFix _fix;
    private bool _running;
    private Func<bool>? _probeOverride;
    private readonly FileBackend _files;
    private readonly BackendRegistry _backends;
    private readonly InMemoryChangeJournal _journal = new();
    private readonly string _scene;
    private Action? _afterFirstRead;
    private int _reads, _writes;

    public ObsSceneSafetyTests()
    {
        _fix = new ObsGameCaptureFix(() => _probeOverride?.Invoke() ?? _running);
        _scene = Path.Combine(_root.CreateSubdirectory(Path.Combine("basic", "scenes")).FullName, "Test.json");
        File.WriteAllText(_scene, DefaultScene);
        _profile.Obs!.ConfigDir = _root.FullName;
        ObsConfig.ReadSavedSceneCollections(_profile.Obs);
        Assert.True(ObsSceneReview.IsEligible(_profile.Obs));
        _files = new FileBackend(Path.Combine(_root.FullName, "snapshots"));
        _backends = new BackendRegistry([this]);
    }

    public void Dispose() => _root.Delete(true);
    public ChangeType Type => ChangeType.File;
    public StateValue Read(string target)
    {
        var state = _files.Read(target);
        if (++_reads == 1) _afterFirstRead?.Invoke();
        return state;
    }
    void IStateBackend.Write(string target, StateValue value)
    {
        _writes++;
        _files.Write(target, value);
    }
    public bool SameValue(StateValue snapshot, StateValue value) => _files.SameValue(snapshot, value);
    public bool IsCurrent(string target, StateValue value) => _files.IsCurrent(target, value);

    private ApplyReport Apply() => new ApplyService(_backends, _journal, null).Apply(_profile, [_fix], UserGoal.Streaming);
    private void Refused()
    {
        var result = Assert.Single(Apply().Results);
        Assert.Equal(0, _writes);
        Assert.Empty(_journal.GetAll());
        Assert.Equal(FixOutcome.Failed, result.Outcome);
    }

    private static JsonObject Scene() => JsonNode.Parse(DefaultScene)!.AsObject();

    [Theory]
    [InlineData("monitor")]
    [InlineData("cursor")]
    [InlineData("disabled")]
    [InlineData("locked")]
    [InlineData("unsupported-version")]
    [InlineData("two-displays")]
    [InlineData("source-removed")]
    public void ExplicitOrAmbiguousSources_AreNotRewritten(string choice)
    {
        var scene = Scene();
        var sources = scene["sources"]!.AsArray();
        var screen = sources[0]!.AsObject();
        switch (choice)
        {
            case "monitor": screen["settings"]!["monitor"] = 1; break;
            case "cursor": screen["settings"]!["capture_cursor"] = false; break;
            case "disabled": screen["enabled"] = false; break;
            case "locked": screen["locked"] = true; break;
            case "unsupported-version": screen["versioned_id"] = "monitor_capture_v2"; break;
            case "two-displays":
                var second = screen.DeepClone();
                second["name"] = "Второй экран";
                sources.Add(second);
                break;
            case "source-removed": sources.RemoveAt(0); break;
        }

        string json = scene.ToJsonString();
        File.WriteAllText(_scene, json);
        Refused();
        Assert.Equal(json, File.ReadAllText(_scene));
        Assert.Equal((json, 0), ObsGameCaptureFix.ReplaceDisplayCapture(json));
    }

    [Theory]
    [InlineData("not-installed")]
    [InlineData("not-hybrid")]
    [InlineData("no-display-capture")]
    [InlineData("obs-running")]
    [InlineData("multiple-collections")]
    [InlineData("unknown-folder")]
    [InlineData("changed-folder")]
    public void InconsistentProfile_CannotAuthorizeReadingOrWritingAScene(string change)
    {
        var obs = _profile.Obs!;
        switch (change)
        {
            case "not-installed": obs.Installed = false; break;
            case "not-hybrid": _profile.Hybrid.IsHybrid = false; break;
            case "no-display-capture": obs.UsesDisplayCapture = false; break;
            case "obs-running": obs.Running = true; break;
            case "multiple-collections":
                var other = Path.Combine(Path.GetDirectoryName(_scene)!, "Other.json");
                File.WriteAllText(other, DefaultScene);
                obs.SceneFilesWithDisplayCapture.Add(other);
                break;
            case "unknown-folder": obs.ConfigDir = null; break;
            case "changed-folder": obs.ConfigDir = _root.CreateSubdirectory("Portable").FullName; break;
        }
        Refused();
        Assert.Equal(0, _reads);
    }

    [Fact]
    public void ObsStartsDuringReview_LeavesTheCollectionAlone()
    {
        _afterFirstRead = () => _running = true;
        Refused();
        Assert.Equal(DefaultScene, File.ReadAllText(_scene));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Obs32OrUnavailableProbeBlocksTheActualSceneWrite(bool afterRead, bool unavailable)
    {
        bool observed = !afterRead;
        _probeOverride = () => ObsKnownProcessGuard.Probe(name =>
        {
            if (name != "obs32" || !observed) return [];
            if (unavailable) throw new InvalidOperationException("Synthetic probe failure");
            return [new FakeObservedProcess()];
        }) != ObsKnownProcessGuard.Presence.NoKnownNameObserved;
        _afterFirstRead = () => observed = true;
        var before = File.ReadAllBytes(_scene);
        Refused();
        Assert.Equal(before, File.ReadAllBytes(_scene));
        if (!afterRead) Assert.Equal(0, _reads);
        else Assert.Equal(1, _reads);
    }

    private sealed class FakeObservedProcess : IDisposable { public void Dispose() { } }

    [Fact]
    public void CollectionNoLongerPresent_IsNotReportedAsAlreadyApplied()
    {
        _profile.Obs!.SceneFilesWithDisplayCapture = [Path.Combine(Path.GetDirectoryName(_scene)!, "Retired.json")];
        Refused();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SceneChangesBeforeJournalRead_PreserveEvenAByteOnlyEdit(bool onlyEncoding)
    {
        var revised = Scene();
        revised["sources"]![0]!["settings"]!["monitor"] = 1;
        var latest = onlyEncoding ? DefaultScene : revised.ToJsonString();
        var encoding = new UTF8Encoding(onlyEncoding);
        _afterFirstRead = () => File.WriteAllText(_scene, latest, encoding);
        Refused();
        Assert.Equal(encoding.GetPreamble().Concat(encoding.GetBytes(latest)), File.ReadAllBytes(_scene));
    }

    [Fact]
    public void OneDefaultSource_ExplicitOptInByteExactUndoAndPreservedMetadata()
    {
        File.WriteAllText(_scene, DefaultScene, new UTF8Encoding(true));
        ObsConfig.ReadSavedSceneCollections(_profile.Obs!); // fresh local review includes the exact BOM
        var plan = new StrategyEngine(FixCatalog.All()).Build(_profile, TestProfiles.Findings(_profile), UserGoal.Streaming);
        var request = Assert.Single(plan.Fixes, p => p.Fix.Id == _fix.Id);
        Assert.False(request.Selected);
        Assert.False(AutoFixPolicy.IsCandidate(request));
        Assert.False(AutoFixPolicy.IsUnattended(request));
        var before = File.ReadAllBytes(_scene);
        var report = Apply();
        Assert.Equal(FixOutcome.Applied, Assert.Single(report.Results).Outcome);
        Assert.Equal(1, _writes);
        var row = Assert.Single(_journal.GetAll());
        Assert.Equal("BackupPath", row.Before.Kind);
        Assert.Equal(before, File.ReadAllBytes(row.Before.Value!));
        var sources = JsonNode.Parse(File.ReadAllText(_scene))!["sources"]!;
        Assert.Equal("game_capture", sources[0]!["id"]!.GetValue<string>());
        Assert.Equal("Экран", sources[0]!["name"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(Scene()["sources"]![0]!["filters"], sources[0]!["filters"]));
        Assert.True(JsonNode.DeepEquals(Scene()["sources"]![1], sources[1]));

        var rollback = new RollbackService(_backends, _journal).RollbackSession(report.SessionId);
        Assert.Empty(rollback.Errors);
        Assert.Single(rollback.Restored);
        Assert.Equal(before, File.ReadAllBytes(_scene));
        Assert.False(_fix.IsApplicable(_profile)); // undo does not resurrect the consumed local review
        ObsConfig.ReadSavedSceneCollections(_profile.Obs!);
        Assert.True(_fix.IsApplicable(_profile));
    }

    [Fact]
    public void DifferentSoleDefaultSourceAtSamePathAfterReview_IsNotWrittenOrJournaled()
    {
        var revised = Scene();
        revised["sources"]![0]!["name"] = "Другая запись";
        File.WriteAllText(_scene, revised.ToJsonString());
        var latest = File.ReadAllBytes(_scene);
        Refused();
        Assert.Equal(0, _reads); // stale even before backup creation
        Assert.Equal(latest, File.ReadAllBytes(_scene));
        File.WriteAllText(_scene, DefaultScene); // observed mismatch does not revive approval
        Assert.False(_fix.IsApplicable(_profile));
        ObsConfig.ReadSavedSceneCollections(_profile.Obs!);
        Assert.True(_fix.IsApplicable(_profile));
    }

    [Theory]
    [InlineData("malformed")]
    [InlineData("duplicate")]
    [InlineData("oversized")]
    [InlineData("second-default")]
    public void IncompleteOrAmbiguousCollectionInventoryCannotGrantAnAction(string kind)
    {
        var other = Path.Combine(Path.GetDirectoryName(_scene)!, "Other.json");
        File.WriteAllText(other, kind switch
        {
            "malformed" => "{",
            "duplicate" => "{\"sources\":[],\"sources\":[]}",
            "oversized" => new string(' ', ObsSceneReview.MaximumSceneBytes + 1),
            _ => DefaultScene,
        });
        ObsConfig.ReadSavedSceneCollections(_profile.Obs!);
        Assert.True(_profile.Obs!.UsesDisplayCapture); // the known saved source remains available as advice
        Assert.False(_fix.IsApplicable(_profile));
        Refused();
        Assert.Equal(0, _reads);
    }

    [Fact]
    public async Task OneLocalTokenCanBeConsumedByOnlyOneConcurrentDispatch()
    {
        var obs = _profile.Obs!;
        var receipt = Assert.IsType<ObsSceneReview.ReviewToken>(ObsSceneReview.Current(obs));
        var bytes = File.ReadAllBytes(_scene);
        Assert.True(ObsSceneReview.Matches(obs, receipt, _scene, bytes));
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> Dispatch() { await start.Task; return ObsSceneReview.TryConsume(obs, receipt, _scene, bytes); }
        var one = Task.Run(Dispatch);
        var two = Task.Run(Dispatch);
        start.SetResult();
        Assert.Single((await Task.WhenAll(one, two)).Where(x => x));
        Assert.False(ObsSceneReview.IsEligible(obs));
        ObsConfig.ReadSavedSceneCollections(obs);
        var fresh = Assert.IsType<ObsSceneReview.ReviewToken>(ObsSceneReview.Current(obs));
        Assert.NotSame(receipt, fresh);
        Assert.False(ObsSceneReview.TryConsume(obs, receipt, _scene, bytes)); // cannot consume reissued identical receipt
        Assert.Same(fresh, ObsSceneReview.Current(obs));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExistingSidecarIsNotOverwrittenOrDeleted(bool link)
    {
        if (link && OperatingSystem.IsWindows()) return; // portable link fixture, no privilege escalation
        string sidecar = _scene + ".opti.tmp";
        string existing = link ? Path.Combine(_root.FullName, "Existing.txt") : sidecar;
        File.WriteAllText(existing, "owned fixture, not Opti temporary data");
        if (link) File.CreateSymbolicLink(sidecar, existing);
        Refused();
        Assert.Equal(DefaultScene, File.ReadAllText(_scene));
        Assert.Equal("owned fixture, not Opti temporary data", File.ReadAllText(existing));
        if (link) Assert.NotNull(new FileInfo(sidecar).LinkTarget);
    }

    [Fact]
    public void AggregateSceneReadBudgetCannotGrantAnAction()
    {
        // Each file is individually valid and bounded; together they exceed the
        // same aggregate budget applied by the real local scene collector.
        string padding = new(' ', ObsSceneReview.MaximumSceneBytes - 20);
        for (int i = 0; i < ObsSceneReview.MaximumTotalSceneBytes / ObsSceneReview.MaximumSceneBytes + 1; i++)
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(_scene)!, $"Padding{i}.json"), "{\"sources\":[]}" + padding);
        ObsConfig.ReadSavedSceneCollections(_profile.Obs!);
        Assert.False(_fix.IsApplicable(_profile));
        Refused();
        Assert.Equal(0, _reads);
    }

    [Fact]
    public void RedirectAfterReviewCannotAuthorizeWriteEvenWithSameBytes()
    {
        // Windows symlink creation may be privileged; this is a portable owned
        // fixture for the shared ordinary-path veto, not a native Windows claim.
        if (OperatingSystem.IsWindows()) return;
        var redirected = Path.Combine(_root.FullName, "Other.json");
        File.WriteAllBytes(redirected, File.ReadAllBytes(_scene));
        File.Delete(_scene);
        File.CreateSymbolicLink(_scene, redirected);
        Refused();
        Assert.Equal(0, _reads);
        Assert.Equal(DefaultScene, File.ReadAllText(redirected));
    }

    [Fact]
    public void ImportedProfileCannotReuseLocalReceipt()
    {
        var profile = JsonSerializer.Deserialize<SystemProfile>(JsonSerializer.Serialize(_profile))!;
        Assert.True(profile.Obs!.UsesDisplayCapture);
        Assert.False(_fix.IsApplicable(profile));
        var result = Assert.Single(new ApplyService(_backends, _journal, null).Apply(profile, [_fix], UserGoal.Streaming).Results);
        Assert.Equal(FixOutcome.Failed, result.Outcome);
        Assert.Empty(_journal.GetAll());
        Assert.Equal(0, _reads);
        Assert.Equal(0, _writes);
    }

    [Fact]
    public void UserEditAfterSuccessfulConversion_WinsOverUndo()
    {
        var report = Apply();
        Assert.Equal(FixOutcome.Applied, Assert.Single(report.Results).Outcome);
        var scene = JsonNode.Parse(File.ReadAllText(_scene))!;
        scene["name"] = "Запись";
        File.WriteAllText(_scene, scene.ToJsonString());
        var updated = File.ReadAllBytes(_scene);
        var rollback = new RollbackService(_backends, _journal).RollbackSession(report.SessionId);
        Assert.Single(rollback.SkippedChangedExternally);
        Assert.Equal(updated, File.ReadAllBytes(_scene));
        Assert.Equal(1, _writes);
    }
}
