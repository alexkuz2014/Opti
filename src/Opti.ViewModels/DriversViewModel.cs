using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Opti.Core.Drivers;
using Opti.Core.Findings;
using Opti.Core.Profile;

namespace Opti.ViewModels;

public enum DriverEvidence { Unknown, Dated, OldDate, Microsoft, Generic, BasicDisplay, Missing, DeviceError }

public sealed class DriverRow
{
    public required string Name { get; init; }
    public required string Details { get; init; }
    public required DriverEvidence Evidence { get; init; }
    public required string LinkTitle { get; init; }
    public required string Url { get; init; }
    public string StatusText => Evidence switch
    {
        DriverEvidence.Missing => "Драйвер не установлен",
        DriverEvidence.DeviceError => "Ошибка устройства",
        DriverEvidence.BasicDisplay => "Базовый видеодрайвер Windows",
        DriverEvidence.Generic => "Стандартный драйвер Microsoft",
        DriverEvidence.Microsoft => "Драйвер Microsoft",
        DriverEvidence.OldDate => "Старая дата",
        DriverEvidence.Dated => "По дате без замечаний",
        _ => "Возраст неизвестен",
    };
    public bool NeedsAttention => Evidence is DriverEvidence.Missing or DriverEvidence.DeviceError
        or DriverEvidence.BasicDisplay or DriverEvidence.Generic or DriverEvidence.OldDate;
    public string Tone => Evidence is DriverEvidence.Missing or DriverEvidence.DeviceError or DriverEvidence.BasicDisplay
        ? Palette.Bad : NeedsAttention ? Palette.Warn : Palette.Neutral;
    public string? Hint => Evidence switch
    {
        DriverEvidence.DeviceError => "Код Windows не обязательно указывает на проблему с драйвером.",
        DriverEvidence.BasicDisplay => "Вывод изображения работает через базовый драйвер. Проверьте поддержку модели видеокарты.",
        DriverEvidence.Generic => "Если часть функций не работает, сверьтесь с поддержкой производителя.",
        DriverEvidence.OldDate => "Проверьте доступные версии. Более нового совместимого драйвера может не быть.",
        _ => null,
    };
}

public sealed class DriverGroup
{
    public required string Title { get; init; }
    public DriverCategory? Category { get; init; }
    public required List<DriverRow> Rows { get; init; }
}

/// <summary>Показывает данные анализа, не запрашивая версии в сети и не устанавливая драйверы.</summary>
public sealed partial class DriversViewModel : PageViewModel
{
    private static readonly DriverLink Windows = new("Необязательные обновления Windows", Sources.WindowsOptionalUpdates);
    private readonly List<DriverGroup> _all = [];
    private readonly HashSet<string> _visibleLinks = new(StringComparer.Ordinal);
    private SystemProfile? _profile;
    private SystemProfile? _audioReviewProfile;
    private DriverLink? _oem;

