using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Opti.Core.Fixes;
using Opti.Core.Tweaks;
using Opti.Fixes.Backends;
using Opti.Fixes.Services;
using Opti.Workflow.Sessions;

namespace Opti.ViewModels;

// Даже при совпадении переключателя могли измениться исходные значения или записи, которые затронет откат.
internal sealed record TweakReading(StateValue[] Values, long[] Layers, bool[] OwnedValues, int Matching, string? Blocked,
    int SearchBuild = 0)
{
    public bool Owned => OwnedValues.Contains(true);
    public bool IsOn => Values.Length > 0 && Matching == Values.Length;
    public static TweakReading Unknown(string reason) => new([], [], [], 0, reason);
    public bool SameAs(TweakReading other) => Blocked == other.Blocked && SearchBuild == other.SearchBuild
        && OwnedValues.SequenceEqual(other.OwnedValues)
        && Values.SequenceEqual(other.Values) && Layers.SequenceEqual(other.Layers);
}

public sealed partial class TweakItem : ObservableObject
{
    private readonly TweaksViewModel _owner;

    internal TweakItem(TweaksViewModel owner, Tweak t, TweakReading reading)
    {
        _owner = owner;
        Tweak = t;
        Reading = reading;
    }

    internal TweakReading Reading { get; private set; }
    public Tweak Tweak { get; }
    public string Title => Tweak.Title;
    public string Description => Tweak.Description;
    // Запрет включения не должен мешать экспорту других твиков и проверке старого отката.
    private string? ValueRestriction => TweakService.UpdateSharingRestriction(Tweak, Reading.Values)
        ?? TweakService.ImmediateGamingRestriction(Tweak, Reading.Values)
        ?? TweakService.ExplorerRecentRestriction(Tweak, Reading.Values)
        ?? TweakService.ExplorerProcessRestriction(Tweak, Reading.Values)
        ?? TweakService.ExplorerFullPathRestriction(Tweak, Reading.Values)
        ?? TweakService.TaskbarSearchRestriction(Tweak, Reading.Values, Reading.SearchBuild)
        ?? TweakService.TaskViewRestriction(Tweak, Reading.Values)
        ?? TweakService.AnimationRestriction(Tweak, Reading.Values)
        ?? TweakService.NumLockRestriction(Tweak, Reading.Values)
        ?? TweakService.PrintScreenRestriction(Tweak, Reading.Values)
        ?? TweakService.MenuDelayRestriction(Tweak, Reading.Values)
        ?? TweakService.KeyRepeatRestriction(Tweak, Reading.Values)
        ?? TweakService.ThemeRestriction(Tweak, Reading.Values);
    public bool IsAvailable => Reading.Blocked is null && ValueRestriction is null;
    public bool IsExternal => IsAvailable && IsOn && !Reading.Owned;
    public bool CanToggle => IsAvailable && !IsExternal;
    public bool Recommended => Tweak.Recommended;
    public bool ShowRecommendation => Recommended && IsAvailable;
    public bool ShowEvidence => Tweak.Evidence != EvidenceLevel.Solid;
    public string EvidenceText => EvidenceTexts.For(Tweak.Evidence);
    public string EvidenceColor => EvidenceTexts.Color(Tweak.Evidence);
    public string? Link => Tweak.Link;
    public string ImpactText => (Tweak.Values.Any(v => v.Key.StartsWith(@"HKLM\", StringComparison.OrdinalIgnoreCase))
        ? "Весь ПК" : "Текущий пользователь") + (IsAvailable ? " · " + TweakCatalog.ApplyModeText(Tweak.ApplyMode) : "");
    public string ApplyText => Reading.Blocked ?? ValueRestriction ?? (IsExternal ? "Уже включено. В журнале Opti нет записи для отката."
        : IsOn ? "Включено. Откат затронет только изменения Opti для этого твика из всех сеансов." + RepeatDetail
        : Reading.Matching > 0 ? $"Совпадает значений: {Reading.Matching} из {Reading.Values.Length}. Изменятся только остальные." + RepeatDetail
        : TaskbarSearchAction ?? "Не включено");

    internal string? TaskbarSearchAction => Tweak.Id != "NO_SEARCH_BOX" ? null : Reading.Values.Single() switch
    {
        var mode when mode == StateValue.Missing => "Скрыть поиск на панели задач (режим не задан явно)",
        { Exists: true, Kind: "DWord", Value: "1" } => "Скрыть значок поиска на панели задач",
        { Exists: true, Kind: "DWord", Value: "2" } => "Скрыть поле поиска на панели задач",
        { Exists: true, Kind: "DWord", Value: "3" } => "Скрыть значок поиска с подписью на панели задач",
        _ => throw new InvalidOperationException("Режим поиска изменился. Проверьте список."),
    };

    // Частичный выбор на карточке и в подтверждении должен называть один и тот же ползунок.
    private string RepeatDetail => KeyRepeatAction(!IsOn) is { } action ? $" {action}." : "";

    internal string? KeyRepeatAction(bool on)
    {
        if (Tweak.Id != "FAST_KEY_REPEAT") return null;
        var affected = on ? Tweak.Values.Zip(Reading.Values)
            .Select(v => v.Second != StateValue.Str(v.First.On)).ToArray() : Reading.OwnedValues;
        return (on, affected) switch
        {
            (true, [true, false]) => "Автоповтор клавиш: минимальная задержка",
            (true, [false, true]) => "Автоповтор клавиш: максимальная скорость",
            (true, [true, true]) => "Автоповтор клавиш: минимальная задержка и максимальная скорость",
            (false, [true, false]) => "Автоповтор клавиш: вернуть прежнюю задержку",
            (false, [false, true]) => "Автоповтор клавиш: вернуть прежнюю скорость",
            (false, [true, true]) => "Автоповтор клавиш: вернуть прежние задержку и скорость",
            _ => throw new InvalidOperationException("Настройки автоповтора изменились. Проверьте список."),
        };
    }

    [ObservableProperty] private string? _error;

    // Отображаем результат чтения, а не желаемое состояние переключателя.
    public bool IsOn
    {
        get => Reading.IsOn;
        set { if (value != IsOn) _owner.Toggle(this, value); }
    }

    internal void Update(TweakReading reading, string? error)
    {
        Reading = reading;
        Error = error;
        OnPropertyChanged(nameof(IsOn));
        OnPropertyChanged(nameof(IsAvailable));
        OnPropertyChanged(nameof(IsExternal));
        OnPropertyChanged(nameof(CanToggle));
        OnPropertyChanged(nameof(ApplyText));
        OnPropertyChanged(nameof(ImpactText));
        OnPropertyChanged(nameof(ShowRecommendation));
    }
}

public sealed partial class TweakGroup : ObservableObject
{
    public required string Title { get; init; }
    public required string Icon { get; init; }
    public required IReadOnlyList<TweakItem> Items { get; init; }
    [ObservableProperty] private string? _counter;
    internal void Recount() => Counter = $"включено {Items.Count(i => i.IsAvailable && i.IsOn)} из {Items.Count(i => i.IsAvailable)}";
}

/// <summary>Ручные переключатели Windows. Состояние читается отдельно от применения через TweakService.</summary>
public sealed partial class TweaksViewModel : PageViewModel
{
    private sealed record JournalView(ILookup<string, ChangeRecord> Layers);
    private readonly List<TweakItem> _items = [];
    private PageViewModel? _page;
    private TuneSession? _session;
    private int _revision;
    private bool _switching;

    public TweaksViewModel(MainViewModel main) : base(main) { }
    public override string Title => "Твики";
    public ObservableCollection<TweakGroup> Groups { get; } = new();
    [ObservableProperty] private bool _needsExplorerRestart;
    [ObservableProperty] private string? _pendingText;
    [ObservableProperty] private string? _summary;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(EnableRecommendedCommand), nameof(DisableAllCommand), nameof(OpenResourceControlsCommand))]
    private bool _isBusy;
    [ObservableProperty] private string? _search;
    partial void OnSearchChanged(string? value) => Filter();
    public bool NothingFound => Groups.Count == 0;
    public string ConfigPath { get; set; } = Path.Combine(AppContext.BaseDirectory, "opti-tweaks.json");

