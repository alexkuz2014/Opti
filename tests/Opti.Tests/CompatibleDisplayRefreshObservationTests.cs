using Opti.Analysis;
using Opti.Analysis.Collectors;
using Opti.Core.Fixes;
using Opti.Core.Findings;
using Opti.Core.Json;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;
using Opti.Native;
using Opti.Workflow.Reports;

namespace Opti.Tests;

public sealed class CompatibleDisplayRefreshObservationTests
{
    private const string Device = "SYNTHETIC-DISPLAY";
    private static readonly DisplayMode Current = new(1920, 1080, 165, 32);

    private static DisplayInfo Project(params DisplayMode[] modes) =>
        DisplayRefreshObservation.FromModes(Device, Current, new(modes, true), Current);
    private static SystemProfile Profile(DisplayInfo display) => new() { Displays = [display] };
    private static List<Finding> Findings(SystemProfile profile) => SystemAnalyzer.FromProfile(profile).Findings;
    private static StrategyPlan Plan(SystemProfile profile, List<Finding>? findings = null) =>
        new StrategyEngine([new DisplayMaxHzFix()]).Build(profile, findings ?? Findings(profile), UserGoal.MaxFps);

    [Fact]
    public void SameResolutionButOtherBitsPerPixel_DoesNotAdvertise240Hz()
    {
        var d = Project(new(1920, 1080, 240, 24), new(1280, 720, 240, 32), Current);
        Assert.Equal(165, d.CompatibleRefreshMaximumHz);
        Assert.Equal(32, d.CompatibleRefreshModeBitsPerPixel);
        Assert.True(d.HasLocalCompatibleRefreshObservation);
        var p = Profile(d);
        Assert.DoesNotContain(Findings(p), f => f.Id == "DISP_LOW_HZ");
        Assert.DoesNotContain(Plan(p).Fixes, f => f.Fix.Id == FixIds.DisplayMaxHz);
        Assert.True(new DisplayMaxHzFix().IsAlreadyApplied(p));
    }

    [Fact]
    public void ExplicitCompatible240HzMayBeReviewedButIsNotPanelMaxOrApplyProof()
    {
        var d = Project(Current, Current with { Hz = 240 }, Current with { Hz = 360, BitsPerPixel = 64 },
            Current with { Hz = 0 }, Current with { Hz = 1 }, Current with { Hz = 2001 },
            Current with { Hz = int.MaxValue }, Current with { Hz = 500, BitsPerPixel = 0 });
        Assert.Equal(240, d.MaxHzAtCurrentResolution);
        Assert.Equal(240, d.CompatibleRefreshMaximumHz);
        Assert.True(d.HasLocalCompatibleRefreshObservation);
        var p = Profile(d);
        var finding = Assert.Single(Findings(p), f => f.Id == "DISP_LOW_HZ");
        Assert.Contains(FixIds.DisplayMaxHz, finding.FixIds);
        Assert.Contains("не предел монитора", finding.Explanation);
        Assert.Contains(Plan(p).Fixes, f => f.Fix.Id == FixIds.DisplayMaxHz);
    }

    [Fact]
    public void MissingCurrentCompatibleRowOrUnusableListNeverManufacturesMaximum()
    {
        foreach (var modes in new DisplayMode[][]
        {
            [], [Current with { BitsPerPixel = 24, Hz = 240 }], [Current with { Hz = 240 }],
            [Current with { Hz = 0 }, Current with { Hz = 1 }, Current with { Hz = -1 }],
            [Current with { Width = 0 }, Current with { BitsPerPixel = 0 }],
        })
        {
            var d = Project(modes);
            AssertUnknown(d);
            Assert.Equal(165, d.CurrentHz); // keep the observed explicit current value, not invent a maximum
        }
    }

