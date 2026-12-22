using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Opti.Analysis.Collectors;
using Opti.Core.Software;

namespace Opti.ViewModels;

public sealed record RuntimeRow(string Text, string Tone)
{
    public string Architecture { get; init; } = "";
    public RuntimeStatus Status { get; init; }
    public string AppliesTo => Architecture switch
    {
        "x86" => "Для 32-разрядных программ, в том числе в 64-разрядной Windows.",
        "x64" => "Для 64-разрядных программ x64. Не заменяет пакет x86.",
        "ARM64" => "Для приложений ARM64. Пакеты x64 и x86 проверяются отдельно.",
        _ => "Для приложений этой архитектуры.",
    };

    internal static RuntimeRow From(VisualCppRuntime runtime)
    {
        // Не выдаём неподтверждённую версию за установленный выпуск v14.
        var status = runtime switch
        {
            { Status: RuntimeStatus.Installed, Version: { Major: 14, Build: >= 0 } } => RuntimeStatus.Installed,
            { Status: RuntimeStatus.Missing, Version: null } => RuntimeStatus.Missing,
            _ => RuntimeStatus.Unknown,
        };
        var (result, tone) = status switch
        {
            RuntimeStatus.Installed => ($"установлен · {runtime.Version}", Palette.Good),
            RuntimeStatus.Missing => ("не найден в реестре", Palette.Neutral),
            _ => ("не удалось проверить", Palette.Warn),
        };
        return new($"{runtime.Architecture}: {result}", tone) { Architecture = runtime.Architecture, Status = status };
    }
}

/// <summary>Ссылки на официальные сайты и проверка регистрации Visual C++ по запросу.</summary>
public sealed partial class SoftwareViewModel : PageViewModel
{
    private readonly Func<RuntimeInventory?> _readRuntimes;

    public SoftwareViewModel(MainViewModel main, Func<RuntimeInventory?>? readRuntimes = null, TimeProvider? clock = null) : base(main)
    {
        _readRuntimes = readRuntimes ?? main.Services.ReadVisualCppRuntimes;
        Recent = new(main, clock ?? TimeProvider.System);
    }

    public RecentActivityViewModel Recent { get; }
    public override void OnShown() => Recent.Reset();

    public override string Title => "Программы";
    public IReadOnlyList<SoftwareCategory> Categories => SoftwareCatalog.All;
    public SoftwareEntry RuntimeGuide => Categories.SelectMany(c => c.Items).Single(e => e.Name == "Visual C++ Redistributable");
    public string GuideLabel => $"Открыть справку Microsoft · {new Uri(RuntimeGuide.Url).Host}";

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(CheckRuntimesCommand))]
    private bool _isChecking;
    [ObservableProperty] private string _runtimeButton = "Проверить на ПК";
    [ObservableProperty] private string _runtimeSummary = "Пакеты v14 ещё не проверялись.";
    [ObservableProperty] private IReadOnlyList<RuntimeRow> _runtimeRows = [];
    [ObservableProperty] private string? _runtimeNote;
    private bool CanCheck => !IsChecking;

    [RelayCommand(CanExecute = nameof(CanCheck))]
    private async Task CheckRuntimesAsync()
    {
        if (IsChecking) return;
        IsChecking = true;
        RuntimeButton = "Проверяю…";
        RuntimeRows = [];
        RuntimeNote = null;
        RuntimeSummary = "Читаю реестр Windows…";
        try
        {
            var inventory = await Task.Run(_readRuntimes);
            var rows = inventory?.V14.Select(RuntimeRow.From).ToArray() ?? [];
            var notes = new List<string>();
            if (rows.Length == 0)
            {
                RuntimeSummary = "Статус v14 неизвестен.";
                notes.Add("Для этой системы проверка недоступна. Это не означает, что пакетов нет.");
            }
            else
            {
                int installed = rows.Count(r => r.Status == RuntimeStatus.Installed);
                int unknown = rows.Count(r => r.Status == RuntimeStatus.Unknown);
                var missing = rows.Where(r => r.Status == RuntimeStatus.Missing).Select(r => r.Architecture).ToArray();
                RuntimeSummary = $"Проверка {DateTime.Now:dd.MM HH:mm} · подтверждено: {installed} · не найдено в реестре: {missing.Length} · неизвестно: {unknown}";
                if (unknown > 0)
                    notes.Add("Не все записи удалось прочитать однозначно. Неизвестный статус не означает отсутствия пакета.");
                if (missing.Length > 0)
                    notes.Add($"Для {string.Join(", ", missing)} сначала сверьте требования приложения. Библиотеки могут входить в его состав.");
            }
            if (inventory is { Older.Count: > 0 })
                notes.Add($"Ранние выпуски: {string.Join(", ", inventory.Older)}. Они могут быть нужны другим программам.");
            if (inventory?.OlderIncomplete == true)
                notes.Add("Список ранних выпусков может быть неполным.");

            RuntimeRows = rows;
            RuntimeNote = notes.Count == 0 ? null : string.Join(" ", notes);
        }
        catch (Exception)
        {
            RuntimeSummary = "Статус v14 неизвестен.";
            RuntimeNote = "Не удалось прочитать данные Visual C++ в реестре Windows. Отсутствие пакетов не подтверждено.";
        }
        finally
        {
            RuntimeButton = "Проверить снова";
            IsChecking = false;
        }
    }

    // OpenPath также открывает локальные файлы. На этой странице разрешены только ссылки из каталога.
    private bool CanOpen(SoftwareEntry? entry) => entry is not null
        && Categories.Any(c => c.Items.Any(item => ReferenceEquals(item, entry)))
        && Uri.TryCreate(entry.Url, UriKind.Absolute, out var url)
        && url.Scheme == Uri.UriSchemeHttps && url.Host.Length > 0 && url.UserInfo.Length == 0;

    [RelayCommand(CanExecute = nameof(CanOpen))]
    private void Open(SoftwareEntry? entry)
    {
        if (entry is not null && CanOpen(entry)) Main.Services.OpenPath(entry.Url);
    }
}
