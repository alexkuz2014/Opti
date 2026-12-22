using Opti.Core.Strategy;
using Opti.ViewModels;
using Opti.Workflow;

namespace Opti.Tests;

public sealed class SettingsScopeTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-settings-");
    public void Dispose() => _dir.Delete(true);

    [Fact]
    public void GoalsMatchHomeAndSaveDoesNotOptIntoOtherActions()
    {
        var svc = new ViewModelTests.FakeServices(_dir.FullName, "desktop-rtx", _ => 8);
        var main = new MainViewModel(svc);
        var settings = main.SettingsPage;
        Assert.Equal(main.Home.Goals, settings.Goals.Take(main.Home.Goals.Count));
        Assert.Equal(Enum.GetValues<UserGoal>().Length, settings.Goals.Select(g => g.Goal).Distinct().Count());
        settings.DefaultGoal = settings.Goals.Single(g => g.Goal == UserGoal.Streaming);
        settings.SaveCommand.Execute(null);

        var path = Path.Combine(_dir.FullName, "settings.json");
        Assert.Equal(UserGoal.Streaming, OptiSettings.Load(path).DefaultGoal);
        var json = File.ReadAllText(path);
        foreach (var key in new[] { "MaxIncludeDrivers", "AutoCleanup", "AutoReboot" })
            Assert.DoesNotContain(key, json, StringComparison.OrdinalIgnoreCase);
        Assert.False(svc.Restarted);
        Assert.Empty(svc.Journal.GetAll());
    }

    [Fact]
    public void TimeCoversBothStagesAndUsesTheSameBoundsAsSave()
    {
        var svc = new ViewModelTests.FakeServices(_dir.FullName, "desktop-rtx", _ => 8);
        var settings = new MainViewModel(svc).SettingsPage;
        Assert.Contains("2 мин 20 с", settings.MeasurementTime);  // 4 × (30 + 5)
        Assert.Contains("5 мин", settings.MeasurementTime);       // 4 × (60 + 10 + 5)
        Assert.False(settings.SingleRun);
        settings.MeasureRuns = 1;
        settings.SyntheticDuration = int.MaxValue;
        settings.MeasureDuration = 1;
        settings.MeasureWarmup = -1;
        Assert.True(settings.SingleRun);
        var preview = settings.MeasurementTime;
        Assert.Contains("10 мин 10 с", preview);
        Assert.Contains("30 с", preview);
        settings.SaveCommand.Execute(null);
        Assert.Equal(preview, settings.MeasurementTime);
    }

    [Theory]
    [InlineData("0.2.0-dev.1", false)]
    [InlineData("1.11.0-beta", true)]
    [InlineData("1.11.0", true)]
    public async Task ManualUpdateActions_RespectBuildChannelAndNeverEnableStartupChecks(string version, bool enabled)
    {
        var svc = new ViewModelTests.FakeServices(_dir.FullName, "desktop-rtx", _ => 8) { AppVersion = version };
        var main = new MainViewModel(svc);
        var settings = main.SettingsPage;
        Assert.Equal(enabled, settings.CheckUpdatesCommand.CanExecute(null));
        Assert.Equal(enabled, settings.OpenReleasesCommand.CanExecute(null));
        await settings.CheckUpdatesCommand.ExecuteAsync(null);
        Assert.Equal(enabled, main.UpdateUrl is not null);
        Assert.Empty(svc.Opened);
        settings.OpenReleasesCommand.Execute(null);
        if (enabled) Assert.Equal(AppInfo.ReleasesUrl, Assert.Single(svc.Opened));
        else Assert.Empty(svc.Opened);
        Assert.False(svc.Settings.CheckForUpdates);
    }
}
