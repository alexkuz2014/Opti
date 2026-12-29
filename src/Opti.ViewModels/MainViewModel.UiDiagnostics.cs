using Opti.Workflow.Dev;

namespace Opti.ViewModels;

public sealed partial class MainViewModel
{
    // Ordinary Opti has no reporting/snapshot invocation. No raw UI text reaches DEV.
    internal void RecordUiIssue(DevUiIssueCode code, DevUiRoute target = DevUiRoute.Unknown)
    {
#if DEV
        DevCompletion.UiIssue(Services, RouteOf(CurrentPage), code, target);
#endif
    }

    internal DevUiRoute NavigationRoute(NavItem item) => Nav.IndexOf(item) switch
    {
        0 => DevUiRoute.Home, 1 => DevUiRoute.Analysis, 2 => DevUiRoute.Strategy, 3 => DevUiRoute.Compare,
        4 => DevUiRoute.Drivers, 5 => DevUiRoute.Tweaks, 6 => DevUiRoute.Game, 7 => DevUiRoute.Stutter,
        8 => DevUiRoute.Cleanup, 9 => DevUiRoute.Software, 10 => DevUiRoute.Resources,
        11 => DevUiRoute.History, 12 => DevUiRoute.Settings, _ => DevUiRoute.Unknown,
    };

#if DEV
    private static DevUiRoute RouteOf(PageViewModel? page) => page switch
    {
        HomeViewModel => DevUiRoute.Home, AnalysisViewModel => DevUiRoute.Analysis,
        StrategyViewModel => DevUiRoute.Strategy, CompareViewModel => DevUiRoute.Compare,
        DriversViewModel => DevUiRoute.Drivers, TweaksViewModel => DevUiRoute.Tweaks,
        GameViewModel => DevUiRoute.Game, StutterViewModel => DevUiRoute.Stutter,
        CleanupViewModel => DevUiRoute.Cleanup, SoftwareViewModel => DevUiRoute.Software,
        ResourcesViewModel => DevUiRoute.Resources, HistoryViewModel => DevUiRoute.History,
        SettingsViewModel => DevUiRoute.Settings, MeasureViewModel => DevUiRoute.Measure, ApplyViewModel => DevUiRoute.Apply,
        AutoSetupViewModel => DevUiRoute.AutoSetup, WindowsSetupViewModel => DevUiRoute.WindowsSetup,
        MaxRunViewModel => DevUiRoute.MaxRun, _ => DevUiRoute.Unknown,
    };
#endif
}