    [Theory]
    [InlineData(0, 1920, 1080, 32)]
    [InlineData(1, 1920, 1080, 32)]
    [InlineData(-1, 1920, 1080, 32)]
    [InlineData(2001, 1920, 1080, 32)]
    [InlineData(165, 0, 1080, 32)]
    [InlineData(165, 1920, 65537, 32)]
    [InlineData(165, 1920, 1080, 0)]
    [InlineData(165, 1920, 1080, 129)]
    public void DefaultInvalidOrUnboundedCurrentModeCannotBecomeEvidence(int hz, int width, int height, int bpp)
    {
        var current = new DisplayMode(width, height, hz, bpp);
        var d = DisplayRefreshObservation.FromModes(Device, current, new([current, Current], true), current);
        AssertUnknown(d);
        if (!DisplayRefreshEvidence.IsExplicitHz(hz))
        {
            Assert.Equal(0, d.CurrentHz);
            Assert.Equal("нет данных", DisplayRefreshEvidence.HzText(d.CurrentHz));
            var card = DiagnosticCard.Build(new SystemProfile { Displays = [d] }, [], "fixture");
            Assert.Contains("нет данных", card);
            Assert.Contains("не подтверждено", card);
            Assert.DoesNotContain("0 Гц", card);
            Assert.DoesNotContain("1 Гц", card);
        }
    }

    [Fact]
    public void RecheckMustStillMatchCurrentModeAndListMustEndBeforeCap()
    {
        var modes = new DisplayModeEnumeration([Current, Current with { Hz = 240 }], true);
        foreach (var changed in new DisplayMode?[] { null, Current with { Width = 1280 }, Current with { Height = 720 },
            Current with { Hz = 144 }, Current with { BitsPerPixel = 24 } })
            AssertUnknown(DisplayRefreshObservation.FromModes(Device, Current, modes, changed));
        AssertUnknown(DisplayRefreshObservation.FromModes(Device, Current, modes with { EndObserved = false }, Current));

        int expected = 0;
        var ended = DisplayModeEnumeration.Read(i =>
        {
            Assert.Equal(expected++, i);
            return i switch { 0 => Current, 1 => Current with { Hz = 240 }, _ => null };
        });
        Assert.Equal(3, expected);
        Assert.True(ended.EndObserved);
        Assert.Equal(240, DisplayRefreshObservation.FromModes(Device, Current, ended, Current).CompatibleRefreshMaximumHz);

        expected = 0;
        var capped = DisplayModeEnumeration.Read(i => { Assert.Equal(expected++, i); return i == 0 ? Current : Current with { Hz = 240 }; });
        Assert.Equal(DisplayModeEnumeration.MaximumModes, expected);
        Assert.False(capped.EndObserved);
        AssertUnknown(DisplayRefreshObservation.FromModes(Device, Current, capped, Current));
    }

    [Fact]
    public void LegacyRawMaxSurvivesButHasNoCompatibilityOrApplyAuthority()
    {
        var p = OptiJson.Deserialize<SystemProfile>("""{"displays":[{"deviceName":"SYNTHETIC-DISPLAY","width":1920,"height":1080,"currentHz":165,"maxHzAtCurrentResolution":240}]}""");
        var d = Assert.Single(p.Displays);
        Assert.Equal(240, d.MaxHzAtCurrentResolution);
        Assert.Null(d.CompatibleRefreshMaximumHz);
        Assert.Null(d.CompatibleRefreshModeBitsPerPixel);
        Assert.False(d.HasLocalCompatibleRefreshObservation);
        Assert.DoesNotContain(Findings(p), f => f.Id == "DISP_LOW_HZ");
        AssertNoApply(p);
    }

