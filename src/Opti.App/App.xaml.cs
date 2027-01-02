using System.Windows;
using System.Windows.Media;
using System.Windows.Interop;
using System.Windows.Threading;
using Opti.App.Services;
using Opti.Fixes.Backends;
using Opti.ViewModels;
using Opti.Workflow;

namespace Opti.App;

public partial class App : Application
{
    private WindowsAppServices? _services;
    private MainViewModel? _vm;
    private GuiInstanceGuard? _guiInstance;
    private WindowPowerNotifications? _powerNotifications;
    private OwnedGamePollingTimer? _gamePolling;
#if DEV
    private DevShareSession? _devShare;
#endif

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // Package smoke must not construct real backends, restore sessions, write logs, or start timers.
        if (e.Args.Length > 0 && e.Args[0] == "--smoke-ui")
        {
            Shutdown(e.Args.Length == 1 ? SmokeUi() : 2);
            return;
        }
        // Fixture-free package smoke: no hardware, settings, profile, services or caller-supplied path.
        if (e.Args.Length > 0 && e.Args[0] == "--smoke-dev-report")
        {
#if DEV
            var smoke = e.Args.Length == 1 ? DevShareSession.Create(Environment.ProcessPath) : null;
            smoke?.Startup();
            Shutdown(smoke?.Saved == true ? 0 : 2);
#else
            Shutdown(2);
#endif
            return;
        }

