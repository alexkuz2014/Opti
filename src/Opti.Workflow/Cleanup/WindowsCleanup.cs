using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Opti.Fixes.Backends;

namespace Opti.Workflow.Cleanup;

/// <summary>Корзину можно проверить в Проводнике. Opti только запрашивает размер и число объектов.</summary>
public sealed class RecycleBinTarget : ICleanupTarget
{
    // В x64 shellapi.h использует выравнивание 8 (размер 24 байта) — Pack не задаём, Opti только для x64.
    [StructLayout(LayoutKind.Sequential)]
    private struct SHQUERYRBINFO { public int cbSize; public long i64Size; public long i64NumItems; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SHQueryRecycleBinW(string? root, ref SHQUERYRBINFO info);

    private readonly Func<(int Status, long Bytes, long Items)> _query;

    [SupportedOSPlatform("windows")]
    public RecycleBinTarget() : this(QueryWindows) { }

    public RecycleBinTarget(Func<(int Status, long Bytes, long Items)> query) =>
        _query = query ?? throw new ArgumentNullException(nameof(query));

    [SupportedOSPlatform("windows")]
    private static (int Status, long Bytes, long Items) QueryWindows()
    {
        var info = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
        int status = SHQueryRecycleBinW(null, ref info);
        return (status, info.i64Size, info.i64NumItems);
    }

    public string Id => "recycle";
    public string Title => "Корзина";
    public string Description => "Opti не очищает корзину. Откройте её в Windows, чтобы восстановить нужные файлы или удалить ненужные навсегда.";
    public bool DefaultSelected => false;
    public bool IsManual => true;
    public string? Caution => null;
    public string ManualUri => "shell:RecycleBinFolder";
    public string ManualActionText => "Открыть корзину";

    public Task<CleanupEstimate> EstimateAsync(CancellationToken ct = default) => Task.Run(() =>
    {
        var (status, bytes, items) = _query();
        if (status != 0) throw new IOException($"Не удалось узнать размер корзины: код 0x{status:X8}.");
        if (bytes < 0 || items < 0) throw new InvalidDataException("Windows не вернула корректный размер корзины.");
        return new CleanupEstimate(bytes, (int)Math.Min(int.MaxValue, items));
    }, ct);

    public Task<CleanupResult> CleanAsync(CancellationToken ct = default) => Task.FromResult(new CleanupResult());
}

/// <summary>Cache identity and scope are managed by Windows, not by the folder estimator.</summary>
public sealed class DeliveryOptimizationTarget : ICleanupTarget
{
    public string Id => "delivery-optimization";
    public string Title => "Кеш оптимизации доставки";
    public string Description => "Windows управляет копиями обновлений. Opti не проверяет объём этого кеша и не удаляет его. Если нужна проверка, откройте «Память» в параметрах Windows.";
    public bool DefaultSelected => false;
    public bool IsManual => true;
    public bool CanEstimate => false;
    public string? Caution => null;
    public string ManualUri => "ms-settings:storagesense";
    public string ManualActionText => "Параметры памяти Windows";

    public Task<CleanupEstimate> EstimateAsync(CancellationToken ct = default) =>
        Task.FromException<CleanupEstimate>(new NotSupportedException("Этот кеш просматривают в Windows."));

