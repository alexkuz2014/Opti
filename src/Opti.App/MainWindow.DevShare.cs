#if DEV
using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using Opti.Workflow.Dev;
using Opti.App.Services;
using Opti.ViewModels;

namespace Opti.App;

public partial class MainWindow
{
    internal void EnableDevReport(DevShareSession? session)
    {
        var button = new Button
        {
            Content = "Отчёт DEV",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinHeight = 38,
            Margin = new Thickness(10, 4, 10, 0),
        };
        button.SetResourceReference(StyleProperty, "NavButton");
        button.SetResourceReference(FocusVisualStyleProperty, "FocusRing");
        AutomationProperties.SetAutomationId(button, "DevShareReport");
        AutomationProperties.SetName(button, "Просмотреть отчёт DEV");
        AutomationProperties.SetHelpText(button, "Просмотр обезличенных снимков, сохранённых только рядом с Opti.Dev.exe. Отправки нет.");
        button.Click += (_, _) => new DevSharePreviewWindow(this, session).ShowDialog();
        ManagementArea.Children.Insert(2, button);

        string? lastFailure = null;
        void ReflectStatus()
        {
            var status = session?.StatusText ?? "Не удалось подготовить отчёт DEV.";
            button.ToolTip = status;
            if (session?.Saved == true)
            {
                lastFailure = null;
                return;
            }
            if (lastFailure == status) return;
            lastFailure = status;
            if (DataContext is MainViewModel main)
                main.ShowMessage(status, error: true);
        }
        if (session is not null)
        {
            session.Updated += ReflectStatus;
            Closed += (_, _) => session.Updated -= ReflectStatus;
        }
        ReflectStatus();
    }
}

internal sealed class DevSharePreviewWindow : Window
{
    private readonly DevShareSession? _session;
    private readonly TextBlock _folderStatus;
    private readonly ScrollViewer _folderNotice;

    internal DevSharePreviewWindow(Window? owner, DevShareSession? session)
    {
        _session = session;
        if (owner is not null) Owner = owner;
        Title = "Отчёт DEV";
        WindowStartupLocation = owner is not null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;
        ShowInTaskbar = false;
        Width = 690;
        Height = 500;
        MinWidth = 440;
        MinHeight = 340;
        SetResourceReference(BackgroundProperty, "OptiWorkspaceBrush");
        SetResourceReference(ForegroundProperty, "TextFillColorPrimaryBrush");
        if (owner is not null)
        {
            FontFamily = owner.FontFamily;
            FontSize = owner.FontSize;
        }

        var grid = new Grid { Margin = new Thickness(20) };
        KeyboardNavigation.SetTabNavigation(grid, KeyboardNavigationMode.Cycle);
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // The entire explanation and optional JSON are scrollable. The actions never
        // disappear below a long failure message or a small/high-DPI window.
        var body = new StackPanel { Margin = new Thickness(0, 0, 8, 8) };
        var title = Text("Отчёт DEV", "SectionTitle");
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level1);
        body.Children.Add(title);
        body.Children.Add(Text("Отчёты сохраняются рядом с Opti.Dev.exe. Ничего не отправляется.", "Secondary"));
        var presentation = DevShareReportPresentation.From(session?.LastSaveResult, session?.PreviewText is not null);
        body.Children.Add(Text(presentation.Headline, "Strong"));
        body.Children.Add(Text(presentation.Detail, "Body"));
        if (session?.Saved != true && session is not null)
            body.Children.Add(Text(session.SavedNamesText, "Secondary"));
        body.Children.Add(Text("Передавайте только проверенные снимки. Другие файлы в папке Opti не проверял.", "Secondary"));

        if (session is not null)
        {
            var security = new CheckBox
            {
                Content = "Добавлять сводку безопасности в следующие снимки DEV",
                IsChecked = session.IncludeSecurityEvidence,
                Margin = new Thickness(0, 4, 0, 4),
            };
            security.SetResourceReference(FocusVisualStyleProperty, "FocusRing");
            AutomationProperties.SetAutomationId(security, "DevShareSecurityEvidence");
            AutomationProperties.SetHelpText(security, "Только агрегаты обнаружений и статусы защиты. Без имён угроз, файлов или сканирования. Ранее сохранённые снимки не меняются.");
            security.Checked += (_, _) => session.IncludeSecurityEvidence = true;
            security.Unchecked += (_, _) => session.IncludeSecurityEvidence = false;
            body.Children.Add(security);
            var idleHardware = new CheckBox
            {
                Content = "Добавлять сведения о простое и аппаратном снимке в следующие снимки DEV",
                IsChecked = session.IncludeIdleHardwareEvidence,
                Margin = new Thickness(0, 4, 0, 4),
            };
            idleHardware.SetResourceReference(FocusVisualStyleProperty, "FocusRing");
            AutomationProperties.SetAutomationId(idleHardware, "DevShareIdleHardwareEvidence");
            AutomationProperties.SetHelpText(idleHardware, "Относительные минуты и агрегаты без точного времени ввода, имён или путей. Сбор не запускается. Прежние снимки не меняются.");
            idleHardware.Checked += (_, _) => session.IncludeIdleHardwareEvidence = true;
            idleHardware.Unchecked += (_, _) => session.IncludeIdleHardwareEvidence = false;
            body.Children.Add(idleHardware);
            body.Children.Add(Text("Выбор действует в этом запуске Opti; предыдущие файлы не меняются.", "Secondary"));
        }

