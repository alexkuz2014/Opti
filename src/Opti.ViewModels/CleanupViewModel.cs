using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Opti.Core.Profile;
using Opti.Workflow.Cleanup;

namespace Opti.ViewModels;

public sealed record SpaceFileRow(string RelativePath, long Bytes, double Share, bool HasTotal = true)
{
    public string Name => Path.GetFileName(RelativePath);
    public string? Subfolder => Path.GetDirectoryName(RelativePath);
    public string SizeText => SizeFormat.Bytes(Bytes);
    public string ShareText => !HasTotal ? "—" : Share is > 0 and < 0.1 ? "<0,1%" : $"{Share:0.#}%";
}

/// <summary>Доли считаются от всех измеренных файлов, а не от первой страницы или ёмкости диска.</summary>
public sealed record SpaceOverview(string Title, string Summary, string Tone, IReadOnlyList<SpaceFileRow> Files, string? Remainder = null)
{
    public bool HasSize => Files.Any(f => f.HasTotal);

    public static SpaceOverview From(SpaceScanResult scan)
    {
        bool partial = scan.LimitReached || scan.Skipped > 0;
        var rows = scan.Largest.Select(f => new SpaceFileRow(f.RelativePath, f.Bytes,
            scan.Bytes == 0 ? 0 : 100.0 * f.Bytes / scan.Bytes, scan.Bytes > 0)).ToArray();
        string summary = scan.FileCount > 0
            ? $"Проверено файлов: {scan.FileCount:N0} · {SizeFormat.Bytes(scan.Bytes)}. Показано: {rows.Length}."
            : partial ? "Размер файлов оценить не удалось." : "В папке и подпапках файлов не найдено.";
        if (scan.Skipped > 0)
            summary += $" Пропущено объектов: {scan.Skipped:N0}. Ссылки, недоступные и слишком глубокие пути не входят в сумму.";
        if (scan.LimitReached)
            summary += " Достигнут лимит поиска. Для уточнения укажите подпапку.";
        string? rest = rows.Length < scan.FileCount
            ? $"Остальные проверенные файлы: {scan.FileCount - rows.Length:N0} · {SizeFormat.Bytes(scan.Bytes - rows.Sum(r => r.Bytes))}"
            : null;
        return new(partial ? "Папка проверена частично" : "Поиск завершён", summary,
            partial ? Palette.Warn : Palette.Accent, rows, rest);
    }
}

