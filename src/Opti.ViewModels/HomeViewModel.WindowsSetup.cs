using CommunityToolkit.Mvvm.Input;
using Opti.Workflow.Sessions;

namespace Opti.ViewModels;

public sealed partial class HomeViewModel
{
    private IAsyncRelayCommand? _windowsSetup;
    public IAsyncRelayCommand WindowsSetupCommand => _windowsSetup ??= CreateWindowsSetupCommand();

    private IAsyncRelayCommand CreateWindowsSetupCommand()
    {
        var command = new AsyncRelayCommand(WindowsSetupAsync, () => Main.CurrentPage == this && AnalyzeCommand.CanExecute(null));
        AnalyzeCommand.CanExecuteChanged += (_, _) => command.NotifyCanExecuteChanged();
        return command;
    }

    private async Task WindowsSetupAsync()
    {
        if (Main.CurrentPage != this || !AnalyzeCommand.CanExecute(null)) return;
        var previous = Main.Session;
        // Тот же анализ, разрешения на сетевые проверки, прогресс и отмена, что у «Только проверить».
        // После ошибки или отмены нельзя представить старый снимок как новую проверку.
        await AnalyzeCommand.ExecuteAsync(null);
        if (Main.CurrentPage != Main.Analysis || Main.Session is not { Profile: not null } session ||
            ReferenceEquals(session, previous) || session.Stage is not (SessionStage.Analyzed or SessionStage.Closed)) return;
        Main.Navigate(new WindowsSetupViewModel(Main, session));
    }
}
