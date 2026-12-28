using Opti.Core.Strategy;
using Opti.Workflow;

namespace Opti.Tests;

public sealed class SettingsPersistenceTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-persistence-");
    private string Destination => Path.Combine(_dir.FullName, "settings.json");
    public void Dispose() => _dir.Delete(recursive: true);

    [Fact]
    public void MissingSettings_LoadDefaultsWithoutCreatingFolders()
    {
        var settings = OptiSettings.Load(Path.Combine(_dir.FullName, "missing", "settings.json"));

        Assert.Equal(UserGoal.Smoothness, settings.DefaultGoal);
        Assert.Equal(3, settings.MeasureRuns);
        Assert.False(settings.NetworkCheckInAnalysis);
        Assert.False(new OptiSettings().NetworkCheckInAnalysis);
        Assert.False(settings.MaxIncludeDrivers);
        Assert.Empty(_dir.GetFileSystemInfos());
    }

    [Theory]
    [InlineData("{\"measureRuns\":5,")]
    [InlineData("null")]
    public void BrokenSettings_LoadDefaultsWithoutRepairingTheFileOnStartup(string raw)
    {
        File.WriteAllText(Destination, raw);
        var settings = OptiSettings.Load(Destination);

        Assert.Equal(3, settings.MeasureRuns);
        Assert.False(settings.NetworkCheckInAnalysis);
        Assert.Equal(raw, File.ReadAllText(Destination));
        Assert.Single(_dir.GetFileSystemInfos());
    }

    [Fact]
    public void LegacySettingsWithoutNetworkChoiceStayOfflineWithoutRewritingFile()
    {
        const string raw = """{"networkTarget":"settings-fixture.invalid","measureRuns":8,"checkForUpdates":false}""";
        File.WriteAllText(Destination, raw);

        var settings = OptiSettings.Load(Destination);

        Assert.False(settings.NetworkCheckInAnalysis);
        Assert.Equal("settings-fixture.invalid", settings.NetworkTarget);
        Assert.Equal(8, settings.MeasureRuns);
        Assert.False(settings.CheckForUpdates);
        Assert.Equal(raw, File.ReadAllText(Destination));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PersistedNetworkChoiceIsPreservedAcrossLoadAndSave(bool enabled)
    {
        string raw = enabled
            ? """{"networkTarget":"settings-fixture.invalid","networkCheckInAnalysis":true}"""
            : """{"networkTarget":"settings-fixture.invalid","networkCheckInAnalysis":false}""";
        File.WriteAllText(Destination, raw);

        var settings = OptiSettings.Load(Destination);
        Assert.Equal(enabled, settings.NetworkCheckInAnalysis);
        Assert.Equal(raw, File.ReadAllText(Destination));

        settings.Save(Destination);
        var reloaded = OptiSettings.Load(Destination);
        Assert.Equal(enabled, reloaded.NetworkCheckInAnalysis);
        Assert.Equal("settings-fixture.invalid", reloaded.NetworkTarget);
    }

    [Fact]
    public void LegacyNullTargetStillPreventsNetworkChecks()
    {
        const string raw = """{"networkTarget":null,"networkCheckInAnalysis":true}""";
        File.WriteAllText(Destination, raw);

        var settings = OptiSettings.Load(Destination);

        Assert.False(settings.NetworkCheckInAnalysis);
        Assert.Equal(new OptiSettings().NetworkTarget, settings.NetworkTarget);
        Assert.Equal(raw, File.ReadAllText(Destination));
    }

    [Fact]
    public void ExplicitNulls_DoNotDiscardPreferencesOrStartNetworkChecks()
    {
        const string raw = """
            { "excludedFixIds": null, "prepareCloseList": null, "networkTarget": null,
              "measureRuns": 7, "defaultGoal": "Streaming", "checkForUpdates": false,
              "maxIncludeDrivers": true }
            """;
        File.WriteAllText(Destination, raw);

        var settings = OptiSettings.Load(Destination);

        Assert.Empty(settings.ExcludedFixIds);
        Assert.Empty(settings.PrepareCloseList);
        Assert.Equal(new OptiSettings().NetworkTarget, settings.NetworkTarget);
        Assert.False(settings.NetworkCheckInAnalysis);
        Assert.Equal(7, settings.MeasureRuns);
        Assert.Equal(UserGoal.Streaming, settings.DefaultGoal);
        Assert.False(settings.CheckForUpdates);
        Assert.False(settings.MaxIncludeDrivers);
        Assert.Equal(raw, File.ReadAllText(Destination));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Save_NeverTruncatesAnOpenSnapshot(bool allowReplacement)
    {
        const string old = """{"measureRuns":7,"maxIncludeDrivers":true}""";
        File.WriteAllText(Destination, old);
        File.WriteAllText(Destination + ".tmp", "unrelated");
        var sharing = allowReplacement ? FileShare.ReadWrite | FileShare.Delete : FileShare.ReadWrite;
        using var original = File.Open(Destination, FileMode.Open, FileAccess.Read, sharing);
        var settings = OptiSettings.Load(Destination);
        settings.MeasureRuns = 4;
        settings.ObsConfigDir = @"D:\Мои настройки";
        settings.ExcludedFixIds.Add("HAGS_AB");
        settings.NetworkCheckInAnalysis = false;

        var error = Record.Exception(() => settings.Save(Destination));

        using var previous = new StreamReader(original);
        Assert.Equal(old, previous.ReadToEnd());
        Assert.Equal("unrelated", File.ReadAllText(Destination + ".tmp"));
        Assert.Equal(2, _dir.GetFileSystemInfos().Length);
        if (OperatingSystem.IsWindows() && !allowReplacement)
        {
            // Без FileShare.Delete Windows разрешает запись, но запрещает замену файла.
            Assert.True(error is IOException or UnauthorizedAccessException);
            Assert.Equal(old, File.ReadAllText(Destination));
            return;
        }

        Assert.Null(error);
        var loaded = OptiSettings.Load(Destination);
        Assert.Equal(4, loaded.MeasureRuns);
        Assert.Equal(settings.ObsConfigDir, loaded.ObsConfigDir);
        Assert.Equal("HAGS_AB", Assert.Single(loaded.ExcludedFixIds));
        Assert.False(loaded.NetworkCheckInAnalysis);
        Assert.DoesNotContain("maxIncludeDrivers", File.ReadAllText(Destination), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FailedPublish_ReportsFailureAndRemovesOnlyItsOwnStagingFile()
    {
        Directory.CreateDirectory(Destination);
        var sentinel = Path.Combine(Destination, "keep.txt");
        File.WriteAllText(sentinel, "keep");

        var error = Record.Exception(() => new OptiSettings().Save(Destination));

        Assert.True(error is IOException or UnauthorizedAccessException);
        Assert.Equal("keep", File.ReadAllText(sentinel));
        Assert.Single(_dir.GetFileSystemInfos());
    }
}
