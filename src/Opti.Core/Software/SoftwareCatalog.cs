namespace Opti.Core.Software;

/// <summary>Version-pinned x64 Windows installer. Exact public vendor asset metadata,
/// not a trust/signature verdict or permission to launch. The signed CDN query is never stored.</summary>
public sealed record SoftwareDownloadAsset(string Version, string Url, string FileName, long Bytes, string Sha256, string RedirectPath);

/// <summary>Программа из списка рекомендаций. Ссылка — только на официальный сайт разработчика.</summary>
public sealed record SoftwareEntry(string Name, string Description, string Url, bool Free = true, string? Note = null,
    SoftwareDownloadAsset? DirectDownload = null)
{
    // Neutral application glyph, not a purported vendor logo or remote image.
    public string Icon => "\uE71D";
    public bool HasDirectDownload => DirectDownload is not null;
    public string Details => string.IsNullOrEmpty(Note) ? Description : Description + " · " + Note;
    public string DownloadDetails => DirectDownload is { } a ? $"Официальный выпуск {a.Version} · x64 · {a.Bytes:N0} байт · SHA-256: {a.Sha256}. Браузер скачивает файл; Opti не проверяет и не запускает его." : "";
    public string DownloadLabel => HasDirectDownload ? "Скачать через браузер" : "";
    public string DownloadVersion => DirectDownload is { } d ? $"x64 · {d.Version}" : "";
    public string DownloadAccessibleName => HasDirectDownload ? $"Скачать {Name} через браузер, {DownloadVersion}" : "";
}

public sealed record SoftwareCategory(string Title, string Icon, IReadOnlyList<SoftwareEntry> Items);