/// <summary>Сводка не заменяет свежий замер диска и не меняет отмеченные категории.</summary>
public sealed record MaintenanceSummary(string Title, string Tone, string NextStep, string Source,
    string WindowsSpace, string Startup, string Categories)
{
    internal static MaintenanceSummary From(MaintenanceAssessment report, DateTimeOffset? estimatedAt, int measured, bool needsFreshEstimate = false)
    {
        var volume = report.WindowsVolume;
        var startup = report.Startup;
        string disk = volume is null ? "Том Windows: доступное место не подтверждено."
            : $"Том Windows {volume.Letter} · доступно {VolumeSpace.Number(volume.FreeGb)} ГБ из {VolumeSpace.Number(volume.SizeGb)} ГБ."
                + (volume.BelowGuide ? $" До ориентира 10 % не хватает {VolumeSpace.Number(volume.GapGb)} ГБ." : "");
        string login = startup is null ? "Автозагрузка: нет данных о доступных записях."
            : $"Автозагрузка: включено {startup.Enabled} из {startup.Observed} видимых записей."
                + (startup.Partial ? " Список неполный." : "")
                + (startup.Enabled == 0 ? "" : $" Для проверки в профиле пользователя: {startup.UserCandidates}.")
                + (startup.Enabled > startup.UnknownImpact ? $" Отмечено высокое влияние: {startup.HighImpact}." : "")
                + (startup.UnknownImpact > 0 ? $" Влияние не оценено: {startup.UnknownImpact}." : "");

        string source = (report.AnalyzedAt is { } time ? $"Анализ: {time.LocalDateTime:dd.MM.yyyy HH:mm}" : "Нет даты анализа")
            + (estimatedAt is { } at ? $" · Оценка категорий: {at.LocalDateTime:dd.MM.yyyy HH:mm}" : "");
        var sizes = new List<string>();
        static string Describe(MaintenanceCategory item) => $"{item.Title} · {SizeFormat.Bytes(item.Bytes)}";
        if (report.LargestStandard is { } basic) sizes.Add("Стандартные: " + Describe(basic));
        if (report.LargestOptional is { } extra) sizes.Add("С особыми условиями: " + Describe(extra));
        if (report.LargestManual is { } manual) sizes.Add("Только вручную: " + Describe(manual));
        string categories = needsFreshEstimate ? "Размеры категорий нужно пересчитать."
            : estimatedAt is null ? "Оценки категорий обновляются."
            : measured == 0 ? "Размеры категорий не удалось оценить."
            : sizes.Count == 0 ? "Во всех измеренных категориях оценка равна нулю."
            : "Крупнейшие из измеренных категорий по группам:\n" + string.Join("\n", sizes);

        var (title, tone, next) = report.Priority switch
        {
            MaintenancePriority.WindowsSpace => ("Сначала проверьте свободное место", Palette.Warn,
                $"При анализе на {volume!.Letter} было доступно {VolumeSpace.Number(volume.FreeGb)} ГБ (меньше 10 %). Проверьте этот том: «Параметры» → «Система» → «Память»."),
            MaintenancePriority.Startup => ("Проверьте автозагрузку при входе", Palette.Accent,
                $"При анализе найдено включённых записей: {startup!.Enabled}." +
                (startup.HighImpact >= 3 ? $" С высоким влиянием: {startup.HighImpact}." : "") +
                (startup.Partial ? " Список неполный." : "") +
                " В Диспетчере задач сравните «Влияние на запуск». Оставьте автозапуск у нужных программ."),
            _ when report.LargestStandard is { } first => ("С чего начать проверку", Palette.Accent,
                $"Среди измеренных стандартных категорий больше всего занимает «{first.Title}»: {SizeFormat.Bytes(first.Bytes)}. Проверьте её описание и выбор ниже."),
            _ when report.LargestManual is { } review => ("Проверьте файлы вручную", Palette.Accent,
                $"{Describe(review)}. Найдите этот пункт в разделе «Проверьте сами». Opti его не очищает."),
            _ when report.LargestOptional is { } optional => ("Проверьте условия очистки", Palette.Neutral,
                $"{Describe(optional)}. Сначала прочтите предупреждение. Очищать эту категорию только из-за размера не стоит."),
            MaintenancePriority.NeedAnalysis => ("Не хватает данных для оценки", Palette.Neutral,
                "Чтобы проверить диск и автозагрузку, на главной нажмите «Только проверить»."),
            _ => ("Сводка обслуживания", Palette.Neutral, "Для проверки конкретной папки воспользуйтесь поиском крупных файлов ниже."),
        };
        return new(title, tone, next, source, disk, login, categories);
    }
}

public sealed partial class CleanupItem : ObservableObject
{
    public CleanupItem(ICleanupTarget t)
    {
        Target = t;
        IsManual = t.IsManual;
        _isChecked = IsAutomatic && t.DefaultSelected;
    }

    public ICleanupTarget Target { get; }
    public string Title => Target.Title;
    public string Description => Target.Description;
    public string? Caution => Target.Caution;
    public bool IsManual { get; }
    public bool IsAutomatic => !IsManual;
    internal CleanupEstimate? Preview { get; private set; }
    public bool CanSelect => IsAutomatic && Measured && Bytes > 0 && Files > 0 &&
                             Preview?.Bytes == Bytes && Preview.Files == Files;
    public string ManualActionText => Target.ManualActionText;
    public string ManualLabel => $"{ManualActionText}: {Title}";
    public ObservableCollection<CleanupDetail> Details { get; } = new();
    public string? Warning => Target.WarnAboveBytes is { } t && Bytes > t ? Target.WarnText : null;

