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
        // «Приглушать фон во время игры»: раз в 5 секунд смотрим, идёт ли игра
        var gameTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        gameTimer.Tick += (_, _) => vm.Game.Tick();
        gameTimer.Start();
        var window = new MainWindow { DataContext = vm };
        MainWindow = window;
#if DEV
        window.Title = "Opti DEV · " + _services.AppVersion;
        window.EnableDevReport(_devShare);
#endif
        window.Show();
        try { await vm.InitializeAsync(); }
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
    /// Акцентный текст и ссылки в цветах бренда с достаточным контрастом: на светлом фоне — тёмно-синий,
    /// на тёмном — светло-бирюзовый. Заливки (кнопки, переключатели) одинаковые в обеих темах.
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
        void Surface(string key, string onLight, string onDark, Brush system)
        {
            Resources[key] = highContrast
                ? system
                : new SolidColorBrush((Color)ColorConverter.ConvertFromString(light ? onLight : onDark));
        }

        Surface("OptiRailBrush", "#EAF0F8", "#101827", SystemColors.WindowBrush);
        Surface("OptiWorkspaceBrush", "#F6F8FD", "#141E2E", SystemColors.WindowBrush);
        Surface("OptiShellHeaderBrush", "#FDFEFF", "#1A2638", SystemColors.WindowBrush);
        Surface("OptiRailSelectionBrush", "#DCEBFF", "#253A56", SystemColors.WindowBrush);
        Surface("OptiRailSelectionStrokeBrush", "#ACC9F4", "#45688F", SystemColors.WindowTextBrush);
        var text = highContrast ? SystemColors.HotTrackColor
            : light ? Color.FromRgb(0x0B, 0x5C, 0xD6) : Color.FromRgb(0x4F, 0xD3, 0xF7);
        Resources["AccentTextFillColorPrimaryBrush"] = new SolidColorBrush(text);
        Resources["AccentTextFillColorSecondaryBrush"] = new SolidColorBrush(text) { Opacity = 0.9 };
        Resources["AccentTextFillColorTertiaryBrush"] = new SolidColorBrush(text) { Opacity = 0.8 };
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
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