    private IEnumerable<TweakItem> Visible => Groups.SelectMany(g => g.Items);
    private bool IsCurrent => ReferenceEquals(_page, Main.CurrentPage) && ReferenceEquals(_session, Main.Session);
    private bool CanAct => !IsBusy && !_switching && IsCurrent;
    private bool CanRecommend => !IsBusy && IsCurrent && Visible.Any(i => i.Recommended && i.CanToggle && !i.IsOn);
    private bool CanUndo => !IsBusy && IsCurrent && _items.Any(i => i.CanToggle && i.IsOn);
    public string RecommendedLabel => $"Посмотреть рекомендации ({Visible.Count(i => i.Recommended && i.CanToggle && !i.IsOn)})…";
    public string UndoLabel => $"Откат твиков ({_items.Count(i => i.CanToggle && i.IsOn)})…";

    // Владение определяет только сервис. Номера активных слоёв нужны для проверки актуальности согласия.
    // Только показ списка пропускает историю. Проверки перед операциями по-прежнему читают весь журнал.
    private JournalView? ReadJournal(bool forDisplay = false)
    {
        try
        {
            var journal = Main.Services.Journal;
            var records = forDisplay ? journal.GetActiveRegistryLayers() : journal.GetAll();
            return new(records
                .Where(r => !r.RolledBack && r.Type == ChangeType.Registry)
                .ToLookup(r => r.Target, StringComparer.OrdinalIgnoreCase));
        }
        catch { return null; }
    }