    public Task<CleanupResult> CleanAsync(CancellationToken ct = default) => Task.FromResult(new CleanupResult());
}

/// <summary>
/// Точки восстановления (теневые копии). Размер — через WMI; удаляет сама Windows в «Защите системы»,
/// потому что это откат системы и решать должен человек.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class RestorePointsTarget : ICleanupTarget
{
    public string Id => "restore-points";
    public string Title => "Точки восстановления (откаты системы)";
    public string Description => "Точки нужны для отката системы. Opti не удаляет их. Удаление в параметрах Windows может убрать все точки выбранного диска, а не только старые.";
    public bool DefaultSelected => false;
    public string? Caution => null;
    public bool IsManual => true;
    public string? ManualUri => "SystemPropertiesProtection.exe";
    public string ManualActionText => "Защита системы";
    public long? WarnAboveBytes => 15L << 30;
    public string? WarnText => "Точки занимают больше 15 ГБ. Проверьте объём в Windows и сохраните точки, которые могут понадобиться для отката.";

    public Task<CleanupEstimate> EstimateAsync(CancellationToken ct = default) => Task.Run(() =>
    {
        // Ошибка WMI — не подтверждение того, что снимков нет.
        long used = 0;
        using var storage = new System.Management.ManagementObjectSearcher("SELECT UsedSpace FROM Win32_ShadowStorage");
        using var rows = storage.Get();
        foreach (var row in rows)
        {
            var size = row["UsedSpace"] ?? throw new InvalidDataException("Недоступен размер теневой копии.");
            used = checked(used + Convert.ToInt64(size));
        }
        using var copies = new System.Management.ManagementObjectSearcher("SELECT ID FROM Win32_ShadowCopy");
        using var entries = copies.Get();
        return new CleanupEstimate(used, entries.Count);
    }, ct);

    public Task<CleanupResult> CleanAsync(CancellationToken ct = default) => Task.FromResult(new CleanupResult());
}

public static class CleanupCatalog
{
    private static string Local => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    private static string Win => Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    private static string ProgramData => Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
    private static string Roaming => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    private static string SystemRoot => Path.GetPathRoot(Win) ?? @"C:\";

    /// <summary>Папка «Загрузки» (может быть перенесена пользователем на другой диск).</summary>
    [SupportedOSPlatform("windows")]
    public static string DownloadsDir
    {
        get
        {
            try
            {
                using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders");
                if (k?.GetValue("{374DE290-123F-4565-9164-39C4925E467B}") is string p && !string.IsNullOrWhiteSpace(p))
                    return Environment.ExpandEnvironmentVariables(p);
            }
            catch { }
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        }
    }

    /// <summary>Подпапки в корне (C:\NVIDIA\*, C:\AMD\*): сам корень не трогаем.</summary>
    private static IEnumerable<string> SubDirs(string dir)
    {
        if (!Directory.Exists(dir)) return Array.Empty<string>();
        try { return Directory.GetDirectories(dir); } catch { return Array.Empty<string>(); }
    }

    private static IEnumerable<string> Under(string dir, Func<string, bool> nameFilter) =>
        SubDirs(dir).Where(d => nameFilter(Path.GetFileName(d)));

    private static readonly string[] LogExtensions = { ".log", ".cab", ".etl", ".old" };

    /// <summary>Подпапки профилей браузеров на основе Chromium: …\User Data\Default|Profile N\{Cache,Code Cache,GPUCache}.</summary>
    private static IEnumerable<string> ChromiumCaches(string userData)
    {
        if (!Directory.Exists(userData)) yield break;
        foreach (var profile in Directory.EnumerateDirectories(userData).Where(d => Path.GetFileName(d) is "Default" || Path.GetFileName(d).StartsWith("Profile ", StringComparison.Ordinal)))
            foreach (var sub in new[] { "Cache", "Code Cache", "GPUCache" })
                yield return Path.Combine(profile, sub);
    }

    // TEMP — переменная среды, а не доказательство назначения каталога.
    // В частности, папка документов с именем Temp не становится временной.
    internal static string[] UserTempRoots(string local, string configured)
    {
        if (!Path.IsPathFullyQualified(local) || !Path.IsPathFullyQualified(configured)) return [];
        var expected = Path.GetFullPath(Path.Combine(local, "Temp"));
        var actual = Path.TrimEndingDirectorySeparator(Path.GetFullPath(configured));
        return string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase) ? [expected] : [];
    }

