using System.Text;
using Opti.Analysis;
using Opti.Analysis.Collectors;
using Opti.Core.Profile;
using Opti.Workflow.Reports;

namespace Opti.Tests;

public sealed class PageFileSnapshotTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    private static PageFileEvidence.UsageRow Usage(object? allocated, object? current, object? peak, object? temp)
        => new(allocated, current, peak, temp);
    private static PageFileEvidence.SettingRow Setting(object? min, object? max) => new(min, max);

    [Fact]
    public void AutomaticStillReadsOnceEachAndCapturesNonConcurrentPeaksSeparately()
    {
        var p = new SystemProfile { CollectedAt = Start };
        int flags = 0, config = 0, runtime = 0;
        PageFileEvidence.CollectSnapshot(p, () => { flags++; return [true]; },
            () => { config++; return [Setting(0u, 0u), Setting(4096u, 8192u)]; },
            () => { runtime++; return [Usage(4096u, 1024u, 8192u, false), Usage(8192u, 2048u, 4096u, true)]; }, () => Start);
        Assert.Equal((1, 1, 1), (flags, config, runtime));
        Assert.False(p.Memory.PageFileDisabled);
        var snap = Assert.IsType<PageFileSnapshot>(p.Memory.PageFile);
        Assert.True(snap.IsValid);
        Assert.Equal(new PageFileRuntimeSnapshot(2, 12288, 3072, 12288, 1), snap.Runtime);
        Assert.Equal(new PageFileSettingsSnapshot(2, null, null, 1), snap.Settings);
        Assert.Empty(p.CollectorErrors);
        var json = System.Text.Json.JsonSerializer.Serialize(snap);
        Assert.DoesNotContain("Name", json);
        Assert.DoesNotContain("Path", json);
    }

    [Fact]
    public void UnknownAndInconsistentFieldsNeverBecomeZero()
    {
        var runtime = PageFileEvidence.ProjectRuntime([Usage(4096u, 5000u, 300u, "False"), Usage(8192u, 1024u, 512u, true)]);
        Assert.NotNull(runtime);
        Assert.Equal(new PageFileRuntimeSnapshot(2, 12288, null, null, null), runtime);
        var zero = PageFileEvidence.ProjectRuntime([Usage(4096u, 0u, 0u, false)]);
        Assert.Equal(new PageFileRuntimeSnapshot(1, 4096, 0, 0, 0), zero);
        Assert.Equal(new PageFileRuntimeSnapshot(0, null, null, null, null), PageFileEvidence.ProjectRuntime([]));
        Assert.Null(PageFileEvidence.ProjectRuntime(Enumerable.Repeat(Usage(1u, 0u, 1u, false), 33).ToArray()));
        Assert.Null(PageFileEvidence.ProjectRuntime(null));
        var oversized = PageFileEvidence.ProjectRuntime([Usage(uint.MaxValue, uint.MaxValue, uint.MaxValue, false)]);
        Assert.Equal(new PageFileRuntimeSnapshot(1, null, null, null, 0), oversized);
        var config = PageFileEvidence.ProjectSettings([Setting(1024u, 2048u), Setting(4096u, 8192u)]);
        Assert.Equal(new PageFileSettingsSnapshot(2, 5120, 10240, 0), config);
        Assert.Equal(new PageFileSettingsSnapshot(1, null, null, null), PageFileEvidence.ProjectSettings([Setting("private-path", 0u)]));
        Assert.Equal(new PageFileSettingsSnapshot(1, null, null, 0), PageFileEvidence.ProjectSettings([Setting(4096u, 2048u)]));
    }

    [Fact]
    public void DuplicateOrMissingTransientWmiKeyRejectsAggregateButDoesNotProveDisabled()
    {
        var keys = new PageFileEvidence.IdentitySet();
        Assert.True(keys.Accept(@"C:\PRIVATE_CANARY\pagefile.sys"));
        Assert.False(keys.Accept(@"c:\private_canary\PAGEFILE.SYS"));
        Assert.False(keys.Accept(null));
        Assert.False(keys.Accept(" "));
        Assert.False(keys.Accept(17));
        Assert.False(keys.Accept("x\0y"));
        var p = new SystemProfile { CollectedAt = Start };
        PageFileEvidence.CollectSnapshot(p, () => [false],
            () => [new PageFileEvidence.SettingRow(1024u, 2048u, false)],
            () => [Usage(4096u, 10u, 20u, false), new PageFileEvidence.UsageRow(4096u, 10u, 20u, false, false)], () => Start);
        Assert.False(p.Memory.PageFileDisabled); // observed row still defeats legacy absence gate
        Assert.Null(p.Memory.PageFile!.Settings);
        Assert.Null(p.Memory.PageFile.Runtime);
        Assert.DoesNotContain("PRIVATE_CANARY", System.Text.Json.JsonSerializer.Serialize(p.Memory.PageFile));
    }

    [Fact]
    public void LegacyDisabledGatePreservedAndOptionalFailureIndependent()
    {
        var p = new SystemProfile { CollectedAt = Start };
        PageFileEvidence.CollectSnapshot(p, () => [false], () => [], () => [], () => Start);
        Assert.True(p.Memory.PageFileDisabled);
        Assert.Equal(0, p.Memory.PageFile!.Runtime!.RowCount);
        PageFileEvidence.CollectSnapshot(p, () => [false], () => throw new TimeoutException("PRIVATE: drive"),
            () => [Usage(4096u, 10u, 20u, false)], () => Start);
        Assert.Null(p.Memory.PageFileDisabled); // legacy short circuit would not read usage
        Assert.Null(p.Memory.PageFile!.Settings);
        Assert.Equal(10, p.Memory.PageFile.Runtime!.CurrentMb);
        Assert.All(p.CollectorErrors, e => Assert.DoesNotContain("PRIVATE", e));
        PageFileEvidence.CollectSnapshot(p, () => [false], () => [Setting(0u, 0u)],
            () => throw new TimeoutException("PRIVATE"), () => Start);
        Assert.False(p.Memory.PageFileDisabled); // known configured (even numeric zero sentinel)
        Assert.Null(p.Memory.PageFile!.Runtime);
        int skipped = 0;
        PageFileEvidence.CollectSnapshot(p, () => ["True"], () => { skipped++; return []; }, () => { skipped++; return []; }, () => Start);
        Assert.Equal(0, skipped);
        Assert.Null(p.Memory.PageFileDisabled);
        Assert.Null(p.Memory.PageFile);
    }

    [Fact]
    public void PassportRequiresAcceptedCollectorAndValidTimeAndDoesNotMutateSnapshot()
    {
        var p = new SystemProfile { CollectedAt = Start };
        PageFileEvidence.CollectSnapshot(p, () => [false], () => [Setting(2048u, 4096u)],
            () => [Usage(4096u, 1024u, 2048u, false)], () => Start);
        AnalysisResult Receipt(string name, string? error = null) => new() { Profile = p, Findings = [], Timings = [new(name, TimeSpan.Zero, error)] };
        var i = Assert.IsType<TechnicalPassportInventory>(TechnicalPassportInventory.Capture(Receipt("Драйверы и настройки ввода")));
        Assert.NotSame(p.Memory.PageFile, i.PageFile);
        Assert.Equal(p.Memory.PageFile, i.PageFile);
        var text = new StringBuilder();
        TechnicalPassportInventoryHtml.Append(text, i);
        var html = text.ToString();
        Assert.Contains("Win32_PageFileUsage", html);
        Assert.Contains("Win32_PageFileSetting", html);
        Assert.Contains("Сумма отдельных пиков", html);
        Assert.Contains("не общий одновременный пик", html);
        Assert.Contains("не доказывает фризы", html);
        Assert.Contains("1024", html);
        Assert.DoesNotContain("pagefile.sys", html, StringComparison.OrdinalIgnoreCase);
        Assert.Null(TechnicalPassportInventory.Capture(Receipt("Драйверы и настройки ввода", "timeout")));
        Assert.Null(TechnicalPassportInventory.Capture(Receipt("Память"))!.PageFile);
        p.Memory.PageFile = p.Memory.PageFile! with { StartedUtc = Start.AddHours(-1) };
        Assert.Null(TechnicalPassportInventory.Capture(Receipt("Драйверы и настройки ввода"))!.PageFile);
        p.Memory.PageFile = i.PageFile! with { Runtime = new(1, 1, 2, 3, 0) };
        Assert.Null(TechnicalPassportInventory.Capture(Receipt("Драйверы и настройки ввода"))!.PageFile);
    }
}
