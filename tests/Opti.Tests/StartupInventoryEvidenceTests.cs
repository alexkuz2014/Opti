using System.Diagnostics;
using Opti.Analysis;
using Opti.Analysis.Collectors;
using Opti.Core.Fixes;
using Opti.Fixes.Catalog;

namespace Opti.Tests;

public sealed class StartupInventoryEvidenceTests
{
    private const string Run = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Machine = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string Machine32 = @"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run";
    private const string UserFlags = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\";
    private const string MachineFlags = @"HKLM\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\";
    private const string UserFolder = "UserStart";
    private const string CommonFolder = "CommonStart";

    private static AnalysisResult Scan(Func<string, IEnumerable<(string Name, object? Value)>> read,
        Func<string, IEnumerable<string>>? files = null, Func<Environment.SpecialFolder, string>? folder = null,
        Action? sampled = null)
    {
        var collector = new BackgroundCollector(read,
            folder ?? (f => f == Environment.SpecialFolder.Startup ? UserFolder : CommonFolder),
            files ?? (_ => []),
            () => { sampled?.Invoke(); return [new Process()]; }); // нет привязки к ОС: ProcessName недоступно
        var result = SystemAnalyzer.Collect([collector]);
        Assert.Null(Assert.Single(result.Timings).Error);
        return result;
    }

    private static IEnumerable<(string Name, object? Value)> Many(string label, int count = 11) =>
        Enumerable.Range(1, count).Select(i => (label + i, (object?)"example.exe"));

    [Theory]
    [InlineData(2, 4, true)]
    [InlineData(3, 4, false)]
    [InlineData(6, 12, true)]
    [InlineData(7, 12, false)]
    public void FlagsMatchCaseInsensitively_OnlyMissingFlagDefaultsToEnabled(int code, int size, bool enabled)
    {
        var flag = new byte[size];
        flag[0] = (byte)code;
        var result = Scan(key => key switch
        {
            Run => [("Radio", "radio.exe"), ("Notes", "notes.exe")],
            UserFlags + "Run" => [("RADIO", flag)],
            _ => [],
        });
        var items = result.Profile.Background.StartupItems;
        Assert.Equal(2, items.Count);
        Assert.Equal(enabled, items.Single(i => i.Name == "Radio").Enabled);
        Assert.True(items.Single(i => i.Name == "Notes").Enabled);
        Assert.Equal(UserFlags + "Run|Radio", items[0].ApprovedKey);
        Assert.Empty(result.Profile.CollectorErrors);
    }

    [Fact]
    public void InvalidMissingValueAndDuplicateRows_DoNotHideHealthySiblingsOrBecomeToggles()
    {
        var result = Scan(key => key switch
        {
            Run => [("Good", "good.exe"), ("Other", "other.exe"), ("OTHER", "other2.exe"), ("Unreadable", null),
                ("Conflict", "dup.exe"), ("NoData", "nodata.exe"), ("WrongType", "type.exe"), ("Short", "short.exe"),
                ("Reserved", "reserved.exe"), ("BadCode", "bad.exe"), ("a|b", "bad.exe"), ("x\ny", "bad.exe")],
            UserFlags + "Run" => [("Conflict", new byte[] { 2, 0, 0, 0 }), ("CONFLICT", new byte[] { 3, 0, 0, 0 }),
                ("NoData", null), ("WrongType", "02000000"), ("Short", new byte[] { 2 }),
                ("Reserved", new byte[] { 2, 1, 0, 0 }), ("BadCode", new byte[] { 8, 0, 0, 0 })],
            _ => [],
        });
        Assert.Equal("Good", Assert.Single(result.Profile.Background.StartupItems).Name);
        Assert.Single(result.Profile.CollectorErrors);
        Assert.DoesNotContain(result.Findings, f => f.Id == "STARTUP_HEAVY");
    }