    [Fact]
    public void SerializedLocalReceiptBecomesHistoricalAndCannotReplayOldFindingsOrDirectApply()
    {
        var live = Profile(Project(Current, Current with { Hz = 240 }));
        var oldFindings = Findings(live);
        Assert.Contains(oldFindings, f => f.FixIds.Contains(FixIds.DisplayMaxHz));
        var json = OptiJson.Serialize(live);
        Assert.DoesNotContain("hasLocalCompatibleRefreshObservation", json, StringComparison.OrdinalIgnoreCase);
        var restored = OptiJson.Deserialize<SystemProfile>(json);
        var d = Assert.Single(restored.Displays);
        Assert.Equal(240, d.CompatibleRefreshMaximumHz);
        Assert.False(d.HasLocalCompatibleRefreshObservation);
        Assert.Contains("снимок", DisplayRefreshEvidence.CompatibleMaximumText(d));
        var advice = Assert.Single(Findings(restored), f => f.Id == "DISP_LOW_HZ");
        Assert.Equal(Severity.Advice, advice.Severity);
        Assert.Empty(advice.FixIds);
        Assert.Contains("заново проверьте", advice.Explanation);
        var oldPlan = Plan(restored, oldFindings);
        Assert.Empty(oldPlan.Fixes);
        Assert.Contains(oldPlan.Excluded, f => f.FixId == FixIds.DisplayMaxHz && f.Reason.Contains("заново проверьте"));
        AssertNoApply(restored);

        var supplied = OptiJson.Deserialize<SystemProfile>("""{"displays":[{"deviceName":"SYNTHETIC-DISPLAY","width":1920,"height":1080,"currentHz":165,"maxHzAtCurrentResolution":240,"compatibleRefreshModeBitsPerPixel":32,"hasLocalCompatibleRefreshObservation":true}]}""");
        Assert.Equal(240, supplied.Displays.Single().CompatibleRefreshMaximumHz);
        Assert.False(supplied.Displays.Single().HasLocalCompatibleRefreshObservation);
        AssertNoApply(supplied);
    }

    [Theory]
    [InlineData("width")]
    [InlineData("height")]
    [InlineData("current")]
    [InlineData("max")]
    [InlineData("depth")]
    [InlineData("identity")]
    public void ChangingAnObservedValueDoesNotRetainTheLocalReceipt(string changed)
    {
        var d = Project(Current, Current with { Hz = 240 });
        Assert.True(d.HasLocalCompatibleRefreshObservation);
        switch (changed)
        {
            case "width": d.Width = 2560; break;
            case "height": d.Height = 1440; break;
            case "current": d.CurrentHz = 144; break;
            case "max": d.MaxHzAtCurrentResolution = 360; break;
            case "depth": d.CompatibleRefreshModeBitsPerPixel = 24; break;
            case "identity": d.DeviceName = "SYNTHETIC-DISPLAY-OTHER"; break;
        }
        Assert.False(d.HasLocalCompatibleRefreshObservation);
        AssertNoApply(Profile(d));
    }

    private static void AssertUnknown(DisplayInfo d)
    {
        Assert.Equal(0, d.MaxHzAtCurrentResolution);
        Assert.Null(d.CompatibleRefreshMaximumHz);
        Assert.Null(d.CompatibleRefreshModeBitsPerPixel);
        Assert.False(d.HasLocalCompatibleRefreshObservation);
        Assert.Equal("не подтверждено", DisplayRefreshEvidence.CompatibleMaximumText(d));
        Assert.DoesNotContain(Plan(Profile(d)).Fixes, f => f.Fix.Id == FixIds.DisplayMaxHz);
    }

    private static void AssertNoApply(SystemProfile p)
    {
        var fix = new DisplayMaxHzFix();
        Assert.False(fix.IsApplicable(p));
        Assert.False(fix.IsAlreadyApplied(p));
        var backends = ProfileSeeder.CreateEmulation(p, out var map);
        var journal = new InMemoryChangeJournal();
        var result = new ApplyService(backends, journal, null).Apply(p, [fix], UserGoal.MaxFps);
        Assert.Equal(FixOutcome.Failed, Assert.Single(result.Results).Outcome);
        Assert.Empty(map[ChangeType.Display].Writes);
        Assert.Empty(journal.GetAll());
    }
}
