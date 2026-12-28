#if DEV
using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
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

    internal DevSharePreviewWindow(Window? owner, DevShareSession? session)
    {
        _session = session;
        if (owner is not null) Owner = owner;
        Title = "Отчёт DEV — просмотр";
        WindowStartupLocation = owner is not null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;
        ShowInTaskbar = false;
        Width = 770;
        Height = 620;
        MinWidth = 480;
        MinHeight = 400;
        if (owner is not null)
        {
            FontFamily = owner.FontFamily;
            FontSize = owner.FontSize;
        }

        var grid = new Grid { Margin = new Thickness(22) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        var title = Text("Безопасный снимок отчёта DEV", "SectionTitle");
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level1);
        header.Children.Add(title);
        header.Children.Add(Text("Opti автоматически обновляет ограниченный отчёт рядом со своим DEV-файлом после уже завершённых операций. Ничего не отправляется. Дополнительные сборщики, исходные журналы и профиль не включаются.", "Body"));
        header.Children.Add(Text(session?.PreviewText is null
            ? "Нет подготовленного снимка. Просмотр не запускает сбор."
            : session.Saved
                ? "Ниже — последний сохранённый снимок на момент открытия. Просмотр не запускает сбор."
                : "Ниже — последний подготовленный, но не подтверждённый как сохранённый снимок. Он может отличаться от файлов папки. Просмотр не запускает сбор.", "Secondary"));
        header.Children.Add(Text(session?.StatusText ?? "Отчёт DEV недоступен.", "Strong"));
        header.Children.Add(Text(session?.SavedNamesText ?? "Нет подтверждённых снимков этого запуска.", "Secondary"));
        header.Children.Add(Text("Передавайте только проверенные сохранённые снимки. В папке могут быть ранее существовавшие или добавленные вручную файлы, которые Opti не проверял.", "Secondary"));
        grid.Children.Add(header);

        var text = new TextBox
        {
            Text = session?.PreviewText ?? "Нет подготовленного снимка. Обычная проверка Opti может добавить данные; этот просмотр её не запускает.",
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Margin = new Thickness(0, 0, 0, 12),
        };
        text.SetResourceReference(FocusVisualStyleProperty, "FocusRing");
        AutomationProperties.SetName(text, "Предпросмотр безопасного JSON");
        Grid.SetRow(text, 1);
        grid.Children.Add(text);

        var footer = new StackPanel();
        _folderStatus = Text("", "Secondary");
        footer.Children.Add(_folderStatus);
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        var open = new Button { Content = "Открыть папку отчёта", MinHeight = 40, Margin = new Thickness(0, 0, 8, 4), IsEnabled = session is not null };
        open.SetResourceReference(FocusVisualStyleProperty, "FocusRing");
        AutomationProperties.SetHelpText(open, "Открыть только проверенную локальную папку рядом с Opti.Dev.exe; ничего не отправляется.");
        open.Click += (_, _) => OpenFolder();
        actions.Children.Add(open);
        var close = new Button { Content = "Закрыть", MinHeight = 40, IsCancel = true, Margin = new Thickness(0, 0, 0, 4) };
        close.SetResourceReference(FocusVisualStyleProperty, "FocusRing");
        actions.Children.Add(close);
        footer.Children.Add(actions);
        Grid.SetRow(footer, 2);
        grid.Children.Add(footer);
        Content = grid;
    }

    private static TextBlock Text(string text, string style)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 5) };
        block.SetResourceReference(StyleProperty, style);
        return block;
    }

    private void OpenFolder()
    {
        if (_session is null) return;
        try
        {
            var folder = _session.InspectFolder();
            if (!folder.Available || string.IsNullOrWhiteSpace(folder.FolderPath))
            {
                _folderStatus.Text = folder.SafeMessage;
                return;
            }
            Process.Start(new ProcessStartInfo(folder.FolderPath) { UseShellExecute = true });
            _folderStatus.Text = "Открыта локальная папка. Передавайте только проверенные снимки, не все файлы. Ничего не отправлено.";
        }
        catch { _folderStatus.Text = "Не удалось открыть папку отчёта DEV."; }
    }
}
#endif
