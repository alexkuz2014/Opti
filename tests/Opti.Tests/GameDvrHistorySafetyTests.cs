using System.Text.Json;
using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;

namespace Opti.Tests;

public sealed class GameDvrHistorySafetyTests
{
    private const string Dvr = @"HKCU\System\GameConfigStore|GameDVR_Enabled";
    private const string Capture = @"HKCU\Software\Microsoft\Windows\CurrentVersion\GameDVR|AppCaptureEnabled";
    private const string History = @"HKCU\Software\Microsoft\Windows\CurrentVersion\GameDVR|HistoricalCaptureEnabled";
    private static readonly StateValue On = StateValue.DWord(1);
    private static readonly StateValue Off = StateValue.DWord(0);

    [Fact]
    public void OnlyCompleteValidSavedBitsCanBeConfiguredOnOrOff()
    {
        int?[] values = [null, 0, 1, 2, -1];
        foreach (var dvr in values)
        foreach (var capture in values)
        foreach (var history in values)
        {
            var p = new GraphicsSettingsInfo();
            p.CaptureLocalGameDvrSettings(dvr, capture, history);
            bool? expected = dvr is 0 or 1 && capture is 0 or 1 && history is 0 or 1
                ? dvr == 1 && capture == 1 && history == 1 : null;
            Assert.Equal(expected, p.GameDvrEnabled);
            Assert.Equal(expected == true, p.HasLocalGameDvrConfiguredHint);
        }
        var imported = new GraphicsSettingsInfo { GameDvrEnabled = true };
        Assert.False(imported.HasLocalGameDvrConfiguredHint);
        imported.CaptureLocalGameDvrSettings(1,1,1);
        Assert.True(imported.HasLocalGameDvrConfiguredHint);
        Assert.False(JsonSerializer.Deserialize<GraphicsSettingsInfo>(JsonSerializer.Serialize(imported))!.HasLocalGameDvrConfiguredHint);
        imported.GameDvrEnabled = true; // external model assignment invalidates even an equal value
        Assert.False(imported.HasLocalGameDvrConfiguredHint);
    }

    [Theory]
    [InlineData(UserGoal.Smoothness)]
    [InlineData(UserGoal.MaxFps)]
    [InlineData(UserGoal.Streaming)]
    public void CaptureIsAdviceOnly_EvenWithOldSelectedPlan(UserGoal goal)
    {
        var p = TestProfiles.Load("laptop-optimus");
        var plan = new StrategyEngine(FixCatalog.All()).Build(p, TestProfiles.Findings(p), goal);
        Assert.DoesNotContain(plan.Fixes, item => item.Fix.Id == FixIds.GameDvrOff);
        var advice = Assert.Single(plan.AdviceOnly, item => item.Id == "GAME_DVR_ON");
        Assert.Empty(advice.FixIds);
        Assert.Contains("не измерены", advice.Explanation);
        var old = new PlannedFix { Fix = new GameDvrOffFix(), Selected = true };
        Assert.False(AutoFixPolicy.IsCandidate(old));
        Assert.False(AutoFixPolicy.IsUnattended(old));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public void DirectOldApplyCannotWriteEvenOnPreviouslyEligibleProfile(bool? enabled)
    {
        var fix = new GameDvrOffFix();
        var profile = new SystemProfile { Graphics = { GameDvrEnabled = enabled } };
        var journal = new InMemoryChangeJournal();
        var registry = new InMemoryBackend(ChangeType.Registry);
        foreach (var target in new[]{Dvr,Capture,History}) registry.Seed(target,On);
        Assert.False(fix.IsApplicable(profile));
        Assert.False(fix.IsAlreadyApplied(profile));
        var result = Assert.Single(new ApplyService(new BackendRegistry([registry]),journal,null).Apply(profile,[fix],UserGoal.MaxFps).Results);
        Assert.Equal(FixOutcome.Failed,result.Outcome);
        Assert.Empty(result.Changes);Assert.Empty(journal.GetAll());Assert.Empty(registry.Writes);
        Assert.All(new[]{Dvr,Capture,History}, target=>Assert.Equal(On,registry.Read(target)));
    }

    // Seed a genuine shape of a previously journaled Opti-owned setting, never
    // call today's retired setter to manufacture an old record. Existing rollback stays available.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HistoricalRollbackOnlyOwnsOldHistorySwitchAndPreservesCurrentExternalDrift(bool changedExternally)
    {
        var journal = new InMemoryChangeJournal();
        var registry = new InMemoryBackend(ChangeType.Registry);
        registry.Seed(Dvr,On);registry.Seed(Capture,Off);registry.Seed(History,changedExternally ? StateValue.DWord(9) : Off);
        journal.Append(new ChangeRecord { SessionId="old-opti-record", FixId=FixIds.GameDvrOff, Type=ChangeType.Registry,
            Target=History, Before=On, Previous=On, After=Off });
        var restored=new RollbackService(new BackendRegistry([registry]),journal).RollbackSession("old-opti-record");
        Assert.Empty(restored.Errors);
        if (changedExternally)
        {
            Assert.Empty(restored.Restored);Assert.Single(restored.SkippedChangedExternally);Assert.Empty(registry.Writes);
            Assert.Equal(StateValue.DWord(9),registry.Read(History));
        }
        else
        {
            Assert.Equal(History,Assert.Single(restored.Restored).Target);
            Assert.Equal(On,registry.Read(History));
            Assert.Equal(History,Assert.Single(registry.Writes).Target);
        }
        Assert.Equal(On,registry.Read(Dvr));Assert.Equal(Off,registry.Read(Capture));
    }
}
