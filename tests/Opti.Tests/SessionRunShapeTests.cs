using System.Text.Json;
using System.Text.Json.Nodes;
using Opti.Core.Json;
using Opti.Measure.Stats;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class SessionRunShapeTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("opti-session-run-shape-");
    public void Dispose() => _root.Delete(true);

    [Theory]
    [InlineData("before-array")]
    [InlineData("before-row")]
    [InlineData("after-warnings")]
    [InlineData("ab-array")]
    [InlineData("ab-conditions")]
    public void InvalidSavedMeasurementShapeCannotSilentlyResumeAnOlderSession(string kind)
    {
        var store = new SessionStore(_root.FullName);
        var older = new TuneSession();
        var current = new TuneSession
        {
            Before = [new MeasurementRun { Label = "до" }],
            After = [new MeasurementRun { Label = "после" }],
            AbTests = [new AbTestRecord { FixId = "review", RunsA = [new MeasurementRun { Label = "A" }] }],
        };
        store.Save(older);
        store.Save(current);
        string file = Path.Combine(_root.FullName, current.Id + ".json");
        var node = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        switch (kind)
        {
            case "before-array": node["before"] = null; break;
            case "before-row": node["before"]![0] = null; break;
            case "after-warnings": node["after"]![0]!["warnings"] = null; break;
            case "ab-array": node["abTests"]![0]!["runsB"] = null; break;
            case "ab-conditions": node["abTests"]![0]!["runsA"]![0]!["conditions"] = null; break;
        }
        File.WriteAllText(file, node.ToJsonString());

        Assert.Throws<InvalidDataException>(() => store.Load(current.Id));
        Assert.Throws<InvalidOperationException>(() => store.LatestOpen());
        Assert.Equal(older.Id, Assert.Single(store.All()).Id);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public void AbsentLegacyArraysRetainEmptyDefaults_AndShortRunsRemainInspectable()
    {
        var store = new SessionStore(_root.FullName);
        var value = new TuneSession { Before = [new MeasurementRun { Label = "короткий", FrameTimesMs = [15.0] }] };
        string file = Path.Combine(_root.FullName, value.Id + ".json");
        var node = JsonSerializer.SerializeToNode(value, OptiJson.Options)!.AsObject();
        node.Remove("after");
        node.Remove("abTests");
        File.WriteAllText(file, node.ToJsonString());

        var loaded = Assert.IsType<TuneSession>(store.Load(value.Id));
        Assert.Equal("короткий", Assert.Single(loaded.Before).Label);
        Assert.Empty(loaded.After);
        Assert.Empty(loaded.AbTests);
        Assert.False(BaselineEvidence.CanUse(loaded.Before));
        Assert.False(BaselineEvidence.CanUse([null!]));
    }
}