    [Fact]
    public void UnreadableApprovalKey_IsNotAnEmptyApprovalKey()
    {
        bool sampled = false;
        var result = Scan(key => key switch
        {
            Run => Many("Unknown"),
            UserFlags + "Run" => throw new UnauthorizedAccessException("secret profile path"),
            Machine => [("Known", "known.exe")],
            _ => [],
        }, sampled: () => sampled = true);
        Assert.True(sampled);
        var item = Assert.Single(result.Profile.Background.StartupItems);
        Assert.Equal("Known", item.Name);
        Assert.Null(item.ApprovedKey);
        Assert.DoesNotContain("secret", Assert.Single(result.Profile.CollectorErrors));
        Assert.DoesNotContain(result.Findings, f => f.Id == "STARTUP_HEAVY");
    }

    [Fact]
    public void InterruptedEnumeration_PreservesKnownFlagsWithoutAssumingOthersEnabled()
    {
        static IEnumerable<(string, object?)> Partial()
        {
            yield return ("Explicit", new byte[] { 3, 0, 0, 0 });
            throw new IOException();
        }
        var result = Scan(key => key switch
        {
            Run => [("Explicit", "explicit.exe"), ("Unknown", "unknown.exe")],
            UserFlags + "Run" => Partial(),
            _ => [],
        });
        var item = Assert.Single(result.Profile.Background.StartupItems);
        Assert.Equal("Explicit", item.Name);
        Assert.False(item.Enabled);
        Assert.Single(result.Profile.CollectorErrors);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CommonFolderFailure_DoesNotAbortUserInventoryOrProcessSampling(bool lookupFails)
    {
        bool sampled = false;
        var result = Scan(key => key switch
        {
            Machine => throw new System.Security.SecurityException(),
            Run => [("Notes", "notes.exe")],
            UserFlags + "StartupFolder" => [("PLAYER.LNK", new byte[] { 7, 0, 0, 0 })],
            _ => [],
        }, files: path => path == UserFolder ? [Path.Combine(path, "Player.lnk"), Path.Combine(path, "DESKTOP.INI")]
            : throw new UnauthorizedAccessException(),
            folder: f => f == Environment.SpecialFolder.Startup ? UserFolder : lookupFails ? throw new IOException() : CommonFolder,
            sampled: () => sampled = true);
        Assert.True(sampled);
        Assert.Equal(2, result.Profile.Background.StartupItems.Count);
        var player = result.Profile.Background.StartupItems.Single(x => x.Name == "Player");
        Assert.False(player.Enabled);
        Assert.Equal(UserFlags + "StartupFolder|Player.lnk", player.ApprovedKey);
        Assert.Single(result.Profile.CollectorErrors);
    }

    [Fact]
    public void MachineWideEntries_AreVisibleButNeverOfferedForDisabling()
    {
        var result = Scan(key => key switch
        {
            Machine => Many("Utility"),
            Machine32 => [("Legacy", "legacy.exe")],
            MachineFlags + "Run32" => [("Legacy", new byte[] { 3, 0, 0, 0 })],
            _ => [],
        }, files: path => path == CommonFolder ? [Path.Combine(path, "Shared.lnk")] : []);
        var items = result.Profile.Background.StartupItems;
        Assert.Equal(13, items.Count);
        Assert.False(items.Single(i => i.Name == "Legacy").Enabled);
        Assert.All(items, item => Assert.Null(item.ApprovedKey));
        Assert.Empty(StartupDisableFix.SelectableStartupItems(items));
        Assert.Empty(Assert.Single(result.Findings, f => f.Id == "STARTUP_HEAVY").FixIds);
        Assert.Empty(result.Profile.CollectorErrors);
    }

    [Fact]
    public void MixedInventory_OnlyUnambiguousUserRowsAreSuggested()
    {
        var result = Scan(key => key switch
        {
            Run => [("Known", "known.exe"), ("Player", "player.exe")],
            Machine => Many("Shared"),
            _ => [],
        }, files: path => path == UserFolder ? [Path.Combine(path, "player.lnk")] : []);
        var eligible = StartupDisableFix.SelectableStartupItems(result.Profile.Background.StartupItems);
        Assert.Equal("Known", Assert.Single(eligible).Name);
        var f = Assert.Single(result.Findings, x => x.Id == "STARTUP_HEAVY");
        Assert.Contains(FixIds.StartupDisable, f.FixIds);
        Assert.Contains("Known", f.Evidence);
        Assert.DoesNotContain(f.Evidence, e => e.Contains("Player", StringComparison.OrdinalIgnoreCase) || e.Contains("Shared"));
    }
}