    [ObservableProperty] private bool _isChecked;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanSelect), nameof(Warning))] private long _bytes;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanSelect))] private int _files;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanSelect))] private bool _measured;
    [ObservableProperty] private string _sizeText = "…";
    [ObservableProperty] private string? _countText;
    [ObservableProperty] private string? _lastResult;

    internal void RetirePreview()
    {
        // Only this item's exact snapshot is ours to release. A newer estimate
        // from another owner is not consumed or used for deletion.
        if (Target is FolderCleanupTarget folder) folder.DiscardPreview(Preview);
        Preview = null;
        Measured = false;
        Details.Clear();
        Bytes = 0;
        Files = 0;
        CountText = null;
        SizeText = Target.CanEstimate ? "Пересчитайте" : "Только просмотр";
        IsChecked = false;
    }

    internal async Task MeasureAsync(Func<bool> mayStart)
    {
        Measured = false;
        Preview = null;
        Details.Clear();
        SizeText = "…";
        CountText = null;
        Bytes = 0;
        Files = 0;
        if (!Target.CanEstimate)
        {
            SizeText = "Только просмотр";
            IsChecked = false;
            return;
        }
        // Presentation notifications above can synchronously navigate away.
        if (!mayStart()) return;
        try
        {
            var e = await Target.EstimateAsync();
            if (e.Bytes < 0 || e.Files < 0) throw new InvalidDataException();
            foreach (var d in Target.Details) Details.Add(d);
            Bytes = e.Bytes;
            Files = e.Files;
            SizeText = SizeFormat.Bytes(e.Bytes);
            CountText = $"Объектов: {Files:N0}" + (Details.Count > 0 && Details.Count < Files ? $" · в списке: {Details.Count}" : "");
            Preview = e;
            Measured = true;
        }
        catch (Exception ex)
        {
            Details.Clear();
            SizeText = "Нет оценки";
            CountText = ex is UnauthorizedAccessException or System.Security.SecurityException
                ? "Нет доступа" : "Не удалось проверить";
        }
        if (!CanSelect) IsChecked = false;
    }
}

