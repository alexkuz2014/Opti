using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Opti.Workflow.Maximum;

namespace Opti.ViewModels;

/// <summary>Обратимые игровые настройки после исправлений. Отмена останавливает цикл между твиками.</summary>
public sealed partial class MaxRunViewModel : PageViewModel
{
    private readonly CancellationTokenSource _cts = new();
    public MaxRunViewModel(MainViewModel main) : base(main) { }

    public override string Title => "Игровые настройки";
    public CancellationToken Token => _cts.Token;
    public ObservableCollection<LogItem> Steps { get; } = new();
    [ObservableProperty] private string? _status = "Проверяю игровые настройки…";
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(CancelCommand))] private bool _isBusy = true;

    public void Add(MaxStep s) => Steps.Add(ToItem(s));
    public void Finish(bool saved = true)
    {
        IsBusy = false;
        Status = !saved ? "Не удалось завершить шаг. Проверьте записи в «Истории»."
            : Token.IsCancellationRequested ? "Остановлено"
            : Steps.Any(step => step.Color is Palette.Warn or Palette.Bad)
                ? "Автоцикл приостановлен. Не все изменения удалось подтвердить."
                : "Готово";
    }

    public static LogItem ToItem(MaxStep s) => new() { Title = s.Title, Status = s.Status, Color = s.Tone, Details = s.Details };

    private bool CanCancel() => IsBusy && !Token.IsCancellationRequested;

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel()
    {
        if (!CanCancel()) return;
        _cts.Cancel();
        CancelCommand.NotifyCanExecuteChanged();
        // Текущая запись может ещё выполняться; только Finish снимает блокировку переходов.
        Status = "Дожидаюсь завершения текущего шага…";
    }
}
