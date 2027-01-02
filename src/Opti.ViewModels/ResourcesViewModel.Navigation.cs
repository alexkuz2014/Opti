using CommunityToolkit.Mvvm.Input;

namespace Opti.ViewModels;

public sealed partial class ResourcesViewModel
{
    private bool CanBackToTweaks() => ReferenceEquals(Main.CurrentPage, this);

    [RelayCommand(CanExecute = nameof(CanBackToTweaks))]
    private void BackToTweaks()
    {
        if (CanBackToTweaks()) Main.BackFromResourceControls();
    }
}
