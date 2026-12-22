using Opti.Analysis;
using Opti.Analysis.Collectors;
using Opti.Core.Findings;
using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Catalog;

namespace Opti.Tests;

public sealed class ObsSavedSourceEvidenceTests
{
    private const string Id = "OBS_DISPLAY_CAPTURE_HYBRID";
    private const string Private = @"C:\Users\PrivateName\obs-studio\basic\scenes\SecretCollection.json";

    private static SystemProfile Profile()
    {
        var p = TestProfiles.Load("laptop-optimus");
        p.Obs!.SceneFilesWithDisplayCapture = [Private];
        p.Obs.Running = false;
        return p;
    }

    private static Finding? Check(SystemProfile p)
    {
        var f = SystemAnalyzer.FromProfile(p).Findings.SingleOrDefault(item => item.Id == Id);
        Assert.DoesNotContain(p.CollectorErrors, e => e.Contains(Id));
        if (f == null) return null;
        Assert.Equal(Severity.Advice, f.Severity);
        Assert.False(f.IsHardwareLimitation);
        Assert.Contains("сохранённых", f.Title);
        Assert.Contains("не означает", f.Explanation);
        Assert.Contains("нельзя определить", f.Explanation);
        Assert.Contains(f.ManualSteps, s => s.Contains("видимости"));
        string text = string.Join(" ", f.Evidence.Concat(f.ManualSteps).Append(f.Title).Append(f.Explanation));
        foreach (string term in new[] { "PrivateName", "SecretCollection", ".json", "каждый кадр", "копироваться", "роняет FPS", "через другую" })
            Assert.DoesNotContain(term, text, StringComparison.OrdinalIgnoreCase);
        return f;
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    public void SavedSourceAndGpuPreferenceDoNotIdentifyAnActiveRenderer(bool running, int preference)
    {
        var p = Profile();
        p.Obs!.Running = running;
        p.Obs.GpuPreference = preference;
        p.Displays.Add(new() { DeviceName = "DISPLAY2", AdapterName = p.DiscreteGpu!.Name, IsInternal = false });
        var f = Assert.IsType<Finding>(Check(p));
        Assert.Contains("monitor_capture: 1", Assert.Single(f.Evidence));
        Assert.DoesNotContain(p.DiscreteGpu.Name, f.Explanation);
        Assert.DoesNotContain(p.IntegratedGpu!.Name, f.Explanation);
        var fix = new ObsGameCaptureFix(() => throw new InvalidOperationException("No process checks"));
        Assert.Equal(!running, fix.IsApplicable(p));
        Assert.Equal(fix.IsApplicable(p), f.FixIds.Contains(FixIds.ObsGameCapture));
        var plan = new StrategyEngine([fix]).Build(p, [f], UserGoal.Streaming);
        if (running) Assert.Empty(plan.Fixes);
        else
        {
            var choice = Assert.Single(plan.Fixes);
            Assert.Equal(FixIds.ObsGameCapture, choice.Fix.Id);
            Assert.False(AutoFixPolicy.IsUnattended(choice));
            Assert.Contains(f.ManualSteps, s => s.Contains("рабочего стола"));
        }
    }

    [Fact]
    public void EvenADisabledSourceMatchesTheSavedCollectionParser()
    {
        const string json = """{"sources":[{"id":"monitor_capture","name":"Screen","enabled":false}]}""";
        var p = Profile();
        p.Obs!.Running = true;
        p.Obs.UsesDisplayCapture = ObsConfig.SceneHasDisplayCapture(json);
        Assert.True(p.Obs.UsesDisplayCapture);
        var f = Assert.IsType<Finding>(Check(p));
        Assert.Empty(f.FixIds);
        Assert.Contains("включён или используется", f.Explanation);
    }

    [Theory]
    [InlineData(@"C:\Users\PrivateName\obs-studio\basic\scenes\SECRETCOLLECTION.JSON", 1)]
    [InlineData("/PrivateName/SecretCollection2.json", 2)]
    [InlineData("invalid.txt", 1)]
    public void ReportCountsAreNotAuthorityToPickOneOfSeveralRecords(string second, int count)
    {
        var p = Profile();
        p.Obs!.SceneFilesWithDisplayCapture.Add(second);
        var f = Assert.IsType<Finding>(Check(p));
        Assert.Contains($"monitor_capture: {count}.", Assert.Single(f.Evidence));
        Assert.Empty(f.FixIds);
        Assert.Equal(2, p.Obs.SceneFilesWithDisplayCapture.Count);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(".json")]
    [InlineData("misc.txt")]
    [InlineData("Archive.json.bak")]
    [InlineData("Scene\nName.json")]
    [InlineData("*.json")]
    public void BooleanWithoutACollectionRecordIsNotEvidence(string? file)
    {
        var p = Profile();
        p.Obs!.SceneFilesWithDisplayCapture = file == null ? [] : [file];
        Assert.Null(Check(p));
    }

    [Fact]
    public void OriginalInstallationAndHybridGatesRemainInForce()
    {
        var p = Profile();
        p.Obs!.Installed = false;
        Assert.Null(Check(p));
        p.Obs.Installed = true;
        p.Hybrid.IsHybrid = false;
        Assert.Null(Check(p));
        p.Hybrid.IsHybrid = true;
        p.Obs.UsesDisplayCapture = false;
        Assert.Null(Check(p));
    }
}
