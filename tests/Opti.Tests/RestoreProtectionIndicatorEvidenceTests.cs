using Opti.Analysis;
using Opti.Core.Findings;
using Opti.Core.Json;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Catalog;
using Opti.Fixes.Services;

namespace Opti.Tests;

public sealed class RestoreProtectionIndicatorEvidenceTests
{
    private const string Id = "SYSTEM_RESTORE_OFF";

    private static Finding? Review(SystemProfile p)
    {
        var findings = SystemAnalyzer.FromProfile(p).Findings;
        Assert.DoesNotContain(p.CollectorErrors, e => e.Contains(Id));
        var f = findings.SingleOrDefault(x => x.Id == Id);
        if (f is null) return null;
        Assert.Equal(Severity.Advice, f.Severity);
        Assert.False(f.IsHardwareLimitation);
        Assert.Empty(f.FixIds);
        Assert.Empty(f.Links);
        Assert.Contains("RPSessionInterval", Assert.Single(f.Evidence));
        Assert.Contains("нельзя определить", f.Explanation);
        Assert.Contains("без подтверждённой точки", f.Explanation);
        Assert.Contains("не заменяет резервную копию", f.Explanation);
        Assert.Contains("не гарантирует полный откат", f.Explanation);
        Assert.Contains("«Защита системы»", Assert.Single(f.ManualSteps));
        string text = string.Join(" ", f.Evidence.Concat(f.ManualSteps).Append(f.Title).Append(f.Explanation));
        foreach (string term in new[] { "выключен", "не создастся", "откат исправлений работает", "Настроить", "Включить", "%", "D:", "Z:" })
            Assert.DoesNotContain(term, text, StringComparison.OrdinalIgnoreCase);
        var plan = new StrategyEngine(FixCatalog.All()).Build(p, [f], UserGoal.MaxFps);
        Assert.Contains(f, plan.AdviceOnly);
        Assert.DoesNotContain(plan.Fixes, fix => fix.TriggeredBy.Contains(Id));
        return f;
    }

    [Theory]
    [InlineData("""{}""", false)]
    [InlineData("""{"security":{"systemRestoreEnabled":null}}""", false)]
    [InlineData("""{"security":{"systemRestoreEnabled":true}}""", false)]
    [InlineData("""{"security":{"systemRestoreEnabled":false}}""", true)]
    public void OnlyTheExplicitFalseIndicatorPromptsAReadOnlyReview(string json, bool expected)
    {
        var p = OptiJson.Deserialize<SystemProfile>(json);
        Assert.Equal(expected, Review(p) is not null);
        p.Disks.Add(new() { IsSystem = true, DriveLetter = "Z:" });
        p.Disks.Add(new() { IsSystem = false, DriveLetter = "D:" });
        Assert.Equal(expected, Review(p) is not null);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheSameIndicatorIsCompatibleWithDifferentIndependentPointRecords(bool confirmed)
    {
        var p = TestProfiles.Load("desktop-rtx");
        p.Security.SystemRestoreEnabled = false;
        var review = Assert.IsType<Finding>(Review(p));
        const string requested = "Opti #example";
        var before = new Dictionary<uint, string?> { [7] = "Previous" };
        var after = new Dictionary<uint, string?> { [confirmed ? 8u : 7u] = requested };
        Assert.Equal(confirmed, RestorePointEvidence.Confirms(requested, before, after));
        Assert.DoesNotContain(requested, string.Join(" ", review.Evidence));
        Assert.DoesNotContain("точка создана", review.Explanation);
        Assert.DoesNotContain("точка не создана", review.Explanation);
        Assert.False(p.Security.SystemRestoreEnabled);
    }
}