/// <summary>
/// Curated official sites, plus a small versioned set of exact vendor downloads.
/// No automatic discovery, update, execution or installation.
/// </summary>
public static class SoftwareCatalog
{
    // Official release metadata and redirect paths reviewed 2027-01-02 (not a
    // runtime latest-version assertion). The browser owns the transfer and its security checks.
    public const string DirectDownloadCatalogDate = "2027-01-02";
    public static IReadOnlyList<SoftwareCategory> All { get; } = Array.AsReadOnly(new SoftwareCategory[]
    {
        new("Диск и место", "\uEDA2", new SoftwareEntry[]
        {
            new("WizTree", "Показывает, что занимает место на диске, за секунды.", "https://diskanalyzer.com/", Note: "бесплатно для личного использования"),
            new("CrystalDiskInfo", "Здоровье и износ SSD и HDD (SMART), температура дисков.", "https://crystalmark.info/en/software/crystaldiskinfo/"),
            new("CrystalDiskMark", "Скорость чтения и записи диска.", "https://crystalmark.info/en/software/crystaldiskmark/"),
        }),
        new("Мониторинг и диагностика", "\uE9D9", new SoftwareEntry[]
        {
            new("HWiNFO", "Все датчики: температуры, частоты, троттлинг, напряжения.", "https://www.hwinfo.com/"),
            new("LatencyMon", "Находит драйверы, из-за которых трещит звук и дёргается картинка (DPC/ISR).", "https://www.resplendence.com/latencymon"),
            new("OCCT", "Стресс-тест стабильности CPU, GPU, памяти и блока питания.", "https://www.ocbase.com/"),
            new("CPU-Z", "Модель процессора, платы, частота и тайминги памяти (проверка XMP).", "https://www.cpuid.com/softwares/cpu-z.html"),
            new("GPU-Z", "Видеокарта, версия драйвера, шина PCIe, датчики GPU.", "https://www.techpowerup.com/gpuz/"),
        }),
        new("Драйверы", "\uE950", new SoftwareEntry[]
        {
            new("NVIDIA App", "Драйверы и настройки видеокарт NVIDIA.", "https://www.nvidia.com/en-us/software/nvidia-app/"),
            new("AMD Software: Adrenalin", "Драйверы видеокарт и чипсетов AMD.", "https://www.amd.com/en/support/download/drivers.html"),
            new("Intel Driver & Support Assistant", "Находит и обновляет драйверы Intel: графика, Wi-Fi, Bluetooth, чипсет.", "https://www.intel.com/content/www/us/en/support/detect.html"),
            new("Display Driver Uninstaller (DDU)", "Полностью удаляет видеодрайвер перед чистой установкой — когда обычная переустановка не помогает.",
                "https://www.wagnardsoft.com/", Note: "запускать в безопасном режиме"),
        }),
        new("Общение", "\uE8BD", new SoftwareEntry[]
        {
            new("Discord", "Голосовой чат и сообщества для игр.", "https://discord.com/download"),
            new("Telegram Desktop", "Мессенджер для компьютера.", "https://desktop.telegram.org/"),
        }),
        new("Стрим и запись", "\uE714", new SoftwareEntry[]
        {
            new("OBS Studio", "Стрим и запись экрана. Бесплатно, без водяных знаков.", "https://obsproject.com/",
                DirectDownload: new("33.1.0", "https://github.com/obsproject/obs-studio/releases/download/33.1.0/OBS-Studio-33.1.0-Windows-x64-Installer.exe",
                    "OBS-Studio-33.1.0-Windows-x64-Installer.exe", 194166512, "dd4ad6c5de5ed5ed0883d96b7eb537dae3184b99e873c8d705895b7530d1171d",
                    "/github-production-release-asset/13233158/32d4559d-7f01-4fb5-bcbd-edf1969050bf")),
            new("ShareX", "Скриншоты и короткие записи экрана с загрузкой в облако.", "https://getsharex.com/"),
        }),
        new("Игры и разгон", "\uE7FC", new SoftwareEntry[]
        {
            new("Steam", "Магазин и библиотека игр Valve.", "https://store.steampowered.com/about/"),
            new("Epic Games Launcher", "Магазин Epic, еженедельные бесплатные игры.", "https://store.epicgames.com/download"),
            new("MSI Afterburner", "Оверлей FPS и температур, кривая вентиляторов и андервольт видеокарты (любого производителя).",
                "https://www.msi.com/Landing/afterburner/graphics-cards"),
        }),
        new("Системные компоненты", "\uE74C", new SoftwareEntry[]
        {
            new("Visual C++ Redistributable", "Библиотеки, без которых многие игры не запускаются (ошибки «MSVCP140.dll»).",
                "https://learn.microsoft.com/en-us/cpp/windows/latest-supported-vc-redist"),
            new("DirectX End-User Runtime", "Старые компоненты DirectX 9–11 для классических игр (ошибки «d3dx9_43.dll»).",
                "https://www.microsoft.com/en-us/download/details.aspx?id=35"),
        }),
        new("Утилиты", "\uE90F", new SoftwareEntry[]
        {
            new("7-Zip", "Архиватор: zip, 7z, rar и другие форматы.", "https://www.7-zip.org/",
                DirectDownload: new("26.07", "https://github.com/ip7z/7zip/releases/download/26.07/7z2607-x64.exe",
                    "7z2607-x64.exe", 1662272, "8e060d5a418d7f546bfe731676c8eccf7955f529f17b15a33bf4059200c37e49",
                    "/github-production-release-asset/466446150/096a4c6e-959a-4e75-828e-f7d560b89dbb")),
            new("Everything", "Мгновенный поиск файлов по имени на всех дисках.", "https://www.voidtools.com/"),
            new("PowerToys", "Набор утилит Microsoft: раскладки окон, пипетка, переименование файлов.", "https://learn.microsoft.com/en-us/windows/powertoys/",
                DirectDownload: new("0.103.3622.0", "https://github.com/microsoft/PowerToys/releases/download/v0.103.3622/PowerToysUserSetup-0.103.3622.0-x64.exe",
                    "PowerToysUserSetup-0.103.3622.0-x64.exe", 315682184, "f401c5fbe76ad0cae0245748773b60f38c0018b258909e068b7bae5064afe3d8",
                    "/github-production-release-asset/184456251/3459f3f1-7c7f-4819-a441-530ce4b4f044")),
            new("Notepad++", "Удобный редактор текстов и конфигов.", "https://notepad-plus-plus.org/",
                DirectDownload: new("8.9.9.1", "https://github.com/notepad-plus-plus/notepad-plus-plus/releases/download/v8.9.9.1/npp.8.9.9.1.Installer.x64.exe",
                    "npp.8.9.9.1.Installer.x64.exe", 7048536, "ce3267f5c4e7e42f847e00f4b20234da6150647203033cdde34a69593efc3152",
                    "/github-production-release-asset/33014811/bc004afb-3440-48a0-bfc3-787476856f1f")),
        }),
        new("Браузеры и медиа", "\uE774", new SoftwareEntry[]
        {
            new("Firefox", "Браузер с упором на приватность.", "https://www.mozilla.org/firefox/"),
            new("Google Chrome", "Самый распространённый браузер.", "https://www.google.com/chrome/"),
            new("VLC", "Плеер, который открывает почти любое видео.", "https://www.videolan.org/vlc/"),
        }),
    }.Select(c => c with { Items = Array.AsReadOnly(c.Items.ToArray()) }).ToArray());

    public static SoftwareDownloadAsset? DirectAssetFor(SoftwareEntry? entry) => entry is not null &&
        All.Any(c => c.Items.Any(item => ReferenceEquals(item, entry))) ? entry.DirectDownload : null;
}