        DispatcherUnhandledException += OnUnhandled;
        try
        {
            _guiInstance = GuiInstanceGuard.TryOpen(OptiPaths.DataDir);
            if (_guiInstance is null)
            {
                MessageBox.Show("Opti с этой папкой данных уже открыт в текущем сеансе. Переключитесь на существующее окно.",
                    "Opti", MessageBoxButton.OK, MessageBoxImage.Information);
                Shutdown(0);
                return;
            }
#if DEV
            _devShare = DevShareSession.Create(Environment.ProcessPath);
            _devShare?.Startup();
#endif
            _services = new WindowsAppServices();
#if DEV
            _services.DevShare = _devShare;
#endif
        }
        catch (Exception ex)
        {
#if DEV
            _ = ex;
            _devShare?.StartupFailed();
            MessageBox.Show("Не удалось запустить Opti DEV. В отчёте используется только общая категория ошибки.\n"
                + (_devShare?.StatusText ?? "Отчёт DEV недоступен."),
                "Opti DEV", MessageBoxButton.OK, MessageBoxImage.Error);
#else
            Log(ex);
            MessageBox.Show("Не удалось запустить Opti: " + ex.Message, "Opti", MessageBoxButton.OK, MessageBoxImage.Error);
#endif
            Shutdown(1);
            return;
        }
        ApplyBrandTheme();
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += (_, _) => Dispatcher.BeginInvoke(ApplyBrandTheme);
        var vm = new MainViewModel(_services);
        _vm = vm;
        // The separate game policy need not wake the dispatcher when the user opted out.
        // This owns only its timer; Brain's mandatory observation is unchanged.
        var gameTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        gameTimer.Tick += (_, _) => vm.Game.Tick();
        _gamePolling = new OwnedGamePollingTimer(vm.Game,
            enabled => gameTimer.IsEnabled = enabled, () => gameTimer.IsEnabled);
        var window = new MainWindow { DataContext = vm };
        MainWindow = window;
#if DEV
        window.Title = "Opti DEV · " + _services.AppVersion;
        window.EnableDevReport(_devShare);
#endif
        window.Show();
        // The visible real app only; package smoke and synthetic fixture windows never register.
        _powerNotifications = WindowPowerNotifications.TryAttach(window,
            vm.QuickMonitor.OnSystemSuspending, vm.QuickMonitor.OnSystemResuming);
        window.Closed += (_, _) => DisposePowerNotifications();
        try
        {
            await vm.InitializeAsync(() =>
            {
                // No boot registration, hidden process, package smoke, or active capture. The
                // visible window may observe after local recovery, before optional update checking.
                if (!Dispatcher.HasShutdownStarted && window.IsLoaded) vm.QuickMonitor.StartStartupObservation();
            });
        }
        catch (Exception ex)
        {
#if DEV
            _ = ex;
            _devShare?.StartupFailed();
            vm.ShowMessage("Ошибка при запуске Opti DEV. В отчёте используется только общая категория ошибки.", error: true);
#else
            Log(ex);
            vm.ShowMessage("Ошибка при запуске: " + ex.Message, error: true);
#endif
        }
    }

    private static int SmokeUi()
    {
        try
        {
            var window = new MainWindow { ShowInTaskbar = false };
            if (new WindowInteropHelper(window).EnsureHandle() == IntPtr.Zero || window.Content is not FrameworkElement content)
                return 3;

            // Force XAML resources, templates, HWND creation and a basic layout without
            // showing a window; this is not a visual, accessibility, or backend test.
            var viewport = new Size(1100, 760);
            static bool Layout(FrameworkElement element, Size size)
            {
                element.ApplyTemplate();
                element.Measure(size);
                element.Arrange(new Rect(size));
                element.UpdateLayout();
                return element.ActualWidth > 0 && element.ActualHeight > 0;
            }
#if DEV
            // Render only the empty preview's content; no owner HWND, session, report, service or folder.
            var preview = new DevSharePreviewWindow(null, null);
            if (preview.Content is not FrameworkElement previewContent || !Layout(previewContent, viewport)) return 4;
#endif

            return Layout(content, viewport)
                && Layout(new Views.HomeView(), viewport)
                && Layout(new Views.AnalysisView(), viewport)
                && Layout(new Views.MaxRunView(), viewport)
                && Layout(new Views.MeasureView(), viewport)
                && Layout(new Views.CompareView(), viewport)
                && Layout(new Views.ApplyView(), viewport)
                && Layout(new Views.StrategyView(), viewport)
                && Layout(new Views.CleanupView(), viewport)
                && Layout(new Views.HistoryView(), viewport)
                && Layout(new Views.GameView(), viewport)
                && Layout(new Views.StutterView(), viewport)
                && Layout(new Views.ResourcesView(), viewport)
                && Layout(new Views.ResourceFactsView(), viewport)
                && Layout(new Views.WindowsSetupView(), viewport)
                && Layout(new Views.AutoSetupView(), viewport)
                && Layout(new Views.DriversView(), viewport)
                && Layout(new Views.SettingsView(), viewport)
                && Layout(new Views.SoftwareView(), viewport)
                && Layout(new Views.TweaksView(), viewport)
                ? 0 : 4;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Opti UI smoke failed: {ex.GetType().Name}: {ex.Message}");
            return 5;
        }
    }

    /// <summary>
    /// Семантические пары Opti: нейтральные поверхности, одно основное действие и
    /// текстовые статусы. В HC используются текущие системные пары, а не брендовые цвета.
    /// </summary>
    private void ApplyBrandTheme()
    {
        bool light = true;
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            light = k?.GetValue("AppsUseLightTheme") is not int v || v != 0;
        }
        catch { /* оставляем светлую */ }
        var highContrast = SystemParameters.HighContrast;
        void Paint(string key, string onLight, string onDark, Color system)
        {
            var color = highContrast ? system : (Color)ColorConverter.ConvertFromString(light ? onLight : onDark);
            // Converter bindings already hold these instances; update them instead of replacing their
            // object identity on every theme change. The first startup may replace a frozen XAML fallback.
            if (Resources[key] is SolidColorBrush existing && !existing.IsFrozen)
                existing.Color = color;
            else
                Resources[key] = new SolidColorBrush(color);
        }

        Paint("OptiRailBrush", "#F2F3F5", "#14161A", SystemColors.WindowColor);
        Paint("OptiWorkspaceBrush", "#F7F8FA", "#181A1F", SystemColors.WindowColor);
        Paint("OptiShellHeaderBrush", "#FFFFFF", "#1C2025", SystemColors.WindowColor);
        // Navigation/choice content keeps the ordinary text colour. Don't put WindowText on
        // Highlight in HC; the existing selection edge, shape and text weight identify it.
        Paint("OptiRailSelectionBrush", "#E9EFF9", "#263142", SystemColors.WindowColor);
        Paint("OptiRailSelectionStrokeBrush", "#5576B1", "#8AAFFF", SystemColors.WindowTextColor);

        Paint("AccentFillColorDefaultBrush", "#1859CE", "#77ADFF", SystemColors.HighlightColor);
        Paint("AccentFillColorSecondaryBrush", "#124DB4", "#97C2FF", SystemColors.HighlightColor);
        Paint("AccentFillColorTertiaryBrush", "#103D91", "#6299E8", SystemColors.HighlightColor);
        Paint("TextOnAccentFillColorPrimaryBrush", "#FFFFFF", "#111821", SystemColors.HighlightTextColor);
        Paint("AccentFillColorDisabledBrush", "#E1E5EA", "#30343B", SystemColors.ControlColor);
        Paint("TextOnAccentFillColorDisabledBrush", "#4E5B68", "#BEC5D0", SystemColors.GrayTextColor);
        Paint("AccentTextFillColorPrimaryBrush", "#1859CE", "#8CB9FF", SystemColors.HotTrackColor);
        Paint("AccentTextFillColorSecondaryBrush", "#1859CE", "#8CB9FF", SystemColors.HotTrackColor);
        Paint("AccentTextFillColorTertiaryBrush", "#1859CE", "#8CB9FF", SystemColors.HotTrackColor);

        Paint("OptiToneGoodBrush", "#23643D", "#83D5A3", SystemColors.WindowTextColor);
        Paint("OptiToneGoodSoftBrush", "#EAF6EE", "#183328", SystemColors.WindowColor);
        Paint("OptiToneBadBrush", "#9E2E35", "#FFAAA8", SystemColors.WindowTextColor);
        Paint("OptiToneBadSoftBrush", "#FDEDEE", "#3B282B", SystemColors.WindowColor);
        Paint("OptiToneWarnBrush", "#86530A", "#F7CF87", SystemColors.WindowTextColor);
        Paint("OptiToneWarnSoftBrush", "#FFF5DF", "#352C1B", SystemColors.WindowColor);
        Paint("OptiToneAccentBrush", "#1859CE", "#8CB9FF", SystemColors.WindowTextColor);
        Paint("OptiToneAccentSoftBrush", "#E9F1FF", "#203652", SystemColors.WindowColor);
        Paint("OptiToneNeutralBrush", "#495665", "#B8C0CC", SystemColors.WindowTextColor);
        Paint("OptiToneNeutralSoftBrush", "#F0F2F5", "#252A31", SystemColors.WindowColor);
    }

    private void DisposePowerNotifications()
    {
        _powerNotifications?.Dispose();
        _powerNotifications = null;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            DisposePowerNotifications();
            _gamePolling?.Dispose();
            _gamePolling = null;
            _vm?.QuickMonitor.Shutdown();
            _vm?.Game.Shutdown();
            _services?.Dispose();
        }
        finally
        {
            _guiInstance?.Dispose();
            base.OnExit(e);
        }
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
#if DEV
        _devShare?.RuntimeFailed();
        MessageBox.Show("Непредвиденная ошибка Opti DEV. Исходные данные ошибки не добавляются в отчёт.",
            "Opti DEV", MessageBoxButton.OK, MessageBoxImage.Error);
#else
        Log(e.Exception);
        MessageBox.Show("Непредвиденная ошибка: " + e.Exception.Message + "\n\nПодробности записаны в журнал: " + OptiPaths.LogsDir,
            "Opti", MessageBoxButton.OK, MessageBoxImage.Error);
#endif
        e.Handled = true;
    }

#if !DEV
    private static void Log(Exception ex)
    {
        try
        {
            Directory.CreateDirectory(OptiPaths.LogsDir);
            File.AppendAllText(Path.Combine(OptiPaths.LogsDir, $"opti-{DateTime.Now:yyyyMMdd}.log"), $"[{DateTime.Now:O}] {ex}\n\n");
        }
        catch { /* журнал недоступен */ }
    }
#endif
}
