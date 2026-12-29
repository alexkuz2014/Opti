using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;

namespace Opti.App.Views;

public partial class StutterView : UserControl
{
    public StutterView()
    {
        InitializeComponent();
        // Observe the existing button click before its command disables or hides the focused button.
        // The click does not invoke another command or change any import ownership rules.
        ImportActions.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(OnImportActionClicked), true);
    }

    private void OnImportActionClicked(object sender, RoutedEventArgs e)
    {
        if (e.Source is Button button && (ReferenceEquals(button, ImportOpen) || ReferenceEquals(button, ImportCancel))
            && button.IsKeyboardFocusWithin && ImportStatus.IsVisible)
            Keyboard.Focus(ImportStatus);
    }

    private void OnImportOpenEnabledChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is not true || !IsLoaded) return;
        var owner = DataContext;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            // Return to Open only if focus still belongs to this import's stable status.
            // Tab, navigation and any other focus choice made by the user take precedence.
            if (IsLoaded && IsVisible && ReferenceEquals(DataContext, owner) && ImportOpen.IsEnabled
                && ImportStatus.IsKeyboardFocused)
                Keyboard.Focus(ImportOpen);
        }));
    }

    private void OnImportStatusUpdated(object sender, DataTransferEventArgs e)
    {
        if (sender is not TextBlock element || !element.IsLoaded) return;
        var owner = DataContext;
        var text = element.Text;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            // Byte progress is bound to the detail text, never to this live region.
            if (IsLoaded && IsVisible && element.IsVisible && ReferenceEquals(DataContext, owner) && element.Text == text)
                UIElementAutomationPeer.CreatePeerForElement(element)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }));
    }
}
