using Opti.Core.Profile;

namespace Opti.Core.Games;

public enum TipImpact { Big, Medium, Small, Check }

public sealed record GameTip(TipImpact Impact, string Text)
{
    public string Label => Impact switch { TipImpact.Big => "больше всего", TipImpact.Medium => "заметно", TipImpact.Check => "проверка", _ => "немного" };
}

/// <summary>
/// Советы по конкретным играм. Файлы игры Opti не трогает: только подсказки по настройкам, которые пользователь меняет сам,
/// и системная часть (видеокарта, диск, питание), которая и так входит в исправления Opti.
/// </summary>
public static class GameProfiles
{
    public const string Gta5Id = "GAME_GTA5_PROFILE";

    public static bool IsGta5(GameInfo g) =>
        g.Name.Contains("Grand Theft Auto V", StringComparison.OrdinalIgnoreCase)
        || g.Name.Contains("GTA V", StringComparison.OrdinalIgnoreCase)
        || g.Name.Contains("Majestic", StringComparison.OrdinalIgnoreCase)
        || g.Name.Contains("altV", StringComparison.OrdinalIgnoreCase)
        || g.Executables.Any(e => e.Split('\\', '/')[^1].Equals("GTA5.exe", StringComparison.OrdinalIgnoreCase));

    public static IReadOnlyList<GameInfo> MatchGta5(SystemProfile p) => p.Games.Where(IsGta5).ToList();

    /// <summary>Основной экран Windows не обязательно игровой. Поддержка VRR не означает, что он включён.</summary>
    public static string FrameLimitTip(SystemProfile p)
    {
        if (p.Displays.Count != 1 || p.Displays[0] is not { Width: > 0, Height: > 0, CurrentHz: > 1 } d
            || d.MaxHzAtCurrentResolution > 1 && d.CurrentHz > d.MaxHzAtCurrentResolution + 1)
            return "Лимит FPS: выберите игровой экран в самой игре и проверьте его частоту в Windows → Система → Дисплей → Расширенный дисплей. Основной экран Windows может быть другим. Задавайте лимит только для этой игры.";

        var screen = $"Windows показывает {d.CurrentHz} Гц.";
        if (d.VrrSupported == true && FpsCap.Recommend(d.CurrentHz, true) is > 0 and var cap)
            return $"{screen} Если на игровом экране включён VRR, для сравнения попробуйте лимит FPS около {cap}. Это ориентир, а не прогноз производительности.";
        return $"{screen} Проверьте частоту в самой игре. Сравните плавность с лимитом FPS и без него в одной сцене, не меняя глобальные настройки драйвера.";
    }