/// <summary>Поиск крупных файлов не добавляет их в очистку. Каждая категория требует подтверждения своей одноразовой оценки.</summary>
public sealed partial class CleanupViewModel : PageViewModel
{
    private bool _estimated;
    private bool _everPresented, _pagePresented, _retireWhenSettled, _needsFreshEstimate;
    private long _selectionVersion;
    private readonly Func<CleanupDiskReading?> _readDisk;
    public CleanupViewModel(MainViewModel main) : this(main, CleanupDiskReading.ReadWindows) { }
    public CleanupViewModel(MainViewModel main, Func<CleanupDiskReading?> readDisk) : base(main)
    {
        _readDisk = readDisk;
        main.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(MainViewModel.CurrentPage) || !_pagePresented || ReferenceEquals(main.CurrentPage, this)) return;
            _pagePresented = false;
            _selectionVersion++; // a leave/return cannot revive an earlier approval
            _needsFreshEstimate = _retireWhenSettled = true;
            // Estimation may hold a target lock. Never block navigation waiting
            // for it or interrupt a category already explicitly executing. Its
            // existing operation finally releases the presentation when settled.
            if (!IsBusy) ReleaseRetiredPreviews();
            NotifyPreviewCommands();
        };
    }
    public override string Title => "Очистка";

    public ObservableCollection<CleanupItem> Items { get; } = new();
    public ObservableCollection<CleanupItem> AutoItems { get; } = new();
    public ObservableCollection<CleanupItem> ManualItems { get; } = new();

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsIdle))]
    [NotifyCanExecuteChangedFor(nameof(CleanCommand), nameof(EstimateCommand), nameof(SelectAllCommand), nameof(ReviewStartupCommand))]
    private bool _isBusy;
    public bool IsIdle => !IsBusy;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(ScanSpaceCommand))] private bool _isCleaning;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(CleanCommand), nameof(ReviewStartupCommand))] private bool _isScanning;
    [ObservableProperty] private string? _coverageText;
    [ObservableProperty] private string? _totalText;
    [ObservableProperty] private string _selectAllText = "Выбрать доступные";
    [ObservableProperty] private string? _resultTitle;
    [ObservableProperty] private string? _resultText;
    [ObservableProperty] private string? _diskSpaceObservation;
    [ObservableProperty] private string _resultTone = Palette.Neutral;

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(ScanSpaceCommand))] private string _spacePath = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SpaceSummary), nameof(SpaceFiles))]
    private SpaceOverview? _space;
    public string? SpaceSummary => Space?.Summary;
    public IReadOnlyList<SpaceFileRow> SpaceFiles => Space?.Files ?? [];

    [ObservableProperty] private MaintenanceSummary? _maintenance;
    private DateTimeOffset? _estimatedAt;

    private void UpdateMaintenance()
    {
        MaintenanceCategory[] measured = _estimatedAt is null || _needsFreshEstimate ? [] : Items.Where(i => i.Measured)
            .Select(i => new MaintenanceCategory(i.Title, i.Bytes, i.Files, i.IsManual,
                i.IsAutomatic && (!i.Target.DefaultSelected || !string.IsNullOrWhiteSpace(i.Caution)))).ToArray();
        Maintenance = MaintenanceSummary.From(MaintenanceAssessment.Assess(Main.Session?.Profile, measured), _estimatedAt, measured.Length, _needsFreshEstimate);
    }

    private bool CanReviewStartup() => IsIdle && !IsScanning;

    [RelayCommand(CanExecute = nameof(CanReviewStartup))]
    private void ReviewStartup()
    {
        if (!CanReviewStartup() || !ReferenceEquals(Main.CurrentPage, this)) return;
        // Используем те же ограничения перехода, что и у бокового меню. Переключатели остаются на странице «Игра».
        if (Main.Nav.FirstOrDefault(n => ReferenceEquals(n.Page(), Main.Game)) is { } game)
            Main.NavigateToCommand.Execute(game);
    }

    public override async void OnShown()
    {
        _selectionVersion++;
        if (ReferenceEquals(Main.CurrentPage, this)) _everPresented = _pagePresented = true;
        NotifyPreviewCommands();
        // First opening retains the existing convenient read-only estimate.
        // Returning after memory was released never starts a hidden rescan.
        if (_estimated) { UpdateMaintenance(); return; }
        _estimated = true;
        if (string.IsNullOrWhiteSpace(SpacePath))
            SpacePath = OperatingSystem.IsWindows() ? CleanupCatalog.DownloadsDir
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        await EstimateAsync();
    }

    partial void OnSpacePathChanged(string value)
    {
        if (ScanSpaceCommand.IsRunning) ScanSpaceCommand.Cancel();
        Space = null;
    }

    private bool CanScanSpace() => !IsCleaning && !IsScanning && !string.IsNullOrWhiteSpace(SpacePath);

    [RelayCommand(CanExecute = nameof(CanScanSpace), IncludeCancelCommand = true)]
    private async Task ScanSpaceAsync(CancellationToken ct)
    {
        if (!CanScanSpace()) return;
        string folder = SpacePath;
        IsScanning = true;
        Space = new("Поиск файлов", "Считаю размеры файлов в папке и подпапках…", Palette.Accent, []);
        try
        {
            var scan = await SpaceScanner.ScanAsync(folder, ct);
            ct.ThrowIfCancellationRequested();
            if (SpacePath == folder) Space = SpaceOverview.From(scan);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (SpacePath == folder) Space = new("Поиск остановлен", "Файлы не изменены.", Palette.Neutral, []);
        }
        catch (Exception ex)
        {
            if (SpacePath != folder) return;
            string reason = ex switch
            {
                DirectoryNotFoundException or FileNotFoundException => "Папка не найдена. Проверьте путь.",
                UnauthorizedAccessException or System.Security.SecurityException => "Нет доступа к этой папке.",
                ArgumentException => ex.Message,
                _ => "Не удалось прочитать папку. Проверьте путь и права доступа.",
            };
            Space = new("Папка не проверена", reason, Palette.Bad, []);
        }
        finally { IsScanning = false; }
    }

    private bool PreviewPageCurrent => !_everPresented || ReferenceEquals(Main.CurrentPage, this);
    private bool CanEstimate() => IsIdle && PreviewPageCurrent && !_retireWhenSettled;

    private void NotifyPreviewCommands()
    {
        EstimateCommand.NotifyCanExecuteChanged();
        SelectAllCommand.NotifyCanExecuteChanged();
        CleanCommand.NotifyCanExecuteChanged();
    }

    private void ReleaseRetiredPreviews()
    {
        if (!_retireWhenSettled) return;
        foreach (var item in Items) item.RetirePreview();
        _estimatedAt = null;
        CoverageText = "Оценки освобождены. Пересчитайте размеры при необходимости.";
        _retireWhenSettled = false;
        UpdateMaintenance();
        UpdateTotal();
    }

    [RelayCommand(CanExecute = nameof(CanEstimate))]
    public async Task EstimateAsync()
    {
        if (!CanEstimate()) return;
        IsBusy = true;
        try
        {
            await RefreshEstimatesAsync();
            if (!_retireWhenSettled && _needsFreshEstimate)
            {
                _needsFreshEstimate = false;
                UpdateMaintenance();
                UpdateTotal();
            }
        }
        finally
        {
            try { ReleaseRetiredPreviews(); }
            finally { IsBusy = false; }
        }
    }

    private async Task RefreshEstimatesAsync()
    {
        _estimatedAt = null;
        UpdateMaintenance();
        TotalText = CoverageText = "Оцениваю размеры категорий…";
        if (Items.Count == 0)
            foreach (var t in Main.Services.CleanupTargets())
            {
                var item = new CleanupItem(t);
                item.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName != nameof(CleanupItem.IsChecked)) return;
                    _selectionVersion++;
                    if (!IsBusy && !_retireWhenSettled) UpdateTotal();
                };
                Items.Add(item);
                (item.IsManual ? ManualItems : AutoItems).Add(item);
            }

        // These are optional own metadata scans, not cleanup writes. Avoid
        // starting every category concurrently (especially on one disk).
        // A retired page never admits another category, even after reentry.
        // Wait for the one already admitted read to settle: cancelling a wait
        // would not stop a provider that cannot cooperatively cancel.
        bool MayStart() => PreviewPageCurrent && !_retireWhenSettled;
        foreach (var item in Items)
        {
            if (!MayStart()) return;
            await item.MeasureAsync(MayStart);
        }
        if (!MayStart()) return;
        var estimable = Items.Where(i => i.Target.CanEstimate).ToArray();
        int measured = estimable.Count(i => i.Measured);
        CoverageText = estimable.Length == 0 ? "Нет категорий для оценки."
            : $"Оценки по всем категориям: {measured} из {estimable.Length}. " +
              (measured < estimable.Length ? "Категории без оценки не участвуют в очистке. Попробуйте пересчитать."
                  : "Размеры учитывают только доступные объекты.");
        if (estimable.Length != Items.Count)
            CoverageText += $" Пунктов только для просмотра: {Items.Count - estimable.Length}.";
        _estimatedAt = DateTimeOffset.Now;
        UpdateMaintenance();
        UpdateTotal();
    }

    private void UpdateTotal()
    {
        var available = AutoItems.Where(i => i.CanSelect).ToList();
        var selected = available.Where(i => i.IsChecked).ToList();
        decimal bytes = selected.Sum(i => (decimal)i.Bytes);
        TotalText = _needsFreshEstimate ? "Сначала пересчитайте размеры категорий."
            : available.Count == 0 ? "Нет категорий с ненулевой оценкой."
            : selected.Count == 0 ? "Выберите категории для очистки"
            : bytes > long.MaxValue ? "Слишком большой объём. Выберите меньше категорий."
            : $"Выбрано: {selected.Count} из {available.Count} доступных категорий · объектов: {selected.Sum(i => (long)i.Files):N0} · ≈ {SizeFormat.Bytes((long)bytes)}";
        SelectAllText = selected.Count > 0 && selected.Count == available.Count ? "Снять выбор" : "Выбрать доступные";
        SelectAllCommand.NotifyCanExecuteChanged();
        CleanCommand.NotifyCanExecuteChanged();
    }

    private bool CanClean() => IsIdle && PreviewPageCurrent && !_needsFreshEstimate && !IsScanning && AutoItems.Any(i => i.CanSelect && i.IsChecked)
        && AutoItems.Where(i => i.CanSelect && i.IsChecked).Sum(i => (decimal)i.Bytes) <= long.MaxValue;

    private sealed record Choice(CleanupItem Item, CleanupEstimate Preview, string Title, string Description, string? Caution)
    {
        public bool Current => ReferenceEquals(Item.Preview, Preview) && !Item.Target.IsManual &&
            (Item.Target is not FolderCleanupTarget folder || folder.IsCurrentPreview(Preview));

        public string Prompt(int index, int count)
        {
            string batch = count == 1 ? "" :
                $"Категория {index + 1} из {count}. Удаление начнётся только после всех подтверждений. «Нет» отменит весь выбор.\n\n";
            string scope = Item.Target is FolderCleanupTarget
                ? "Только файлы из показанной оценки. Новые, изменённые и помеченные «только для чтения» пропускаются. "
                : "";
            return $"{batch}{Title}: {SizeFormat.Bytes(Preview.Bytes)} по оценке, объектов: {Preview.Files:N0}.\n" +
                   (string.IsNullOrWhiteSpace(Description) ? "" : $"{Description}\n") +
                   (string.IsNullOrWhiteSpace(Caution) ? "" : $"{Caution}\n") +
                   $"\n{scope}Состав и размер могут измениться. Это не гарантия прироста свободного места.\n\n" +
                   "Удаление необратимо, без корзины и отката через «Историю». Удалить?";
        }
    }

    private Choice[] Selection() => AutoItems.Where(i => i.CanSelect && i.IsChecked)
        .Select(i => new Choice(i, i.Preview!, i.Title, i.Description, i.Caution)).ToArray();

    private CleanupDiskReading? ReadDisk()
    {
        // Ошибка дополнительного замера не должна скрывать результат удаления.
        try { return _readDisk(); }
        catch (Exception) { return null; }
    }

    private async Task<bool> ConfirmAllAsync(Choice[] chosen, Func<bool> scopeCurrent)
    {
        for (int i = 0; i < chosen.Length; i++)
        {
            if (!scopeCurrent()) break;
            bool agreed;
            try
            {
                agreed = await Main.Services.ConfirmAsync("Удалить файлы этой категории?", chosen[i].Prompt(i, chosen.Length));
            }
            catch (Exception)
            {
                Main.ShowMessage("Подтверждение недоступно. Ничего не удалено.", error: true);
                return false;
            }
            if (!agreed)
            {
                Main.ShowMessage("Очистка отменена. Ничего не удалено.");
                return false;
            }
            if (i == chosen.Length - 1 && scopeCurrent()) return true;
        }
        Main.ShowMessage("Выбор или оценка изменились. Ничего не удалено. Пересчитайте размеры и проверьте выбор.", error: true);
        return false;
    }

    [RelayCommand(CanExecute = nameof(CanClean))]
    private async Task CleanAsync()
    {
        if (!CanClean()) return;
        var chosen = Selection();
        var page = Main.CurrentPage;
        long version = _selectionVersion;
        bool ScopeCurrent(int start) => _selectionVersion == version && ReferenceEquals(page, Main.CurrentPage)
            && chosen.SequenceEqual(Selection()) && chosen.Skip(start).All(c => c.Current);

        IsBusy = IsCleaning = true;
        try
        {
            if (!await ConfirmAllAsync(chosen, () => ScopeCurrent(0))) return;

            Space = null;
            _estimatedAt = null;
            UpdateMaintenance();
            ResultText = DiskSpaceObservation = null;
            foreach (var row in AutoItems) row.LastResult = null;
            long fileBytes = 0, deleted = 0, skipped = 0;
            int errors = 0;
            var before = ReadDisk();
            for (int i = 0; i < chosen.Length; i++)
            {
                var choice = chosen[i];
                var item = choice.Item;
                TotalText = $"Очищаю: {choice.Title}…";
                if (!ScopeCurrent(i))
                {
                    foreach (var pending in chosen.Skip(i))
                    {
                        skipped += pending.Preview.Files;
                        pending.Item.LastResult = "Не обработано: выбор или оценка изменились.";
                    }
                    break;
                }
                CleanupResult r;
                try
                {
                    r = item.Target is FolderCleanupTarget folder
                        ? await folder.CleanPreviewAsync(choice.Preview)
                        : await item.Target.CleanAsync();
                }
                catch (Exception ex) { r = new CleanupResult(); r.Errors.Add(ex.Message); }
                fileBytes += r.FreedBytes;
                deleted += r.Deleted;
                skipped += r.Skipped;
                errors += r.Errors.Count;
                item.LastResult = $"Последняя очистка: удалено {r.Deleted:N0} · размер: {SizeFormat.Bytes(r.FreedBytes)}" +
                    (r.Skipped > 0 ? $" · пропущено: {r.Skipped:N0}" : "") +
                    (r.Errors.Count > 0 ? $" · ошибка: {r.Errors[0]}" : "");
            }
            DiskSpaceObservation = CleanupDiskReading.Describe(before, ReadDisk());
            foreach (var c in chosen) c.Item.IsChecked = false;
            ResultTone = errors > 0 ? Palette.Bad : skipped > 0 ? Palette.Warn : deleted > 0 ? Palette.Good : Palette.Neutral;
            ResultTitle = errors > 0 ? "Очистка с ошибками" : deleted == 0 ? "Нет подтверждённых удалений"
                : skipped > 0 ? "Часть объектов пропущена" : "Очистка завершена";
            ResultText = $"Выбрано до очистки: {chosen.Sum(c => (long)c.Preview.Files):N0} · ≈ {SizeFormat.Bytes(chosen.Sum(c => c.Preview.Bytes))}. " +
                $"Удалено объектов: {deleted:N0}. Размер удалённых файлов: {SizeFormat.Bytes(fileBytes)} по оценке." +
                (skipped > 0 ? $" Пропущено: {skipped:N0}. Проверьте выбор и доступность файлов." : "") +
                (errors > 0 ? $" Ошибок: {errors}. Подробности указаны в категориях." : "");
            Main.ShowMessage(ResultText, errors > 0);
            if (!_retireWhenSettled) await RefreshEstimatesAsync();
        }
        finally
        {
            try { ReleaseRetiredPreviews(); }
            finally { IsBusy = IsCleaning = false; UpdateTotal(); }
        }
    }

    [RelayCommand]
    private void OpenManual(CleanupItem item)
    {
        if (!ManualItems.Contains(item)) return;
        try
        {
            if (item.Target.ManualUri is { Length: > 0 } uri) { Main.Services.OpenPath(uri); return; }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        Main.ShowMessage("Не удалось открыть расположение. Проверьте доступ и повторите попытку.", error: true);
    }

    [RelayCommand] private void RevealFile(CleanupDetail d) => Main.Services.RevealFile(d.Path);

    private bool CanSelectAll() => IsIdle && PreviewPageCurrent && !_needsFreshEstimate && AutoItems.Any(i => i.CanSelect);

    [RelayCommand(CanExecute = nameof(CanSelectAll))]
    private void SelectAll()
    {
        if (!CanSelectAll()) return;
        bool select = AutoItems.Any(i => i.CanSelect && !i.IsChecked);
        foreach (var i in AutoItems.Where(i => i.CanSelect)) i.IsChecked = select;
    }
}