    private TweakReading Read(Tweak t, JournalView? journal)
    {
        int build = Main.Services.OsBuild;
        if (t.MinBuild > 0 && build <= 0)
            return TweakReading.Unknown($"Сборка Windows неизвестна. Нужна сборка {t.MinBuild} или новее.");
        if (!Main.Services.Tweaks.IsAvailable(t, build))
            return TweakReading.Unknown(t.Id == "NO_SEARCH_BOX" ? "Для этой сборки Windows режим поиска на панели задач не подтверждён."
                : $"Нужна сборка Windows {t.MinBuild} или новее. Установлена: {build}.");
        if (journal is null) return TweakReading.Unknown("Журнал Opti недоступен. Нельзя проверить возможность отката.");
        try
        {
            // IsOn возвращает false и при ошибке. Для экрана различаем отсутствие значения и отказ чтения.
            var registry = Main.Services.Workflow.BackendsForRollback.Get(ChangeType.Registry);
            var targets = t.Values.Select(v => Targets.Reg(v.Key, v.Name)).ToArray();
            var values = targets.Select(registry.Read).ToArray();
            int matching = 0;
            for (int i = 0; i < values.Length; i++)
            {
                if (!values[i].Exists) continue;
                if (values[i].Kind != t.Values[i].Kind || values[i].Value is null)
                    return TweakReading.Unknown("Неожиданный формат значения. Opti не будет его заменять.");
                if (values[i].Value == t.Values[i].On) matching++;
            }
            // Владение и номера слоёв берём из одного снимка, отдельно для каждой настройки.
            var owned = targets.Select(key => journal.Layers[key].Any(r => TweakService.Owns(t, r))).ToArray();
            string? conflict = owned.Contains(true) && matching != values.Length
                ? "Значения отличаются от записи Opti. Проверьте изменения в «Истории»." : null;
            return new(values, targets.SelectMany(key => journal.Layers[key]).Select(r => r.Id).ToArray(), owned, matching,
                conflict, t.Id == "NO_SEARCH_BOX" ? build : 0);
        }
        catch { return TweakReading.Unknown("Не удалось прочитать настройку. Обновите список перед изменением."); }
    }

    private bool CanOpenResourceControls() => !IsBusy && !_switching && ReferenceEquals(Main.CurrentPage, this);

