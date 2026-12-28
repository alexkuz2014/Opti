using Opti.Core.Fixes;
using Opti.Core.Json;
using Opti.Core.Network;
using Opti.Core.Strategy;
using Opti.ViewModels;
using Opti.Workflow;

namespace Opti.Tests;

public sealed class SettingsDraftTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-settings-draft-");
    private string Destination => Path.Combine(_dir.FullName, "settings.json");
    private ViewModelTests.FakeServices Services() => new(_dir.FullName, "laptop-optimus", _ => 8);
    public void Dispose() => _dir.Delete(recursive: true);

    [Fact]
    public async Task FailedSaveLeavesLivePlanGoalAndNetworkAlone_AndRetryPublishesTheRetainedDraft()
    {
        var svc = Services();
        var live = svc.Settings;
        live.NetworkCheckInAnalysis = false;
        live.ExcludedFixIds = [FixIds.DisplayMaxHz.ToLowerInvariant(), "OTHER_BUILD_FIX"];
        var main = new MainViewModel(svc);
        await main.Home.AnalyzeCommand.ExecuteAsync(null);
        var session = main.Session!;
        var form = main.SettingsPage;
        main.Navigate(form);
        var oldChecks = form.ActiveChecks;
        var before = OptiJson.Serialize(live);
        form.CheckForUpdates = true;
        form.NetworkCheckInAnalysis = true;
        form.NetworkTarget = "  example.test  ";
        form.DefaultGoal = form.Goals.Single(x => x.Goal == UserGoal.Streaming);
        form.ExcludedFixes.Single(x => x.Name == FixIds.DisplayMaxHz).IsChecked = false;
        form.MeasureRuns = 8;
        form.ObsConfigDir = " \"D:\\OBS\" ";
        form.RollbackWhenNoEffect = true;
        Assert.Equal(oldChecks, form.ActiveChecks);
        Assert.True(form.SaveCommand.CanExecute(null));

        // Файл нельзя опубликовать: место занято папкой. От прав доступа хоста тест не зависит.
        Directory.CreateDirectory(Destination);
        form.SaveCommand.Execute(null);

        Assert.Equal(before, OptiJson.Serialize(live));
        Assert.Same(live, svc.Workflow.Settings);
        Assert.DoesNotContain(main.RecommendedFixes(session), f => f.Id == FixIds.DisplayMaxHz);
        Assert.True(form.HasChanges);
        Assert.Equal(Palette.Bad, form.DraftTone);
        Assert.Contains("Не сохранено", form.DraftStatus);
        Assert.Equal(oldChecks, form.ActiveChecks);
        Assert.Equal(Palette.Bad, main.ToastColor);
        Assert.True(form.SaveCommand.CanExecute(null));
        Assert.True(form.DiscardCommand.CanExecute(null));
        main.Navigate(main.Home);
        Assert.Equal(UserGoal.Smoothness, main.SelectedGoal);
        main.Navigate(form);
        Assert.Equal(UserGoal.Streaming, form.DefaultGoal!.Goal);
        Assert.True(form.NetworkCheckInAnalysis);
        Assert.True(form.CheckForUpdates);
        Assert.Equal("  example.test  ", form.NetworkTarget);

        // Страница «Игра» могла сохранить свой выбор, пока правки ждали повторной попытки.
        live.PrepareCloseList = ["Editor"];
        live.ThrottleBackground = true;
        Directory.Move(Destination, Path.Combine(_dir.FullName, "blocker"));
        live.Save(Destination);
        Assert.False(OptiSettings.Load(Destination).NetworkCheckInAnalysis);
        form.SaveCommand.Execute(null);

        Assert.Equal(OptiJson.Serialize(live), OptiJson.Serialize(OptiSettings.Load(Destination)));
        Assert.True(live.ThrottleBackground);
        Assert.Equal("Editor", Assert.Single(live.PrepareCloseList));
        Assert.Equal("OTHER_BUILD_FIX", Assert.Single(live.ExcludedFixIds));
        Assert.True(live.RollbackWhenNoEffect);
        Assert.Equal(8, live.MeasureRuns);
        Assert.Equal(@"D:\OBS", live.ObsConfigDir);
        Assert.Equal("example.test", live.NetworkTarget);
        Assert.True(live.NetworkCheckInAnalysis);
        Assert.True(live.CheckForUpdates);
        Assert.Contains(main.RecommendedFixes(session), f => f.Id == FixIds.DisplayMaxHz);
        Assert.NotEqual(oldChecks, form.ActiveChecks);
        Assert.False(form.HasChanges);
        Assert.False(form.SaveCommand.CanExecute(null));
        Assert.False(form.DiscardCommand.CanExecute(null));
        main.Navigate(main.Home);
        Assert.Equal(UserGoal.Streaming, main.SelectedGoal);
        Assert.Equal(UserGoal.Smoothness, session.Goal);
        Assert.Empty(svc.Journal.GetAll());
        Assert.False(svc.Restarted);
    }

    [Fact]
    public void DiscardResetsOnlyDraftAndDoesNotCreateOrWriteAFile()
    {
        var svc = Services();
        svc.Settings.NetworkCheckInAnalysis = true;
        var form = new MainViewModel(svc).SettingsPage;
        var display = form.ExcludedFixes.Single(x => x.Name == FixIds.DisplayMaxHz);
        Assert.False(form.HasChanges);
        Assert.False(form.SaveCommand.CanExecute(null));
        display.IsChecked = true;
        Assert.True(form.HasChanges);
        display.IsChecked = false;
        Assert.False(form.HasChanges);

        display.IsChecked = true;
        form.NetworkCheckInAnalysis = false;
        form.NetworkTarget = "draft.test";
        form.MeasureDurationText = "";
        Assert.True(form.DiscardCommand.CanExecute(null));
        Assert.False(form.SaveCommand.CanExecute(null));
        form.DiscardCommand.Execute(null);
        Assert.False(display.IsChecked);
        Assert.True(form.NetworkCheckInAnalysis);
        Assert.Equal(svc.Settings.NetworkTarget, form.NetworkTarget);
        Assert.Equal(svc.Settings.MeasureDurationSec, form.MeasureDuration);
        Assert.False(form.HasChanges);
        Assert.False(form.DiscardCommand.CanExecute(null));
        Assert.False(File.Exists(Destination));
    }

    [Theory]
    [InlineData("synthetic", "", "3D-тест")]
    [InlineData("duration", "1,5", "Запись в игре")]
    [InlineData("warmup", "2147483648", "Прогрев в игре")]
    public void InvalidFieldBlocksEntireSaveUntilCorrected(string field, string input, string hint)
    {
        var svc = Services();
        svc.Settings.NetworkCheckInAnalysis = true;
        var form = new MainViewModel(svc).SettingsPage;
        form.NetworkCheckInAnalysis = false;
        if (field == "synthetic") form.SyntheticDurationText = input;
        if (field == "duration") form.MeasureDurationText = input;
        if (field == "warmup") form.MeasureWarmupText = input;

        Assert.Contains(hint, form.MeasurementTime);
        Assert.Contains(hint, form.DraftStatus);
        Assert.False(form.SaveCommand.CanExecute(null));
        form.SaveCommand.Execute(null);
        Assert.True(svc.Settings.NetworkCheckInAnalysis);
        Assert.False(File.Exists(Destination));
        form.MeasureWarmupText = "0";
        form.MeasureDurationText = "42";
        form.SyntheticDurationText = "31";
        Assert.True(form.SaveCommand.CanExecute(null));
        form.SaveCommand.Execute(null);
        var saved = OptiSettings.Load(Destination);
        Assert.False(saved.NetworkCheckInAnalysis);
        Assert.Equal(0, saved.MeasureWarmupSec);
        Assert.Equal(42, saved.MeasureDurationSec);
        Assert.Equal(31, saved.SyntheticDurationSec);
        Assert.False(form.HasChanges);
    }

    [Fact]
    public async Task ManualUpdateIsIndependentOfDraftAndCommittedNetworkSettings()
    {
        var svc = Services();
        svc.Settings.NetworkCheckInAnalysis = true;
        var main = new MainViewModel(svc);
        var form = main.SettingsPage;
        var active = form.ActiveChecks;
        form.NetworkCheckInAnalysis = false;
        form.CheckForUpdates = true;
        await form.CheckUpdatesCommand.ExecuteAsync(null);
        Assert.Contains("9.9.9", form.UpdateStatus);
        Assert.Empty(svc.Opened);
        Assert.False(svc.Settings.CheckForUpdates);
        Assert.True(svc.Settings.NetworkCheckInAnalysis);
        Assert.True(form.HasChanges);
        Assert.Equal(active, form.ActiveChecks);
        Assert.False(File.Exists(Destination));
        Assert.All(ServiceTargets.All, target => Assert.Contains(target.Name, form.ServiceChecks));
        form.CheckForUpdates = false;
        form.SaveCommand.Execute(null);
        Assert.False(svc.Settings.CheckForUpdates);
        Assert.False(svc.Settings.NetworkCheckInAnalysis);
        Assert.Contains("сетевые тесты выключены", form.ActiveChecks);
        Assert.Contains("при запуске выключен", form.ActiveChecks);
    }

    [Fact]
    public void DevelopmentBuildPreservesHiddenStartupSettingAndDoesNotOfferAnUpdateCheck()
    {
        var svc = Services();
        svc.AppVersion = "1.2.3-dev.4";
        svc.Settings.CheckForUpdates = true;
        var form = new MainViewModel(svc).SettingsPage;
        form.CheckForUpdates = false;
        Assert.False(form.HasChanges);
        Assert.False(form.CheckUpdatesCommand.CanExecute(null));
        Assert.DoesNotContain("обновлений", form.ActiveChecks);
        form.MeasureWarmup = 15;
        form.SaveCommand.Execute(null);
        Assert.True(svc.Settings.CheckForUpdates);
        Assert.True(OptiSettings.Load(Destination).CheckForUpdates);
    }
}