    public DriversViewModel(MainViewModel main) : base(main)
    {
        main.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.Session) && ReferenceEquals(main.CurrentPage, this)) OnShown();
            else if (e.PropertyName == nameof(MainViewModel.CurrentPage) && !ReferenceEquals(main.CurrentPage, this))
                ClearAudioReview();
        };
    }

    public override string Title => "Драйверы";
    public ObservableCollection<DriverGroup> Groups { get; } = new();
    public string OptionalUrl => Windows.Url;
    public string? OemTitle => _oem?.Title;
    public string? OemUrl => _oem?.Url;
    public bool HasOem => _oem is not null;
    [ObservableProperty] private string? _summary;
    [ObservableProperty] private string? _snapshotText;
    [ObservableProperty] private string? _coverageText;
    [ObservableProperty] private string? _emptyText;
    [ObservableProperty] private string? _boardText;
    [ObservableProperty] private bool _onlyAttention;
    partial void OnOnlyAttentionChanged(bool value) => Filter();

    // The imported audio route is a temporary presentation scope, not a new scan,
    // a candidate update or a change to the user's ordinary attention filter.
    public bool AudioReviewActive => _audioReviewProfile is not null &&
        ReferenceEquals(_audioReviewProfile, _profile) && IsCurrent;
    public bool ShowAttentionFilter => !AudioReviewActive;

    internal bool TryShowAudioReview(SystemProfile profile)
    {
        if (!IsCurrent || !ReferenceEquals(_profile, profile) || !_all.Any(g => g.Category == DriverCategory.Audio)) return false;
        _audioReviewProfile = profile;
        NotifyAudioScope();
        Filter();
        return AudioReviewActive;
    }

    private void NotifyAudioScope()
    {
        OnPropertyChanged(nameof(AudioReviewActive));
        OnPropertyChanged(nameof(ShowAttentionFilter));
        ClearAudioReviewCommand.NotifyCanExecuteChanged();
    }

    private bool CanClearAudioReview() => AudioReviewActive;

    [RelayCommand(CanExecute = nameof(CanClearAudioReview))]
    private void ClearAudioReview()
    {
        if (_audioReviewProfile is null) return;
        _audioReviewProfile = null;
        NotifyAudioScope();
        Filter();
    }

    public override void OnShown() => Load(Main.Session?.Profile, DateTimeOffset.Now);

    public void Load(SystemProfile? p, DateTimeOffset now)
    {
        _visibleLinks.Clear();
        bool hadAudioScope = _audioReviewProfile is not null;
        _audioReviewProfile = null;
        _profile = p;
        if (hadAudioScope) NotifyAudioScope();
        _all.Clear();
        _oem = p is not null && DriverAdvisor.OemSupport(p.Device) is { } site && IsSupportPage(site.Url) ? site : null;
        OnPropertyChanged(nameof(OemTitle));
        OnPropertyChanged(nameof(OemUrl));
        OnPropertyChanged(nameof(HasOem));
        if (p is null)
        {
            Summary = "Нет данных анализа.";
            SnapshotText = BoardText = CoverageText = null;
            Filter();
            return;
        }

        // Сохранённый снимок не превращается в новую проверку при открытии страницы.
        var at = p.CollectedAt != default && p.CollectedAt < now ? p.CollectedAt : now;
        SnapshotText = Join(p.CollectedAt == default ? "Время анализа неизвестно" : $"Анализ: {p.CollectedAt.LocalDateTime:dd.MM.yyyy HH:mm}",
            p.Os.ProductName, p.Os.DisplayVersion, p.Os.Build > 0 ? $"сборка {p.Os.Build}" : null);
        var board = p.Device.IsLaptop ? $"{p.Device.Manufacturer} {p.Device.Model}" : $"{p.Device.BoardManufacturer} {p.Device.BoardProduct}";
        BoardText = string.IsNullOrWhiteSpace(board) ? null : (p.Device.IsLaptop ? "Ноутбук: " : "Материнская плата: ") + board.Trim();

        // 22 — отключено пользователем, 45 — сейчас не подключено. Только код 28 означает отсутствие драйвера.
        var problems = p.ProblemDevices.Where(d => d.ErrorCode > 0 && d.ErrorCode is not (22 or 45)).Select(d => new DriverRow
        {
            Name = string.IsNullOrWhiteSpace(d.Name) || d.Name == d.PnpDeviceId ? "Устройство без названия" : d.Name,
            Details = Join(d.DeviceClass, $"Код {d.ErrorCode}", d.ErrorText),
            Evidence = d.ErrorCode == 28 ? DriverEvidence.Missing : DriverEvidence.DeviceError,
            LinkTitle = Windows.Title, Url = Windows.Url,
        }).ToList();
        if (problems.Count > 0) _all.Add(new DriverGroup { Title = "Сообщения Windows об устройствах", Rows = problems });

        var basic = p.Gpus.Where(g => g.UsingBasicDriver && !g.IsSoftware).ToArray();
        foreach (var cat in DriverAdvisor.KeyCategories)
        {
            var drivers = p.Drivers.Where(d => d.Category == cat && !string.IsNullOrWhiteSpace(d.DeviceName))
                .OrderBy(d => d.DeviceName).ToArray();
            var rows = drivers.Select(d =>
            {
                var evidence = cat == DriverCategory.Display && basic.Any(g => SameName(g.Name, d.DeviceName))
                    ? DriverEvidence.BasicDisplay : Assess(d, at);
                bool audio = cat == DriverCategory.Audio;
                // MEDIA inventory can describe the installed package, not the current MMDevice
                // endpoint, stream or audio glitch. Partial inventory cannot select vendor support.
                var link = audio ? AudioDriverSupport.LinkFor(d,p.Device,!p.CollectorErrors.Any(e=>e is null||
                    e.StartsWith("Драйверы:",StringComparison.OrdinalIgnoreCase)||
                    e.StartsWith("Драйверы и реестр:",StringComparison.OrdinalIgnoreCase)))
                    : SupportFor(d, p.Device);
                return new DriverRow
                {
                    Name = d.DeviceName, Evidence = evidence,
                    Details = Join(d.Provider, VersionText(d.Version), DateText(d.Date, at), audio ? AudioDriverSupport.InventoryNote : null),
                    LinkTitle = link.Title, Url = link.Url,
                };
            }).ToList();
            // Win32_VideoController может увидеть базовый адаптер даже при неполном списке подписанных драйверов.
            if (cat == DriverCategory.Display)
                foreach (var gpu in basic.Where(g => !drivers.Any(d => SameName(g.Name, d.DeviceName))))
                    rows.Add(new DriverRow
                    {
                        Name = string.IsNullOrWhiteSpace(gpu.Name) ? "Видеоадаптер" : gpu.Name,
                        Details = Join(VersionText(gpu.DriverVersion), DateText(gpu.DriverDate, at)),
                        Evidence = DriverEvidence.BasicDisplay,
                        LinkTitle = (_oem ?? Windows).Title, Url = (_oem ?? Windows).Url,
                    });
            if (rows.Count > 0) _all.Add(new DriverGroup { Title = DriverAdvisor.CategoryName(cat), Category = cat, Rows = rows });
        }

        var records = _all.SelectMany(g => g.Rows).ToArray();
        Summary = records.Length == 0 ? "Нет записей о драйверах для оценки."
            : $"Записей: {records.Length} · требуют внимания {records.Count(r => r.NeedsAttention)} · без оценки: {records.Count(r => r.Evidence == DriverEvidence.Unknown)}";
        CoverageText = Coverage(p);
        Filter();
    }

    private static bool SameName(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static string Join(params string?[] parts) => string.Join(" · ", parts.Where(x => !string.IsNullOrWhiteSpace(x)));
    private static string VersionText(string? version) => string.IsNullOrWhiteSpace(version) ? "версия неизвестна" : $"версия {version}";
    private static string DateText(DateTime? date, DateTimeOffset at) => date switch
    {
        null => "дата неизвестна",
        { Year: <= 2008 } => $"{date:dd.MM.yyyy} (дата не учитывается)",
        { } d when d.Date > at.Date => $"{d:dd.MM.yyyy} (позже анализа)",
        _ => $"{date:dd.MM.yyyy}",
    };

    private static DriverEvidence Assess(DriverInfo driver, DateTimeOffset at)
    {
        var status = DriverAdvisor.Evaluate(driver, at);
        if (status == DriverStatus.Missing) return DriverEvidence.BasicDisplay;
        if (status == DriverStatus.Generic) return DriverEvidence.Generic;
        if (driver.Provider?.Contains("Microsoft", StringComparison.OrdinalIgnoreCase) == true)
            return DriverEvidence.Microsoft;
        if (driver.Date is not { Year: > 2008 } date || date.Date > at.Date) return DriverEvidence.Unknown;
        return status == DriverStatus.Old ? DriverEvidence.OldDate : DriverEvidence.Dated;
    }

    private static string? Coverage(SystemProfile p)
    {
        bool Failed(string part) => p.CollectorErrors.Any(e => e.StartsWith(part + ":", StringComparison.OrdinalIgnoreCase));
        var gaps = new List<string>();
        if (!p.Drivers.Any(d => DriverAdvisor.KeyCategories.Contains(d.Category) && !string.IsNullOrWhiteSpace(d.DeviceName))
            || Failed("Драйверы") || Failed("Драйверы и реестр")) gaps.Add("список драйверов");
        if (Failed("Устройства") || Failed("Драйверы и настройки ввода")) gaps.Add("ошибки устройств");
        if (Failed("Материнская плата")) gaps.Add("материнская плата");
        if (Failed("Видеокарты и экраны")) gaps.Add("видеоадаптеры");
        return gaps.Count == 0 ? null : $"Данные неполные: {string.Join(", ", gaps)}. Повторите «Только проверить» на главной.";
    }

    private DriverLink SupportFor(DriverInfo driver, DeviceInfo device)
    {
        var fallback = _oem ?? Windows;
        var link = DriverAdvisor.LinkFor(driver, device);
        if (link.Url == Windows.Url) return Windows;
        if (!IsSupportPage(link.Url)) return fallback;
        // Не отправляем любой Qualcomm/Atheros в Intel только из-за возможного родства с Killer.
        if (link.Url == Sources.IntelDsa && DriverAdvisor.VendorOf(driver) != DriverAdvisor.ChipVendor.Intel) return fallback;
        if (driver.HardwareId is { } id && (id.Contains("VEN_", StringComparison.OrdinalIgnoreCase)
            || id.Contains("VID_", StringComparison.OrdinalIgnoreCase)))
        {
            if (!Regex.IsMatch(id, @"(?:^|[\\&])(?:VEN|VID)_[0-9A-F]{4}(?:[\\&]|$)", RegexOptions.IgnoreCase)) return fallback;
            var chip = DriverAdvisor.VendorOf(new DriverInfo { HardwareId = id });
            var label = DriverAdvisor.VendorOf(new DriverInfo { DeviceName = driver.DeviceName, Manufacturer = driver.Manufacturer });
            if (chip == DriverAdvisor.ChipVendor.Unknown || label != DriverAdvisor.ChipVendor.Unknown && chip != label) return fallback;
        }
        return link;
    }

    // Страницы из встроенного справочника, а не ссылки на файлы или команды из профиля.
    private static bool IsSupportPage(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.Host.Length > 0 && uri.UserInfo.Length == 0
        && uri.Query.Length == 0 && uri.Fragment.Length == 0
        && Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() is "" or ".asp" or ".aspx" or ".htm" or ".html";

    private void Filter()
    {
        Groups.Clear();
        _visibleLinks.Clear();
        bool audioReview = AudioReviewActive;
        foreach (var g in _all)
        {
            if (audioReview && g.Category != DriverCategory.Audio) continue;
            var rows = g.Rows.Where(r => audioReview || !OnlyAttention || r.NeedsAttention).ToList();
            if (rows.Count == 0) continue;
            foreach (var row in rows) _visibleLinks.Add(row.Url);
            Groups.Add(new DriverGroup { Title = g.Title, Category = g.Category, Rows = rows });
        }
        EmptyText = Groups.Count != 0 ? null : _all.Count != 0
            ? "Нет записей с пометкой «требует внимания». Снимите фильтр, чтобы увидеть остальные."
            : _profile is null ? "Нажмите «Только проверить» на главной." : null;
        OpenLinkCommand.NotifyCanExecuteChanged();
        OpenOptionalUpdatesCommand.NotifyCanExecuteChanged();
        OpenOemCommand.NotifyCanExecuteChanged();
    }

    private bool IsCurrent => _profile is not null && ReferenceEquals(_profile, Main.Session?.Profile) && ReferenceEquals(Main.CurrentPage, this);
    private bool CanOpenLink(string? url) => IsCurrent && url is not null && _visibleLinks.Contains(url);
    private bool CanOpenOem => IsCurrent && HasOem;

    [RelayCommand(CanExecute = nameof(CanOpenLink))]
    private void OpenLink(string? url) { if (url is not null && CanOpenLink(url)) Main.Services.OpenPath(url); }

    [RelayCommand(CanExecute = nameof(IsCurrent))]
    private void OpenOptionalUpdates() { if (IsCurrent) Main.Services.OpenPath(OptionalUrl); }

    [RelayCommand(CanExecute = nameof(CanOpenOem))]
    private void OpenOem() { if (CanOpenOem) Main.Services.OpenPath(_oem!.Url); }
}