    [RelayCommand(CanExecute = nameof(CanOpenResourceControls))]
    private void OpenResourceControls()
    {
        if (CanOpenResourceControls()) Main.OpenResourceControls();
    }

    public override void OnShown() => Load();

    [RelayCommand]
    private void Refresh() { if (!IsBusy) Load(); }

    public void Load()
    {
        if (ReferenceEquals(_page, this) && !ReferenceEquals(Main.CurrentPage, this)) return;
        _page = Main.CurrentPage;
        _session = Main.Session;
        var journal = ReadJournal(forDisplay: true);
        _items.Clear();
        foreach (var t in TweakCatalog.All)
            _items.Add(new TweakItem(this, t, Read(t, journal)));
        Filter();
    }

    private void Filter()
    {
        _revision++;
        var q = Search?.Trim();
        Groups.Clear();
        foreach (var g in _items.Where(i => string.IsNullOrEmpty(q) || i.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
                     || i.Description.Contains(q, StringComparison.OrdinalIgnoreCase)).GroupBy(i => i.Tweak.Category))
            Groups.Add(new TweakGroup
            {
                Title = TweakCatalog.CategoryTitle(g.Key), Icon = TweakCatalog.CategoryIcon(g.Key), Items = g.ToList(),
            });
        UpdateSummary();
        OnPropertyChanged(nameof(NothingFound));
    }

    private void UpdateSummary()
    {
        var available = Visible.Where(i => i.IsAvailable).ToArray();
        Summary = $"Включено {available.Count(i => i.IsOn)} из {available.Length} · без записи Opti: {available.Count(i => i.IsExternal)}"
                  + $" · недоступно: {Visible.Count() - available.Length}";
        foreach (var g in Groups) g.Recount();
        OnPropertyChanged(nameof(RecommendedLabel));
        OnPropertyChanged(nameof(UndoLabel));
        EnableRecommendedCommand.NotifyCanExecuteChanged();
        DisableAllCommand.NotifyCanExecuteChanged();
    }

    internal void Toggle(TweakItem item, bool on)
    {
        if (!CanAct || !Visible.Contains(item) || !item.CanToggle)
        {
            item.Update(item.Reading, "Переключение недоступно. Проверьте список.");
            return;
        }
        _switching = true;
        try { Apply([item], on, out _); }
        finally { _switching = false; }
    }

    private const string Changed = "Состояние изменилось. Проверьте обновлённый список.";

    private bool RefreshChangedRows(TweakItem[] selected, JournalView? journal)
    {
        bool stale = false;
        foreach (var i in selected)
        {
            var current = Read(i.Tweak, journal);
            if (i.Reading.SameAs(current)) continue;
            i.Update(current, Changed);
            stale = true;
        }
        if (stale) UpdateSummary();
        return stale;
    }

    private bool Apply(TweakItem[] selected, bool on, out int matchedWithoutWrite)
    {
        matchedWithoutWrite = 0;
        // Проверяем весь одобренный набор до первой записи, а не по очереди в ходе отката.
        var journal = ReadJournal();
        if (RefreshChangedRows(selected, journal))
        {
            Main.ShowMessage(Changed + " Ничего не изменено.", true);
            return false;
        }

        var errors = new string?[selected.Length];
        var receipts = new RollbackReport?[selected.Length];
        var noWrite = new bool[selected.Length];
        for (int k = 0; k < selected.Length; k++)
        {
            var i = selected[k];
            // Набор не атомарен. Перед очередным пунктом проверяем и значение, и слой в журнале.
            if (!IsCurrent || !StillCurrent(i, journal))
            {
                Array.Fill(errors, Changed, k, selected.Length - k);
                break;
            }
            errors[k] = Change(i, on, out receipts[k], out noWrite[k]);
        }
        journal = ReadJournal();
        for (int k = 0; k < selected.Length; k++)
        {
            var i = selected[k];
            var after = Read(i.Tweak, journal);
            // Сервис не писал ни при совпадении, ни при сохранении другой политики.
            // Только повторное чтение отличает совпадение от неподтверждённого запроса.
            if (noWrite[k] && after.Blocked is null && after.IsOn)
                matchedWithoutWrite++;
            else if (after.Blocked is not null || after.IsOn != on || after.Owned != on)
                errors[k] ??= "Не удалось подтвердить результат. Проверьте журнал Opti.";
            else if (!on && errors[k] is null && !UndoStillMatches(i, after, receipts[k]))
                errors[k] = "Не удалось подтвердить значение после отката. Проверьте текущее состояние.";
            i.Update(after, errors[k]);
        }
        UpdateSummary();
        return true;
    }