    /// <summary>
    /// Что даёт FPS в GTA V (и на серверах altV, например Majestic RP), по убыванию эффекта. Пункты про процессор, видеопамять,
    /// диск и монитор подбираются под этот ПК. Порядок параметров графики — по обзору GamersNexus и сводкам игроков;
    /// точные проценты зависят от сцены и железа, поэтому здесь их нет.
    /// </summary>
    public static IReadOnlyList<GameTip> Gta5Tips(SystemProfile p)
    {
        var tips = new List<GameTip>
        {
            new(TipImpact.Big, "Сглаживание MSAA — выключить, оставить FXAA. Это самый дорогой параметр игры при слабой отдаче: картинка почти не меняется, кадров заметно больше."),
            new(TipImpact.Big, "Качество травы — «Стандарт» или «Высокое», не «Ультра». За городом «Ультра» режет FPS сильнее всего."),
            new(TipImpact.Big, "«Масштаб разрешения» (Resolution Scale) — не выше 1×: больше 1× рендерит игру в повышенном разрешении."),
            new(TipImpact.Medium, "Дальность прорисовки (Extended Distance Scaling) — 0 %. Заметно нагружает процессор, а в плотной городской сцене видимой выгоды почти нет."),
            new(TipImpact.Medium, "Тени: «Очень высокое» и «Ультра» непропорционально дороже «Высокого». «Длинные тени» (Long Shadows) — выключить."),
            new(TipImpact.Medium, "Тесселяция, MSAA отражений, глубина резкости, размытие при движении — выключить: отнимают кадры, прицеливанию не помогают."),
            new(TipImpact.Small, "«Подгрузка детальных текстур при полёте» (High Detail Streaming While Flying) — выключить, если не летаете."),
            new(TipImpact.Small, "Анизотропная фильтрация x16 можно оставить: она почти ничего не стоит и делает дорогу вдали чётче."),
        };

        tips.Add(new(TipImpact.Check, Gta5TextureTip(p)));

        if (p.Cpu.Cores is > 0 and <= 4)
            tips.Add(new(TipImpact.Medium, $"Процессор {p.Cpu.Cores}-ядерный, а GTA V сильно зависит от процессора: параметры дальности прорисовки и теней дают здесь больше, чем снижение разрешения."));

        tips.Add(new(TipImpact.Medium, FrameLimitTip(p)));

        var hddLetters = p.Disks.Where(x => x.MediaType == DiskMediaType.Hdd).SelectMany(x => x.DriveLetters).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (MatchGta5(p).Any(g => g.InstallDir is { Length: >= 2 } dir && hddLetters.Contains(dir[..2])))
            tips.Insert(0, new(TipImpact.Big, "Игра установлена на жёсткий диск. GTA V постоянно подгружает карту с диска: на HDD это долгие загрузки, непрогрузы и фризы. Перенос на SSD даёт больше любых настроек."));

        // A process-name observation does not establish a loaded module or measured impact.
        int helperCount = OverlayHelperEvidence.MatchKnownLabels(p.Background.RunningOverlays).Length;
        if (helperCount > 0)
            tips.Add(new(TipImpact.Check, $"Совпадения по именам фоновых процессов с приложениями, у которых есть функции оверлея: {helperCount}. " +
                "Это не подтверждает их подлинность, включение оверлея, загрузку DLL в игру или влияние на FPS. " +
                "Если есть рывки и оверлей не нужен именно в этой игре, проверьте его настройку для игры. " +
                "Нужные функции записи, голосовой связи и мониторинга оставьте включёнными."));

        if (p.Hybrid.IsHybrid && p.DiscreteGpu is { UsingBasicDriver: false })
            tips.Add(new(TipImpact.Medium, "Проверьте, какая видеокарта обрабатывает 3D у процесса GTA V, а не только у лаунчера Majestic. Если выбор вас устраивает, оставьте его. Подключение монитора само по себе не определяет, где обрабатывается игра."));

        return tips.OrderBy(t => t.Impact).ToList();
    }

    private static string Gta5TextureTip(SystemProfile p)
    {
        // DXGI DedicatedVideoMemory не сообщает, сколько памяти доступно процессу игры.
        var adapters = p.Gpus.Where(g => !g.IsSoftware).ToArray();
        const string unknown = "Надёжных данных о видеопамяти нет.";
        var note = adapters switch
        {
            _ when p.Device.IsVirtualMachine => unknown,
            _ when p.Hybrid.IsHybrid || adapters.Length > 1 =>
                "Сверьте в Диспетчере задач, какой GPU обрабатывает игру. Не складывайте память разных видеокарт.",
            [{ UsingBasicDriver: false, IsIntegrated: true }] =>
                "Встроенная графика может использовать оперативную память. Объём выделенной видеопамяти не ограничивает выбор текстур сам по себе.",
            [{ UsingBasicDriver: false, Vendor: GpuVendor.Nvidia or GpuVendor.Amd or GpuVendor.Intel, DedicatedVramMb: > 0 } gpu] =>
                $"У видеокарты {gpu.DedicatedVramMb} МиБ выделенной видеопамяти. " +
                (gpu.DedicatedVramMb <= 2048 ? "Запас для игры может быть ограничен." : "Это не объём свободной памяти для игры."),
            _ => unknown,
        };
        return $"Качество текстур: {note} При рывках сравните один маршрут с текущим качеством и на ступень ниже, если такой вариант есть. Если разницы нет, верните исходное качество.";
    }
}
