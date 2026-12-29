using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Data;
using System.Windows.Threading;
using Opti.ViewModels;

namespace Opti.App.Views;

public partial class HomeView : UserControl
{
    public HomeView() => InitializeComponent();

    // Called only for an explicit result shortcut in the active, loaded Home template.
    internal void RevealMonitorResult()
    {
        if (!IsLoaded || !IsVisible || !MonitorResultPanel.IsLoaded || !MonitorResultPanel.IsVisible
            || !MonitorResultReading.IsLoaded || !MonitorResultReading.IsVisible
            || DataContext is not HomeViewModel home || !home.Main.QuickMonitor.HasResult) return;
        MonitorResultPanel.BringIntoView();
        Keyboard.Focus(MonitorResultReading);
    }

    // Announce a terminal receipt without stealing focus from a user who is
    // working elsewhere. Phase changes are announced by the global shell.
    private void OnTrialReceiptUpdated(object sender, DataTransferEventArgs e)
    {
        if (sender is not FrameworkElement element || !element.IsLoaded) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (element.IsLoaded && element.IsVisible)
                UIElementAutomationPeer.CreatePeerForElement(element)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }));
    }

    // Считаем доступное место после меню и полосы прокрутки, а не физическую ширину экрана.
    // Меняется только число колонок: при переносе фокус и выбранная карточка остаются на месте.
    private void OnCardAreaSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged || sender is not UniformGrid grid) return;
        bool scenarios = grid.Name == "ScenarioGrid";
        int columns = scenarios && e.NewSize.Width >= 816 ? 4 : e.NewSize.Width >= (scenarios ? 420 : 560) ? 2 : 1;
        int rows = 0;
        if (grid.Rows != rows) grid.Rows = rows;
        if (grid.Columns != columns) grid.Columns = columns;
    }
}