    // Несколько разных значений могут выглядеть как «выключено». Пока шёл откат
    // других пунктов, пользователь мог снова изменить уже восстановленную настройку.
    private static bool UndoStillMatches(TweakItem item, TweakReading after, RollbackReport? receipt)
    {
        var reviewed = item.Reading;
        if (receipt is null || receipt.Restored.Count != reviewed.OwnedValues.Count(owned => owned)) return false;
        for (int i = 0; i < reviewed.OwnedValues.Length; i++)
        {
            if (!reviewed.OwnedValues[i]) continue;
            var value = item.Tweak.Values[i];
            var target = Targets.Reg(value.Key, value.Name);
            var row = receipt.Restored.Find(r => string.Equals(r.Target, target, StringComparison.OrdinalIgnoreCase));
            if (row is null || !reviewed.Layers.Contains(row.Id) ||
                !receipt.RestoredValues.TryGetValue(row.Id, out var restored) || after.Values[i] != restored) return false;
        }
        return true;
    }

    private bool StillCurrent(TweakItem item, JournalView? journal)
    {
        if (journal is null) return false;
        try
        {
            // Запрос верхнего слоя использует индекс. Цепочку из нескольких слоёв сверяем целиком.
            foreach (var value in item.Tweak.Values)
            {
                var key = Targets.Reg(value.Key, value.Name);
                var layers = journal.Layers[key];
                if (layers.Skip(1).Any()) return item.Reading.SameAs(Read(item.Tweak, ReadJournal()));
                var latest = Main.Services.Journal.GetActiveLatest(ChangeType.Registry, key);
                if (latest?.Id != layers.SingleOrDefault()?.Id) return false;
            }
            return item.Reading.SameAs(Read(item.Tweak, journal));
        }
        catch { return false; }
    }

    private string? Change(TweakItem item, bool on, out RollbackReport? receipt, out bool noWrite)
    {
        receipt = null;
        noWrite = false;
        var t = item.Tweak;
        try
        {
            if (on)
            {
                bool changed = t.Id switch
                {
                    "NO_GAMEBAR_BUTTON" or "NO_TRANSPARENCY" =>
                        Main.Services.Tweaks.EnableReviewedImmediateGaming(t, item.Reading.Values.Single()),
                    "FAST_KEY_REPEAT" => Main.Services.Tweaks.EnableReviewedKeyRepeat(item.Reading.Values),
                    "DARK_THEME" => Main.Services.Tweaks.EnableReviewedTheme(item.Reading.Values),
                    "NO_RECENT_IN_QUICK_ACCESS" => Main.Services.Tweaks.EnableReviewedExplorerRecent(item.Reading.Values),
                    "EXPLORER_SEPARATE_PROCESS" => Main.Services.Tweaks.EnableReviewedExplorerProcess(item.Reading.Values.Single()),
                    "EXPLORER_FULL_PATH" => Main.Services.Tweaks.EnableReviewedExplorerFullPath(item.Reading.Values.Single()),
                    "NUMLOCK_ON" => Main.Services.Tweaks.EnableReviewedNumLock(item.Reading.Values.Single()),
                    "PRINTSCREEN_SNIPPING" => Main.Services.Tweaks.EnableReviewedPrintScreen(item.Reading.Values.Single(), Main.Services.OsBuild),
                    "FAST_MENUS" => Main.Services.Tweaks.EnableReviewedMenuDelay(item.Reading.Values.Single()),
                    "INSTANT_MINIMIZE" => Main.Services.Tweaks.EnableReviewedMinimize(item.Reading.Values.Single()),
                    "NO_SEARCH_BOX" => Main.Services.Tweaks.EnableReviewedTaskbarSearch(item.Reading.Values.Single(),
                        Main.Services.OsBuild == item.Reading.SearchBuild ? item.Reading.SearchBuild : throw new ChangeAbortedException(Changed)),
                    "NO_TASKVIEW_BUTTON" => Main.Services.Tweaks.EnableReviewedTaskView(item.Reading.Values.Single()),
                    _ => Main.Services.Tweaks.EnableIfNeeded(t),
                };
                noWrite = !changed;
                if (changed) Note(t.ApplyMode);
                return null;
            }
            var report = Main.Services.Tweaks.DisableOwned(t);
            if (report is null) return "Нет активной записи Opti. Настройка оставлена без изменений.";
            if (report.Restored.Count > 0) Note(t.ApplyMode);
            if (report.Errors.Count > 0) return "Не удалось: " + string.Join("; ", report.Errors);
            if (report.SkippedChangedExternally.Count > 0 || report.SkippedSupersededBy.Count > 0)
                return "Значения, изменённые позже, оставлены без изменений.";
            if (report.Restored.Count == 0) return "Откат не подтверждён.";
            receipt = report;
            return null;
        }
        catch (Exception ex) { return "Не удалось: " + ex.Message; }
    }

