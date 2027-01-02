using CommunityToolkit.Mvvm.Input;
using Opti.Core.Profile;
using Opti.Workflow.Sessions;

namespace Opti.ViewModels;

/// <summary>Показывает последний снимок ПК. Открытие страницы не запускает сбор и не меняет параметры.</summary>
public sealed partial class ResourcesViewModel(MainViewModel main) : PageViewModel(main)
{
    public override string Title => "Временные настройки приложений";
    public bool ShowColdResourceFacts => Main.Session?.Profile is null;
    private long _factsRevision;
    // One immutable projection; no generated setters with reentrant pre/post-change callbacks.
    private sealed record Facts(string Snapshot, string Cpu, string CpuStatus, string Memory, string MemoryStatus);
    private Facts _facts = new("Нет снимка. Запустите проверку на главной.",
        "Распределение ядер не проверялось.", "Топология CPU Sets не запрашивалась.",
        "Доступная физическая память не измерена.", "Показания из сохранённого снимка.");
    public string SnapshotSummary => _facts.Snapshot;
    public string CpuSummary => _facts.Cpu;
    public string CpuObservation => _facts.CpuStatus;
    public string MemorySummary => _facts.Memory;
    public string MemoryObservation => _facts.MemoryStatus;
    public string BackgroundSummary => "Раздел «Игра» показывает существующие настройки фона. Ограничение не замораживает приложения.";

    public override void OnShown() => ResetSnapshotFacts();

    // Called on owner replacement and when either read-only host opens. No service access.
    internal void OnSessionContextChanged() => ResetSnapshotFacts();

    internal void ResetSnapshotFacts()
    {
        long revision = ++_factsRevision;
        var owner = Main.Session;
        var profile = owner?.Profile;
        var facts = new Facts(profile is { CollectedAt: var when } && when != default
                ? $"Снимок ПК от {when.ToLocalTime():dd.MM.yyyy HH:mm}. Это не текущие показания."
                : "Нет снимка с датой. Запустите проверку на главной.",
            DescribeCpu(profile?.Cpu), "Топология CPU Sets не запрашивалась.",
            DescribeMemory(profile?.Memory),
            profile?.Memory.Pressure is { CapturedAt: var captured } && captured != default
                ? "Данные сохранённого замера ОЗУ, не текущие показания."
                : "Текущий замер ОЗУ не запрашивался.");
        PublishFacts(facts, owner, profile, revision);
    }

    private static readonly string[] FactProperties = [nameof(SnapshotSummary), nameof(CpuSummary),
        nameof(CpuObservation), nameof(MemorySummary), nameof(MemoryObservation), nameof(ShowColdResourceFacts)];

    private void PublishFacts(Facts facts, TuneSession? owner, SystemProfile? profile,
        long revision, PageViewModel? readPage = null)
    {
        bool IsCurrent() => readPage is null
            ? FactsContextIsCurrent(owner, profile, revision)
            : ReadIsCurrent(readPage, owner, profile, revision);

        if (!IsCurrent()) return;
        // Publish the entire value before exposing ANY callbacks. A nested reset/read
        // owns the new projection and old calls cannot make subsequent assignments.
        _facts = facts;
        foreach (var name in FactProperties)
        {
            if (!IsCurrent()) return;
            OnPropertyChanged(name);
        }
        // The last notification can itself replace the profile in the same owner.
        _ = IsCurrent();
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

    // A saved-profile read belongs to Analysis; the same controls remain reachable
    // via Tweaks before a first profile exists. Actions still require this exact page.
    private bool CanReadFacts(PageViewModel page, SystemProfile? profile) => profile is null
        ? ReferenceEquals(page, this)
        : ReferenceEquals(page, Main.Analysis);

    private bool FactsContextIsCurrent(TuneSession? owner, SystemProfile? profile, long revision)
    {
        if (revision != _factsRevision) return false;
        if (!ReferenceEquals(Main.Session, owner) || !ReferenceEquals(Main.Session?.Profile, profile))
        {
            // Profile can be replaced inside the same session without a Main.Session change.
            ResetSnapshotFacts();
            return false;
        }
        return true;
    }

    private bool ReadIsCurrent(PageViewModel page, TuneSession? owner, SystemProfile? profile, long revision) =>
        FactsContextIsCurrent(owner, profile, revision) && ReferenceEquals(Main.CurrentPage, page) && CanReadFacts(page, profile);

    [RelayCommand]
    private void RefreshCpuTopology()
    {
        var page = Main.CurrentPage;
        var owner = Main.Session;
        var profile = owner?.Profile;
        if (!CanReadFacts(page, profile)) return;
        long revision = ++_factsRevision;
        Opti.Native.CpuSetTopology? observed;
        try { observed = Main.Services.ReadCpuSetTopology(); }
        catch { observed = null; }
        if (!ReadIsCurrent(page, owner, profile, revision)) return;
        if (observed is null || observed.Groups.IsDefaultOrEmpty)
        {
            PublishFacts(_facts with { Cpu = DescribeCpu(profile?.Cpu),
                CpuStatus = "Топология CPU Sets недоступна. Ниже — только данные последнего сохранённого снимка." },
                owner, profile, revision, page);
            return;
        }

        var summary = $"{observed.Cores} ядер / {observed.LogicalProcessors} логических процессоров. Групп: {observed.Groups.Length}.\n"
            + string.Join("\n", observed.Groups.Select(g =>
                $"Группа {g.Group}: {g.Cores} ядер / {g.LogicalProcessors} логических процессоров. Классы Windows: "
                + string.Join("; ", g.Classes.Select(c => $"{c.EfficiencyClass}: {c.LogicalProcessors} лог. процессоров")) + "."
                + $" Групп общего кэша: {g.CacheDomains.Length}"
                + (g.CacheDomains.Length > 1 ? " (лог. процессоров: "
                    + string.Join("/", g.CacheDomains.Select(cache => cache.LogicalProcessors)) + ")" : "") + "."));
        PublishFacts(_facts with { Cpu = summary, CpuStatus = "Показания на момент запроса. Настройки процессов не менялись." },
            owner, profile, revision, page);
    }

    [RelayCommand]
    private void RefreshMemory()
    {
        var page = Main.CurrentPage;
        var owner = Main.Session;
        var profile = owner?.Profile;
        if (!CanReadFacts(page, profile)) return;
        long revision = ++_factsRevision;
        MemoryPressureSnapshot? observed;
        try { observed = Main.Services.ReadCurrentMemoryPressure(); }
        catch { observed = null; }
        if (!ReadIsCurrent(page, owner, profile, revision)) return;
        if (observed is not { CapturedAt: var at } ||
            at == default || observed.PhysicalAvailablePercent is null && observed.CommitUsedPercent is null)
        {
            PublishFacts(_facts with { Memory = DescribeMemory(profile?.Memory),
                MemoryStatus = "Свежий замер ОЗУ недоступен. Ниже — только данные последнего сохранённого снимка." },
                owner, profile, revision, page);
            return;
        }
        PublishFacts(_facts with { Memory = DescribeDisplay(MemoryPressureDisplay.ForSnapshot(observed)),
            MemoryStatus = "Показания на момент запроса. Память не очищалась." }, owner, profile, revision, page);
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
