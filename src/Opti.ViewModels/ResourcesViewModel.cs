using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Opti.Core.Profile;

namespace Opti.ViewModels;

/// <summary>Показывает последний снимок ПК. Открытие страницы не запускает сбор и не меняет параметры.</summary>
public sealed partial class ResourcesViewModel(MainViewModel main) : PageViewModel(main)
{
    public override string Title => "Ресурсы";
    [ObservableProperty] private string _snapshotSummary = "Нет снимка. Запустите проверку на главной.";
    [ObservableProperty] private string _cpuSummary = "Распределение ядер не проверялось.";
    [ObservableProperty] private string _cpuObservation = "Топология CPU Sets не запрашивалась.";
    [ObservableProperty] private string _memorySummary = "Доступная физическая память не измерена.";
    [ObservableProperty] private string _memoryObservation = "Показания из сохранённого снимка.";
    public string BackgroundSummary => "Раздел «Игра» показывает существующие настройки фона. Ограничение не замораживает приложения.";

    public override void OnShown()
    {
        var profile = Main.Session?.Profile;
        SnapshotSummary = profile is { CollectedAt: var when } && when != default
            ? $"Снимок ПК от {when.ToLocalTime():dd.MM.yyyy HH:mm}. Это не текущие показания."
            : "Нет снимка с датой. Запустите проверку на главной.";
        CpuSummary = DescribeCpu(profile?.Cpu);
        CpuObservation = "Топология CPU Sets не запрашивалась.";
        MemorySummary = DescribeMemory(profile?.Memory);
        MemoryObservation = profile?.Memory.Pressure is { CapturedAt: var captured } && captured != default
            ? "Данные сохранённого замера ОЗУ, не текущие показания."
            : "Текущий замер ОЗУ не запрашивался.";
    }

    private static string DescribeCpu(CpuInfo? cpu)
    {
        if (cpu is null || cpu.Cores <= 0 && cpu.Threads <= 0)
            return "Число ядер и логических процессоров неизвестно.";
        if (cpu.Cores > 0 && cpu.Threads > 0 && cpu.Cores > cpu.Threads)
            return "Данные о числе ядер и логических процессоров противоречат друг другу.";
        return $"{cpu.TopologyText}. Это сведения о ПК, а не назначение процессорам приложения.";
    }

    private static string DescribeMemory(MemoryInfo? memory) =>
        DescribeDisplay(MemoryPressureDisplay.ForProfile(memory));

    private static string DescribeDisplay(MemoryPressureDisplay display) =>
        $"{display.Physical}\nВыделено (commit): {display.Commit}.";

    [RelayCommand]
    private void RefreshCpuTopology()
    {
        if (!ReferenceEquals(Main.CurrentPage, this)) return;
        Opti.Native.CpuSetTopology? observed;
        try { observed = Main.Services.ReadCpuSetTopology(); }
        catch { observed = null; }
        if (observed is null || observed.Groups.IsDefaultOrEmpty)
        {
            CpuSummary = DescribeCpu(Main.Session?.Profile?.Cpu);
            CpuObservation = "Топология CPU Sets недоступна. Ниже — только данные последнего сохранённого снимка.";
            return;
        }

        CpuObservation = "Показания на момент запроса. Настройки процессов не менялись.";
        CpuSummary = $"{observed.Cores} ядер / {observed.LogicalProcessors} логических процессоров. Групп: {observed.Groups.Length}.\n"
            + string.Join("\n", observed.Groups.Select(g =>
                $"Группа {g.Group}: {g.Cores} ядер / {g.LogicalProcessors} логических процессоров. Классы Windows: "
                + string.Join("; ", g.Classes.Select(c => $"{c.EfficiencyClass}: {c.LogicalProcessors} лог. процессоров")) + "."));
    }

    [RelayCommand]
    private void RefreshMemory()
    {
        if (!ReferenceEquals(Main.CurrentPage, this)) return;
        MemoryPressureSnapshot? observed;
        try { observed = Main.Services.ReadCurrentMemoryPressure(); }
        catch { observed = null; }
        if (observed is not { CapturedAt: var at } ||
            at == default || observed.PhysicalAvailablePercent is null && observed.CommitUsedPercent is null)
        {
            MemoryObservation = "Свежий замер ОЗУ недоступен. Ниже — только данные последнего сохранённого снимка.";
            MemorySummary = DescribeMemory(Main.Session?.Profile?.Memory);
            return;
        }
        MemorySummary = DescribeDisplay(MemoryPressureDisplay.ForSnapshot(observed));
        MemoryObservation = "Показания на момент запроса. Память не очищалась.";
    }

    [RelayCommand]
    private void OpenGameSettings()
    {
        if (!ReferenceEquals(Main.CurrentPage, this)) return;
        var item = Main.Nav.SingleOrDefault(n => ReferenceEquals(n.Page(), Main.Game));
        if (item is not null && item.IsEnabled)
            Main.NavigateToCommand.Execute(item);
    }
}