    private readonly HashSet<TweakApplyMode> _pending = [];

    private void Note(TweakApplyMode mode)
    {
        if (mode == TweakApplyMode.Immediate || !_pending.Add(mode)) return;
        NeedsExplorerRestart = _pending.Contains(TweakApplyMode.RestartExplorer);
        var notes = new List<string>();
        if (NeedsExplorerRestart)
            notes.Add("Дождитесь окончания копирования и перемещения файлов. Затем перезапустите Проводник вручную или заново войдите в Windows.");
        if (_pending.Contains(TweakApplyMode.SignOut))
            notes.Add("Часть изменений вступит в силу после выхода из системы и повторного входа.");
        if (_pending.Contains(TweakApplyMode.Reboot))
            notes.Add("Часть изменений вступит в силу после перезагрузки ПК.");
        PendingText = string.Join("\n", notes);
    }

    [RelayCommand(CanExecute = nameof(CanRecommend))]
    private async Task EnableRecommendedAsync()
    {
        if (!CanAct) return;
        await ReviewAsync(Visible.Where(i => i.Recommended).ToArray(), true, "Рекомендуемые твики",
            "Только рекомендации из текущего списка с учётом поиска. Ничего не выключится.", "Включено рекомендаций");
    }

    [RelayCommand(CanExecute = nameof(CanUndo))]
    private async Task DisableAllAsync()
    {
        if (!CanAct) return;
        await ReviewAsync(_items.ToArray(), false, "Откатить твики Opti?",
            "Весь список, включая скрытые поиском твики. Вернутся только значения этих твиков, изменённые Opti во всех сеансах. Это не сброс Windows.",
            "Выключено твиков");
    }

    [RelayCommand]
    private void ExportConfig()
    {
        if (!CanAct) return;
        try
        {
            var path = Path.GetFullPath(ConfigPath);
            var previous = InspectConfig(path);
            var journal = ReadJournal();
            var ids = new List<string>();
            foreach (var t in TweakCatalog.All.Where(t => Main.Services.Tweaks.IsAvailable(t, Main.Services.OsBuild)))
            {
                var reading = Read(t, journal);
                if (reading.Blocked is not null)
                {
                    Main.ShowMessage($"Набор не сохранён: {t.Title}. {reading.Blocked}", true);
                    return;
                }
                if (reading.IsOn) ids.Add(t.Id);
            }
            PublishConfig(path, previous, ids);
            Main.ShowMessage($"Набор сохранён ({ids.Count}): {path}. Это список включённых твиков, не резервная копия.");
        }
        catch { Main.ShowMessage("Не удалось сохранить набор. Проверьте файл, доступ к папке и свободное место.", true); }
    }

