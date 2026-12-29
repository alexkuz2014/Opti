using Opti.Core.Fixes;
using Opti.Core.Registry;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.ViewModels;

namespace Opti.Tests;

public sealed class HomeDriftEvidenceTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("opti-home-drift-evidence-");
    public void Dispose() => _root.Delete(recursive: true);

    [Fact]
    public void UnreadableSettingShowsUncertaintyWithoutRestoreAction()
    {
        var services = new ViewModelTests.FakeServices(_root.FullName, "desktop-rtx", _ => 8);
        var main = new MainViewModel(services);
        services.Journal.Append(new ChangeRecord
        {
            SessionId = "fixture", FixId = FixIds.PowerSchemePerf, Type = ChangeType.PowerSetting,
            Target = "unreadable-power-state", Before = StateValue.Str("original"), After = StateValue.Str("applied"),
        });

        main.Home.CheckDrift();

        Assert.Contains("Не удалось проверить настроек: 1", main.Home.DriftText);
        Assert.False(main.Home.HasDriftChanges);
        Assert.False(main.Home.RestoreDriftCommand.CanExecute(null));
        main.Home.RestoreDriftCommand.Execute(null);
        Assert.Single(services.Journal.GetAll());
    }

    [Fact]
    public void GlobalPowerPolicyDriftShowsManualReviewWithoutGenericRestore()
    {
        var services = new ViewModelTests.FakeServices(_root.FullName, "desktop-rtx", _ => 8);
        var main = new MainViewModel(services);
        string target = Targets.Reg(PowerThrottlingOffFix.Key, "PowerThrottlingOff");
        services.Journal.Append(new ChangeRecord
        {
            SessionId = "fixture", FixId = new PowerThrottlingOffFix().Id, Type = ChangeType.Registry,
            Target = target, Before = StateValue.Missing, After = StateValue.DWord(1),
        });
        services.Map[ChangeType.Registry].Seed(target, StateValue.DWord(0));

        main.Home.CheckDrift();

        Assert.Contains("ручная проверка политики питания", main.Home.DriftText);
        Assert.False(main.Home.HasDriftChanges);
        Assert.False(main.Home.RestoreDriftCommand.CanExecute(null));
        main.Home.RestoreDriftCommand.Execute(null);
        Assert.Equal(StateValue.DWord(0), services.Map[ChangeType.Registry].Read(target));
        Assert.Single(services.Journal.GetAll());
    }

    [Fact]
    public void ObsCompatibilityFlagReturnRequiresManualReview()
    {
        var services = new ViewModelTests.FakeServices(_root.FullName, "desktop-rtx", _ => 8);
        var main = new MainViewModel(services);
        string target = Targets.Reg(ObsNoAdminFix.LayersKeyHkcu, @"C:\Video\Studio\bin\64bit\obs64.exe");
        var current = StateValue.Str("~ WIN8RTM RUNASADMIN");
        services.Journal.Append(new ChangeRecord
        {
            SessionId = "fixture", FixId = FixIds.ObsNoAdmin, Type = ChangeType.Registry,
            Target = target, Before = StateValue.Str("~ RUNASADMIN"), After = StateValue.Missing,
        });
        services.Map[ChangeType.Registry].Seed(target, current);

        main.Home.CheckDrift();

        Assert.Contains("ручная проверка совместимости OBS", main.Home.DriftText);
        Assert.False(main.Home.HasDriftChanges);
        Assert.False(main.Home.RestoreDriftCommand.CanExecute(null));
        main.Home.RestoreDriftCommand.Execute(null);
        Assert.Equal(current, services.Map[ChangeType.Registry].Read(target));
        Assert.Single(services.Journal.GetAll());
    }

    [Fact]
    public void BootSettingsReviewIsVisibleWithoutOfferingAGenericRestore()
    {
        var services = new ViewModelTests.FakeServices(_root.FullName, "desktop-rtx", _ => 8);
        var main = new MainViewModel(services);
        string target = Targets.Bcd("numproc");
        var current = StateValue.Str("4");
        services.Journal.Append(new ChangeRecord
        {
            SessionId = "fixture", FixId = FixIds.BcdBootLimitsReset, Type = ChangeType.Bcd,
            Target = target, Before = StateValue.Str("2"), After = StateValue.Missing,
        });
        services.Map[ChangeType.Bcd].Seed(target, current);
        main.Home.CheckDrift();

        Assert.Contains("ручная проверка параметров загрузки (BCD): 1", main.Home.DriftText);
        Assert.False(main.Home.HasDriftChanges);
        Assert.False(main.Home.RestoreDriftCommand.CanExecute(null));
        main.Home.RestoreDriftCommand.Execute(null);
        Assert.Equal(current, services.Map[ChangeType.Bcd].Read(target));
        Assert.Single(services.Journal.GetAll());
    }

    [Fact]
    public void ExplicitMpoOverrideRemainsVisibleWithoutBeingRemoved()
    {
        var services = new ViewModelTests.FakeServices(_root.FullName, "desktop-rtx", _ => 8);
        var main = new MainViewModel(services);
        string target = Targets.Reg(MpoResetFix.Key, "OverlayTestMode");
        var current = StateValue.DWord(7);
        services.Journal.Append(new ChangeRecord
        {
            SessionId = "fixture", FixId = FixIds.MpoReset, Type = ChangeType.Registry,
            Target = target, Before = StateValue.DWord(5), After = StateValue.Missing,
        });
        services.Map[ChangeType.Registry].Seed(target, current);
        main.Home.CheckDrift();

        Assert.Contains("ручная проверка графического параметра MPO: 1", main.Home.DriftText);
        Assert.False(main.Home.HasDriftChanges);
        Assert.False(main.Home.RestoreDriftCommand.CanExecute(null));
        main.Home.RestoreDriftCommand.Execute(null);
        Assert.Equal(current, services.Map[ChangeType.Registry].Read(target));
        Assert.Single(services.Journal.GetAll());
    }

    [Fact]
    public void ChangedPageFileAndRegistryBaselineAreNeutralAndNeverOfferGenericRestore()
    {
        var services = new ViewModelTests.FakeServices(_root.FullName, "desktop-rtx", _ => 8);
        var main = new MainViewModel(services);
        string pagefile = Targets.Reg(PageFileAutoFix.Key, "PagingFiles");
        var custom = new StateValue(true, "MultiString", @"X:\fixture-pagefile.sys 2048 4096");
        var rule = RegistryAuditCatalog.Find("LARGE_SYSTEM_CACHE")!;
        string registry = Targets.Reg(rule.Key, rule.ValueName);
        services.Journal.Append(new ChangeRecord
        {
            SessionId = "fixture", FixId = FixIds.PageFileAuto, Type = ChangeType.Registry,
            Target = pagefile, Before = new StateValue(true, "MultiString", ""),
            After = new StateValue(true, "MultiString", @"?:\pagefile.sys"),
        });
        services.Journal.Append(new ChangeRecord
        {
            SessionId = "fixture", FixId = FixIds.RegistryPerfDefaults, Type = ChangeType.Registry,
            Target = registry, Before = StateValue.DWord(1), After = StateValue.DWord(0),
        });
        var backend = services.Map[ChangeType.Registry];
        backend.Seed(pagefile, custom);
        backend.Seed(registry, StateValue.DWord(1));

        main.Home.CheckDrift();

        Assert.Contains("отличаются от записанных Opti: 2", main.Home.DriftText);
        Assert.Contains("Текущие значения оставлены без изменений", main.Home.DriftText);
        Assert.Equal(Palette.Neutral, main.Home.DriftTone);
        Assert.Equal("\uE946", main.Home.DriftIcon);
        Assert.False(main.Home.HasDriftChanges);
        Assert.False(main.Home.RestoreDriftCommand.CanExecute(null));
        main.Home.RestoreDriftCommand.Execute(null);
        Assert.Equal(custom, backend.Read(pagefile));
        Assert.Equal(StateValue.DWord(1), backend.Read(registry));
        Assert.Empty(backend.Writes);
        Assert.Equal(2, services.Journal.GetAll().Count);

        // Отдельное неизвестное состояние сохраняет прежний предупреждающий тон.
        services.Journal.Append(new ChangeRecord
        {
            SessionId = "fixture", FixId = FixIds.PowerSchemePerf, Type = ChangeType.PowerSetting,
            Target = "unreadable-power-state", Before = StateValue.Str("original"), After = StateValue.Str("applied"),
        });
        main.Home.CheckDrift();
        Assert.Contains("отличаются от записанных Opti: 2", main.Home.DriftText);
        Assert.Contains("Не удалось проверить настроек: 1", main.Home.DriftText);
        Assert.Equal(Palette.Warn, main.Home.DriftTone);
        Assert.False(main.Home.HasDriftChanges);
        Assert.Empty(backend.Writes);
    }

    [Fact]
    public void AppGpuPreferenceReviewPreservesNewChoiceAndOtherFlags()
    {
        var services = new ViewModelTests.FakeServices(_root.FullName, "desktop-rtx", _ => 8);
        var main = new MainViewModel(services);
        string target = Targets.Reg(GpuPreferenceDgpuFix.Key, @"D:\Games\Example\Game.exe");
        var current = StateValue.Str("GpuPreference=1;AutoHDREnable=1;");
        services.Journal.Append(new ChangeRecord
        {
            SessionId = "fixture", FixId = FixIds.GpuPrefDgpu, Type = ChangeType.Registry,
            Target = target, Before = StateValue.Missing, After = StateValue.Str("GpuPreference=2;"),
        });
        services.Map[ChangeType.Registry].Seed(target, current);
        main.Home.CheckDrift();

        Assert.Contains("ручная проверка выбора GPU для приложений: 1", main.Home.DriftText);
        Assert.False(main.Home.HasDriftChanges);
        Assert.False(main.Home.RestoreDriftCommand.CanExecute(null));
        main.Home.RestoreDriftCommand.Execute(null);
        Assert.Equal(current, services.Map[ChangeType.Registry].Read(target));
        Assert.Single(services.Journal.GetAll());
    }

    [Theory]
    [InlineData("55", false)]
    [InlineData("220", true)]
    public void MenuDelayDifferencesStayManualAndShorterChoicesStayNeutral(string value, bool review)
    {
        var services = new ViewModelTests.FakeServices(_root.FullName, "desktop-rtx", _ => 8);
        var main = new MainViewModel(services);
        var menu = Opti.Core.Tweaks.TweakCatalog.Find("FAST_MENUS")!.Values.Single();
        string target = Targets.Reg(menu.Key, menu.Name);
        var current = StateValue.Str(value);
        services.Journal.Append(new ChangeRecord
        {
            SessionId = "fixture", FixId = "TWEAK_FAST_MENUS", Type = ChangeType.Registry,
            Target = target, Before = StateValue.Str("400"), After = StateValue.Str("100"),
        });
        services.Map[ChangeType.Registry].Seed(target, current);
        main.Home.CheckDrift();

        if (review) Assert.Contains("ручная проверка задержки меню Windows: 1", main.Home.DriftText);
        else Assert.Null(main.Home.DriftText);
        Assert.False(main.Home.HasDriftChanges);
        Assert.False(main.Home.RestoreDriftCommand.CanExecute(null));
        main.Home.RestoreDriftCommand.Execute(null);
        Assert.Equal(current, services.Map[ChangeType.Registry].Read(target));
        Assert.Single(services.Journal.GetAll());
    }

    [Fact]
    public void LaterMinimizeChoiceIsReportedWithoutBeingReplaced()
    {
        var services = new ViewModelTests.FakeServices(_root.FullName, "desktop-rtx", _ => 8);
        var main = new MainViewModel(services);
        var value = Opti.Core.Tweaks.TweakCatalog.Find("INSTANT_MINIMIZE")!.Values.Single();
        string target = Targets.Reg(value.Key, value.Name);
        var current = StateValue.Str("1");
        services.Journal.Append(new ChangeRecord
        {
            SessionId = "fixture", FixId = "TWEAK_INSTANT_MINIMIZE", Type = ChangeType.Registry,
            Target = target, Before = StateValue.Missing, After = StateValue.Str("0"),
        });
        services.Map[ChangeType.Registry].Seed(target, current);
        main.Home.CheckDrift();

        Assert.Contains("ручная проверка анимации сворачивания: 1", main.Home.DriftText);
        Assert.False(main.Home.HasDriftChanges);
        Assert.False(main.Home.RestoreDriftCommand.CanExecute(null));
        main.Home.RestoreDriftCommand.Execute(null);
        Assert.Equal(current, services.Map[ChangeType.Registry].Read(target));
        Assert.Single(services.Journal.GetAll());
    }

    [Fact]
    public void LaterTaskViewChoiceIsKeptSeparateFromRestorableChanges()
    {
        var services = new ViewModelTests.FakeServices(_root.FullName, "desktop-rtx", _ => 8);
        var main = new MainViewModel(services);
        var value = Opti.Core.Tweaks.TweakCatalog.Find("NO_TASKVIEW_BUTTON")!.Values.Single();
        string target = Targets.Reg(value.Key, value.Name);
        var current = StateValue.DWord(1);
        services.Journal.Append(new ChangeRecord
        {
            SessionId = "fixture", FixId = "TWEAK_NO_TASKVIEW_BUTTON", Type = ChangeType.Registry,
            Target = target, Before = StateValue.Missing, After = StateValue.DWord(0),
        });
        services.Map[ChangeType.Registry].Seed(target, current);
        main.Home.CheckDrift();

        Assert.Contains("ручная проверка кнопки представления задач: 1", main.Home.DriftText);
        Assert.False(main.Home.HasDriftChanges);
        Assert.False(main.Home.RestoreDriftCommand.CanExecute(null));
        main.Home.RestoreDriftCommand.Execute(null);
        Assert.Equal(current, services.Map[ChangeType.Registry].Read(target));
        Assert.Single(services.Journal.GetAll());
    }

    [Fact]
    public void QuickAccessOverviewReportsOnlyTheSettingActuallyOwnedByOpti()
    {
        var services = new ViewModelTests.FakeServices(_root.FullName, "desktop-rtx", _ => 8);
        var main = new MainViewModel(services);
        var pair = Opti.Core.Tweaks.TweakCatalog.Find("NO_RECENT_IN_QUICK_ACCESS")!.Values;
        var recent = pair.Single(v => v.Name == "ShowRecent");
        var frequent = pair.Single(v => v.Name == "ShowFrequent");
        string target = Targets.Reg(recent.Key, recent.Name), sibling = Targets.Reg(frequent.Key, frequent.Name);
        var current = StateValue.DWord(1);
        services.Journal.Append(new ChangeRecord
        {
            SessionId = "fixture", FixId = "TWEAK_NO_RECENT_IN_QUICK_ACCESS", Type = ChangeType.Registry,
            Target = target, Before = StateValue.Missing, After = StateValue.DWord(0),
        });
        services.Map[ChangeType.Registry].Seed(target, current);
        services.Map[ChangeType.Registry].Seed(sibling, current);
        main.Home.CheckDrift();

        Assert.Contains("ручная проверка настроек быстрого доступа Проводника: 1", main.Home.DriftText);
        Assert.False(main.Home.HasDriftChanges);
        Assert.False(main.Home.RestoreDriftCommand.CanExecute(null));
        main.Home.RestoreDriftCommand.Execute(null);
        Assert.Equal(current, services.Map[ChangeType.Registry].Read(target));
        Assert.Equal(current, services.Map[ChangeType.Registry].Read(sibling));
        Assert.Single(services.Journal.GetAll());
    }

    [Fact]
    public void FullPathChangeHasReviewNoticeButCannotBeGenericallyReenabled()
    {
        var services = new ViewModelTests.FakeServices(_root.FullName, "desktop-rtx", _ => 8);
        var main = new MainViewModel(services);
        var value = Opti.Core.Tweaks.TweakCatalog.Find("EXPLORER_FULL_PATH")!.Values.Single();
        string target = Targets.Reg(value.Key, value.Name);
        var current = StateValue.DWord(0);
        services.Journal.Append(new ChangeRecord
        {
            SessionId = "fixture", FixId = "TWEAK_EXPLORER_FULL_PATH", Type = ChangeType.Registry,
            Target = target, Before = StateValue.Missing, After = StateValue.DWord(1),
        });
        services.Map[ChangeType.Registry].Seed(target, current);
        main.Home.CheckDrift();

        Assert.Contains("ручная проверка показа полного пути Проводника: 1", main.Home.DriftText);
        Assert.Contains("имена папок могут быть видны", main.Home.DriftText);
        Assert.False(main.Home.HasDriftChanges);
        Assert.False(main.Home.RestoreDriftCommand.CanExecute(null));
        main.Home.RestoreDriftCommand.Execute(null);
        Assert.Equal(current, services.Map[ChangeType.Registry].Read(target));
        Assert.Single(services.Journal.GetAll());
    }

    [Fact]
    public void ConfirmedDriftRemainsSeparateFromUnreadableState()
    {
        var services = new ViewModelTests.FakeServices(_root.FullName, "desktop-rtx", _ => 8);
        var main = new MainViewModel(services);
        services.Journal.Append(new ChangeRecord
        {
            SessionId = "fixture", FixId = FixIds.PowerSchemePerf, Type = ChangeType.PowerSetting,
            Target = "unreadable-power-state", Before = StateValue.Str("original"), After = StateValue.Str("applied"),
        });
        services.Journal.Append(new ChangeRecord
        {
            SessionId = "fixture", FixId = FixIds.GameModeOn, Type = ChangeType.Registry,
            Target = "known-game-state", Before = StateValue.DWord(0), After = StateValue.DWord(1),
        });
        services.Map[ChangeType.Registry].Seed("known-game-state", StateValue.DWord(2));

        main.Home.CheckDrift();

        Assert.Contains("Подтверждённых отклонений: 1", main.Home.DriftText);
        Assert.Contains("Не удалось проверить настроек: 1", main.Home.DriftText);
        Assert.True(main.Home.HasDriftChanges);
        Assert.True(main.Home.RestoreDriftCommand.CanExecute(null));
    }
}