        if (session?.PreviewText is { } preview)
        {
            var text = new TextBox
            {
                Text = preview,
                IsReadOnly = true,
                IsReadOnlyCaretVisible = true,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                MinHeight = 120,
                MaxHeight = 280,
                Margin = new Thickness(0, 8, 0, 0),
            };
            text.SetResourceReference(FocusVisualStyleProperty, "FocusRing");
            AutomationProperties.SetName(text, presentation.PreviewLabel);
            var details = new Expander
            {
                Header = presentation.PreviewLabel,
                IsExpanded = false,
                Content = text,
                Margin = new Thickness(0, 12, 0, 0),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
            };
            details.SetResourceReference(FocusVisualStyleProperty, "FocusRing");
            AutomationProperties.SetName(details, presentation.PreviewLabel);
            body.Children.Add(details);
        }
        else body.Children.Add(Text(presentation.PreviewLabel, "Secondary"));
        var scroll = new ScrollViewer
        {
            Content = body,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        AutomationProperties.SetName(scroll, "Статус и содержимое отчёта DEV");
        grid.Children.Add(scroll);

        var footer = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        _folderStatus = Text("", "Body");
        AutomationProperties.SetLiveSetting(_folderStatus, AutomationLiveSetting.Polite);
        _folderNotice = new ScrollViewer
        {
            Content = _folderStatus,
            MaxHeight = 96,
            Visibility = Visibility.Collapsed,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        footer.Children.Add(_folderNotice);
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        var open = new Button { Content = "Открыть папку отчёта", MinHeight = 40, Margin = new Thickness(0, 0, 8, 4), IsEnabled = session is not null };
        open.SetResourceReference(FocusVisualStyleProperty, "FocusRing");
        AutomationProperties.SetAutomationId(open, "DevShareOpenFolder");
        AutomationProperties.SetHelpText(open, "Проверить и открыть только локальную папку рядом с Opti.Dev.exe; ничего не отправляется.");
        open.Click += (_, _) => OpenFolder();
        actions.Children.Add(open);
        var close = new Button { Content = "Закрыть", MinHeight = 40, IsCancel = true, Margin = new Thickness(0, 0, 0, 4) };
        close.SetResourceReference(FocusVisualStyleProperty, "FocusRing");
        AutomationProperties.SetAutomationId(close, "DevShareClose");
        actions.Children.Add(close);
        footer.Children.Add(actions);
        Grid.SetRow(footer, 1);
        grid.Children.Add(footer);
        Content = grid;
        Loaded += (_, _) => Keyboard.Focus(open.IsEnabled ? open : close);
    }

    private static TextBlock Text(string text, string style)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 5, 6) };
        block.SetResourceReference(StyleProperty, style);
        return block;
    }

    private void FolderFeedback(string message)
    {
        _folderStatus.Text = message;
        _folderNotice.Visibility = Visibility.Visible;
        // A live setting alone is metadata; raise UIA notification after visible content changes.
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() =>
        {
            if (IsLoaded && IsVisible && _folderStatus.IsVisible && _folderStatus.Text == message)
                UIElementAutomationPeer.CreatePeerForElement(_folderStatus)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }));
    }

    private void OpenFolder()
    {
        if (_session is null) return;
        try
        {
            var folder = _session.InspectFolder();
            if (!folder.Available || string.IsNullOrWhiteSpace(folder.FolderPath))
            {
                FolderFeedback(folder.SafeMessage);
                return;
            }
            Process.Start(new ProcessStartInfo(folder.FolderPath) { UseShellExecute = true })?.Dispose();
            FolderFeedback("Путь передан Проводнику. Проверьте нужные снимки перед передачей; ничего не отправлено.");
        }
        catch { FolderFeedback("Не удалось открыть папку отчёта DEV. Проверьте доступ и повторите открытие."); }
    }
}
#endif