    internal static bool IsOldOptiReport(string path)
    {
        string name = Path.GetFileName(path);
        if (name.StartsWith("opti-", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
            return string.Equals(Path.GetDirectoryName(path), OptiPaths.LogsDir, StringComparison.OrdinalIgnoreCase);
        return (name.StartsWith("report-", StringComparison.OrdinalIgnoreCase) || name.StartsWith("analysis-", StringComparison.OrdinalIgnoreCase))
            && name.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
            && string.Equals(Path.GetDirectoryName(path), OptiPaths.ReportsDir, StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> ApplicationCaches()
    {
        // Не удаляем корни HTML-профилей (там могут быть cookies и сессии),
        // офлайн-данные Spotify или хранилища Service Worker.
        var roots = new[] { Path.Combine(Roaming, "discord"), Path.Combine(Local, @"Steam\htmlcache") }
            .Concat(Under(Path.Combine(Local, @"EpicGamesLauncher\Saved"), n => n.StartsWith("webcache", StringComparison.OrdinalIgnoreCase)));
        foreach (var root in roots)
            foreach (var cache in new[] { "Cache", "Code Cache", "GPUCache" })
                yield return Path.Combine(root, cache);
        yield return Path.Combine(Roaming, @"Microsoft\Teams\Cache");
    }

    [SupportedOSPlatform("windows")]
    public static IReadOnlyList<ICleanupTarget> ForWindows() => new ICleanupTarget[]
    {
        new RecycleBinTarget(),
        new FolderCleanupTarget("user-temp", "Временные файлы", "Файлы программ в стандартной папке LocalAppData\\Temp старше двух дней. Другие временные папки не проверяются.",
            () => UserTempRoots(Local, Path.GetTempPath()), TimeSpan.FromDays(2),
            caution: "Закройте программы и завершите установку обновлений. Несохранённые данные могут понадобиться для восстановления."),
        new FolderCleanupTarget("windows-temp", "Временные файлы Windows", "Файлы служб и установщиков в Windows\\Temp старше двух дней.",
            () => new[] { Path.Combine(Win, "Temp") }, TimeSpan.FromDays(2),
            caution: "Если установка или обновление ещё не завершились, файлы могут понадобиться. Дождитесь окончания работ."),
        new ManualCleanupTarget("wu-download", "Загруженные обновления Windows", "Возраст файла не подтверждает, что обновление установлено. Opti показывает размер папки загрузки, а решение об очистке оставляет Windows.",
            () => new[] { Path.Combine(Win, "SoftwareDistribution", "Download") }, "ms-settings:storagesense"),
        new DeliveryOptimizationTarget(),
        new FolderCleanupTarget("wer", "Отчёты об ошибках", "Архив и очередь отчётов Windows о сбоях программ старше суток.",
            () => new[] { Path.Combine(ProgramData, @"Microsoft\Windows\WER\ReportArchive"), Path.Combine(ProgramData, @"Microsoft\Windows\WER\ReportQueue"), Path.Combine(Local, @"Microsoft\Windows\WER") },
            TimeSpan.FromDays(1), caution: "Часть отчётов может быть ещё не отправлена. После удаления их не получится использовать для диагностики."),
        new FolderCleanupTarget("opti-old", "Старые отчёты Opti", "HTML-отчёты и журналы ошибок Opti старше 30 дней. Журнал отката не затрагивается.",
            () => new[] { OptiPaths.ReportsDir, OptiPaths.LogsDir }, TimeSpan.FromDays(30),
            caution: "Сохраните нужные отчёты отдельно. Вы больше не сможете открыть эти копии или отправить их в поддержку.",
            fileFilter: IsOldOptiReport, recursive: false),
        new FolderCleanupTarget("thumbnails", "Кеш миниатюр", "Сохранённые превью Проводника старше суток. Исходные фото и видео не входят в эту категорию.",
            () => new[] { Path.Combine(Local, @"Microsoft\Windows\Explorer") }, TimeSpan.FromDays(1),
            caution: "При следующем открытии папок Проводник создаст миниатюры заново. Это может занять время.",
            fileFilter: f => Path.GetFileName(f).StartsWith("thumbcache_", StringComparison.OrdinalIgnoreCase) && Path.GetExtension(f).Equals(".db", StringComparison.OrdinalIgnoreCase), recursive: false),
        new FolderCleanupTarget("shader-cache", "Кеш шейдеров (DirectX, NVIDIA, AMD)", "Готовые шейдеры старше суток помогают играм быстрее загружать графику.",
            () => new[] { Path.Combine(Local, "D3DSCache"), Path.Combine(Local, @"NVIDIA\DXCache"), Path.Combine(Local, @"NVIDIA\GLCache"), Path.Combine(Local, @"AMD\DxCache"), Path.Combine(Local, @"AMD\DxcCache"), Path.Combine(Local, @"AMD\VkCache") },
            TimeSpan.FromDays(1), caution: "Пока игры создают кеш заново, возможны фризы и долгая загрузка. Удаление не гарантирует роста FPS."),
        new FolderCleanupTarget("browser-cache", "Кеш браузеров", "Копии ресурсов сайтов старше часа в папках кеша Chrome, Edge, Brave, Яндекс, Opera, Vivaldi и Firefox.",
            () => ChromiumCaches(Path.Combine(Local, @"Google\Chrome\User Data"))
                .Concat(ChromiumCaches(Path.Combine(Local, @"Microsoft\Edge\User Data")))
                .Concat(ChromiumCaches(Path.Combine(Local, @"BraveSoftware\Brave-Browser\User Data")))
                .Concat(ChromiumCaches(Path.Combine(Local, @"Yandex\YandexBrowser\User Data")))
                .Concat(ChromiumCaches(Path.Combine(Local, @"Vivaldi\User Data")))
                .Concat(new[] { Path.Combine(Local, @"Opera Software\Opera Stable\Cache"), Path.Combine(Local, @"Opera Software\Opera GX Stable\Cache") })
                .Concat(Directory.Exists(Path.Combine(Local, @"Mozilla\Firefox\Profiles"))
                    ? Directory.EnumerateDirectories(Path.Combine(Local, @"Mozilla\Firefox\Profiles")).Select(p => Path.Combine(p, "cache2")) : Array.Empty<string>()),
            TimeSpan.FromHours(1), defaultSelected: false, caution: "Закройте браузеры. Сайтам может понадобиться повторная загрузка данных из сети, страницы могут открываться медленнее."),
        new FolderCleanupTarget("dumps", "Дампы памяти", "Снимки памяти старше недели, которые Windows и программы создают при сбоях и синих экранах.",
            () => new[] { Path.Combine(Win, "Minidump"), Path.Combine(Win, "LiveKernelReports"), Path.Combine(Local, "CrashDumps") }, TimeSpan.FromDays(7), defaultSelected: false,
            caution: "Нужны для диагностики синих экранов. Удаляйте, только если сбоев больше нет."),
        new DriverStagingFolderReviewTarget("driver-installers", "NVIDIA", () => Path.Combine(SystemRoot, "NVIDIA")),
        new DriverStagingFolderReviewTarget("driver-installers-amd", "AMD", () => Path.Combine(SystemRoot, "AMD")),
        new FolderCleanupTarget("windows-logs", "Журналы обслуживания Windows", "Старые журналы установки обновлений и компонентов (CBS, DISM) старше 30 дней.",
            () => new[] { Path.Combine(Win, @"Logs\CBS"), Path.Combine(Win, @"Logs\DISM"), Path.Combine(Win, @"Logs\MoSetup") }, TimeSpan.FromDays(30),
            caution: "Журналы помогают разбираться с ошибками обновлений. Если ошибки повторяются, сохраните их.",
            fileFilter: f => LogExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase)),
        new FolderCleanupTarget("app-caches", "Кеш Discord, Steam, Epic и Teams", "Копии ресурсов интерфейса старше шести часов в отдельных папках кеша приложений.",
            ApplicationCaches, TimeSpan.FromHours(6),
            caution: "Закройте эти программы. При следующем запуске данные загрузятся заново, поэтому потребуется время и интернет."),
        new ManualCleanupTarget("downloads", "Папка «Загрузки»", "Установщики, архивы и файлы, скачанные из интернета. Opti её не очищает — разберите вручную, отсортировав по размеру.",
            () => new[] { DownloadsDir }, () => DownloadsDir, warnAboveBytes: 5L << 30,
            warnText: "«Загрузки» весят больше 5 ГБ. Обычно там старые установщики и архивы — их можно удалить, нужное переложите в «Документы»."),
        new LargeFilesTarget("large-videos", "Тяжёлые видео (больше 1 ГБ)", "Записи игр (OBS, NVIDIA, Xbox Game Bar) и фильмы в «Видео», «Загрузках» и на рабочем столе. Ниже — самые большие; откройте и удалите ненужные.",
            () => new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), DownloadsDir,
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            }, 1L << 30),
        new RestorePointsTarget(),
        new ManualCleanupTarget("windows-old", "Предыдущая установка Windows (Windows.old)", "Остаётся после обновления или переустановки с сохранением файлов. Удаляет сама Windows: «Параметры» → «Память» → «Временные файлы».",
            () => new[] { Path.Combine(Path.GetPathRoot(Win)!, "Windows.old") }, "ms-settings:storagesense"),
    };
}