    private readonly record struct ConfigStamp(FileAttributes Flags, long Bytes, DateTime Created, DateTime Written);

    // Только метаданные: сохранение не должно читать или перезаписывать содержимое прежнего файла на месте.
    private static ConfigStamp? InspectConfig(string path)
    {
        var folder = new DirectoryInfo(Path.GetDirectoryName(path)!);
        if (!folder.Exists || (folder.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline |
            FileAttributes.Device | FileAttributes.ReadOnly)) != 0) throw new IOException();
        FileAttributes flags;
        try { flags = File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        const FileAttributes ordinary = FileAttributes.Normal | FileAttributes.Archive | FileAttributes.NotContentIndexed;
        if ((flags & ~ordinary) != 0) throw new IOException();
        var file = new FileInfo(path);
        return new(flags, file.Length, file.CreationTimeUtc, file.LastWriteTimeUtc);
    }

    private static void PublishConfig(string path, ConfigStamp? previous, List<string> ids)
    {
        // За время проверки твиков файл мог измениться или появиться впервые.
        if (InspectConfig(path) != previous) throw new IOException();
        var temp = Path.Combine(Path.GetDirectoryName(path)!, $".opti-tweaks-{Guid.NewGuid():N}.tmp");
        var stage = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (stage)
            {
                JsonSerializer.Serialize(stage, ids, new JsonSerializerOptions { WriteIndented = true });
                stage.Flush(flushToDisk: true);
            }

            if (previous is null) File.Move(temp, path);
            else
            {
                if (InspectConfig(path) != previous) throw new IOException();
                // Право создавать файлы в папке не означает права записи в существующий набор.
                using (File.Open(path, FileMode.Open, FileAccess.Write, FileShare.Read)) { }
                File.Replace(temp, path, null);
            }
        }
        catch
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    [RelayCommand]
    private async Task ImportConfigAsync()
    {
        if (!CanAct) return;
        List<string> ids;
        try
        {
            if (!File.Exists(ConfigPath)) { Main.ShowMessage($"Файл набора не найден: {ConfigPath}.", true); return; }
            using var file = File.OpenRead(ConfigPath);
            if (file.Length > 64 * 1024) throw new InvalidDataException("Размер набора превышает 64 КБ.");
            ids = JsonSerializer.Deserialize<List<string>>(file) ?? throw new InvalidDataException("Ожидается список твиков.");
        }
        catch (Exception ex) { Main.ShowMessage("Файл набора не читается: " + ex.Message, true); return; }
        var wanted = new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase);
        var known = _items.Where(i => wanted.Contains(i.Tweak.Id)).ToArray();
        // Иначе уже включённая или недоступная при открытии страницы настройка
        // может не попасть ни в просмотр набора, ни в проверку перед записью.
        if (known.Length > 0 && RefreshChangedRows(known, ReadJournal()))
        {
            Main.ShowMessage("Список обновлён. Ничего не изменено. Загрузите набор ещё раз для проверки.", true);
            return;
        }
        await ReviewAsync(known, true, "Загрузить набор?",
            "Весь набор из файла без учёта поиска. Включатся только новые твики. Остальные твики не изменятся.",
            "Включено из набора", wanted.Count - known.Length);
    }

    private static string ReviewTitle(TweakItem item, bool on)
    {
        if (item.Tweak.Id == "NO_SEARCH_BOX")
            return on ? item.TaskbarSearchAction! : "Вернуть прежнюю настройку поиска на панели задач";
        if (item.KeyRepeatAction(on) is { } repeat) return repeat;
        if (item.Tweak.Id != "NO_RECENT_IN_QUICK_ACCESS") return item.Title;
        if (!on)
        {
            var owned = item.Tweak.Values.Zip(item.Reading.OwnedValues)
                .Where(pair => pair.Second).Select(pair => pair.First.Name).ToArray();
            return owned switch
            {
                ["ShowFrequent"] => "Проводник: вернуть прежнюю настройку показа часто используемых папок",
                ["ShowRecent"] => "Проводник: вернуть прежнюю настройку показа недавних файлов",
                ["ShowRecent", "ShowFrequent"] => "Проводник: вернуть настройки показа недавних файлов и часто используемых папок",
                _ => throw new InvalidOperationException(Changed),
            };
        }
        // Набор хранит один ID, но на этом ПК один из двух флагов уже может совпадать.
        // Используем тот же снимок, который сверяется после подтверждения и перед записью.
        var hidden = StateValue.DWord(0);
        var pending = item.Tweak.Values.Zip(item.Reading.Values)
            .Where(pair => pair.Second != hidden).Select(pair => pair.First.Name).ToArray();
        return pending switch
        {
            ["ShowFrequent"] => "Скрыть часто используемые папки на главной Проводника",
            ["ShowRecent"] => "Скрыть недавние файлы на главной Проводника",
            ["ShowRecent", "ShowFrequent"] => "Скрыть недавние файлы и часто используемые папки на главной Проводника",
            _ => throw new InvalidOperationException(Changed),
        };
    }

    private async Task ReviewAsync(TweakItem[] candidates, bool on, string title, string intro, string result, int unknown = 0)
    {
        int revision = _revision;
        var pending = candidates.Where(i => i.CanToggle && i.IsOn != on).ToArray();
        if (!on && pending.Any(i => i.Reading.OwnedValues.Contains(false)))
            result = "Твиков с подтверждённым откатом";
        int unavailable = candidates.Count(i => !i.IsAvailable);
        int external = candidates.Count(i => i.IsExternal);
        var skipped = (unknown > 0 ? $" Неизвестных: {unknown}." : "") + (unavailable > 0 ? $" Недоступно: {unavailable}." : "")
                      + (external > 0 ? $" Пропущено без записи Opti: {external}." : "");
        if (pending.Length == 0)
        {
            Main.ShowMessage((on ? "Включать нечего." : "Нет доступных изменений Opti для отката.") + skipped);
            return;
        }

        IsBusy = true;
        try
        {
            // Диалог Windows без прокрутки. До согласия с последней страницей ничего не записываем.
            var pages = pending.Chunk(6).ToArray();
            for (int p = 0; p < pages.Length; p++)
            {
                var heading = title + (pages.Length > 1 ? $" ({p + 1} из {pages.Length})" : "");
                var list = string.Join("\n", pages[p].Select(i => $"• {ReviewTitle(i, on)}\n   {i.ImpactText}"
                    + (i.ShowEvidence ? $" · {i.EvidenceText}" : "")
                    + (on && i.Tweak.Id == "EXPLORER_FULL_PATH" ? $"\n   {i.Description}" : "")));
                var question = p + 1 < pages.Length ? "Продолжить просмотр? Пока ничего не изменено."
                    : $"{(on ? "Включить" : "Откатить")} все перечисленные твики ({pending.Length})?";
                bool approved = await Main.Services.ConfirmAsync(heading, $"{intro}{skipped}\n\n{list}\n\n{question}");
                if (!approved || revision != _revision || !IsCurrent)
                {
                    Main.ShowMessage("Операция отменена. Ничего не изменено.");
                    return;
                }
            }

            if (!Apply(pending, on, out int matched)) return;
            var neutral = matched > 0 ? $" Совпало без записи в этом запуске: {matched}." : "";
            var failed = pending.Where(i => i.Error is not null).Select(i => i.Title).ToArray();
            var warning = failed.Length == 0 ? "" : $" Не подтверждено: {failed.Length}. Проверьте: {string.Join(", ", failed.Take(2))}"
                                                     + (failed.Length > 2 ? " и другие." : ".");
            Main.ShowMessage($"{result}: {pending.Length - failed.Length - matched}." + neutral + skipped + warning, failed.Length > 0);
        }
        catch (Exception ex) { Main.ShowMessage("Не удалось завершить операцию: " + ex.Message, true); }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private void OpenLink(string? url)
    {
        if (CanAct && url?.StartsWith("https://learn.microsoft.com/", StringComparison.Ordinal) == true && Visible.Any(i => i.Link == url))
            Main.Services.OpenPath(url);
    }
}
