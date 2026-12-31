using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Fixes.Backends;

namespace Opti.Fixes.Catalog;

public sealed class DisplayMaxHzFix : FixBase
{
    public override string Id => FixIds.DisplayMaxHz;
    public override string Title => "Повысить частоту в текущем режиме экрана";
    public override string Explanation => "Предлагает частоту из списка режимов Windows для тех же разрешения и глубины (бит/пиксель). Это не предел монитора и не гарантия применения. Если частота после анализа уже изменилась, Opti не перезаписывает ваш выбор.";
    public override FixCategory Category => FixCategory.Display;

    private static bool KnownMode(SystemProfile p, DisplayInfo d) =>
        d.HasLocalCompatibleRefreshObservation
        && !string.IsNullOrWhiteSpace(d.DeviceName) && d.DeviceName == d.DeviceName.Trim()
        && !d.DeviceName.Any(c => c == Targets.Sep || char.IsControl(c))
        && p.Displays.Count(other => string.Equals(other.DeviceName, d.DeviceName, StringComparison.OrdinalIgnoreCase)) == 1;

    private static DisplayInfo? Candidate(SystemProfile p)
    {
        // Как и в DisplayLowHzDetector: сначала считаем ВСЕ потенциальные цели.
        // Второй экран с неполными данными не превращает групповую операцию в одиночную.
        var targets = p.Displays.Where(d => (long)d.MaxHzAtCurrentResolution - d.CurrentHz >= 2).Take(2).ToArray();
        return targets is [var display] && KnownMode(p, display) ? display : null;
    }

    public override bool IsApplicable(SystemProfile p) => Candidate(p) is not null;
    public override bool IsAlreadyApplied(SystemProfile p) => p.Displays.Count > 0 && p.Displays.All(d =>
        KnownMode(p, d) && Math.Abs((long)d.MaxHzAtCurrentResolution - d.CurrentHz) < 2);

    protected override void Execute(ChangeContext ctx)
    {
        if (Candidate(ctx.Profile) is not { } display)
        {
            if (IsAlreadyApplied(ctx.Profile)) return;
            throw new ChangeAbortedException("Не удалось однозначно определить экран и его режим. Повторите анализ.");
        }

        static StateValue Hz(int value) => StateValue.Str(value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        string target = Targets.DisplayRefresh(display.DeviceName);
        int before = display.CurrentHz, max = display.CompatibleRefreshMaximumHz!.Value;
        var current = ctx.Read(ChangeType.Display, target);
        if (current == Hz(max) || current == Hz(max - 1)) return; // 59/60, 143/144 и т. п.
        if (current != Hz(before))
            throw new ChangeAbortedException("Частота экрана изменилась или недоступна. Повторите анализ перед изменением.");
        ctx.SetIfCurrent(ChangeType.Display, target, current, Hz(max));
    }
}

public sealed class GpuPreferenceDgpuFix : FixBase
{
    public const string Key = @"HKCU\Software\Microsoft\DirectX\UserGpuPreferences";
    public override string Id => FixIds.GpuPrefDgpu;
    public override string Title => "Привязать игры к дискретной видеокарте";
    public override string Explanation => "Задаёт в Windows предпочтение «Высокая производительность». Это не гарантирует, что игра выберет конкретную видеокарту. " +
                                          "Если хотя бы для одного файла игры уже есть настройки графики, Opti пропускает всю игру.";
    public override FixCategory Category => FixCategory.GpuAssignment;

    public override bool IsApplicable(SystemProfile p) => Candidates(p) is { Count: > 0 };
    public override bool IsAlreadyApplied(SystemProfile p) => Candidates(p) is { Count: 0 } && p.Games.Count > 0 &&
        p.Games.All(g => g.ExeGpuPreferences.Values.All(v => v == 2) &&
            g.Executables.All(e => g.ExeGpuPreferences.Keys.Contains(e, StringComparer.OrdinalIgnoreCase)));

    public static IEnumerable<string> Unassigned(SystemProfile p) => Candidates(p)?.SelectMany(files => files) ?? [];

    private static bool KnownHybrid(SystemProfile p)
    {
        // Для неизвестного производителя классификатор может лишь предположить тип по объёму памяти.
        static bool Known(GpuInfo gpu) => !gpu.IsSoftware && !gpu.UsingBasicDriver && !string.IsNullOrWhiteSpace(gpu.Name)
            && gpu.Vendor is GpuVendor.Intel or GpuVendor.Amd or GpuVendor.Nvidia;

        if (!p.Hybrid.IsHybrid || p.IntegratedGpu is not { } igpu || p.DiscreteGpu is not { } dgpu
            || !Known(igpu) || !Known(dgpu) || p.Gpus.Count(g => !g.IsSoftware) != 2 || p.Displays.Count == 0)
            return false;

        // Путь вывода не доказывает, какая карта рисует кадры. Не угадываем состав пары при противоречиях.
        var names = StringComparer.OrdinalIgnoreCase;
        if (names.Equals(igpu.Name, dgpu.Name)) return false;
        foreach (var display in p.Displays)
        {
            bool integrated = names.Equals(display.AdapterName, igpu.Name);
            if (!integrated && !names.Equals(display.AdapterName, dgpu.Name)) return false;
            if (display.IsInternal == true && p.Hybrid.InternalDisplayOnIntegrated is bool expected && integrated != expected)
                return false;
        }
        return true;
    }

    // Снимок Windows может проверяться и в эмуляторе на другой ОС. Не разрешаем относительные пути,
    // выход из папки игры или разделитель адреса реестра; ничего не открываем и не запускаем.
    private static bool KnownExe(string exe, string root)
    {
        if (string.IsNullOrWhiteSpace(exe) || root.Length < 4 || !exe.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)
            || !char.IsAsciiLetter(exe[0]) || exe[1] != ':' || exe[2] != '\\'
            || !exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return false;
        var parts = exe[3..].Split('\\');
        return parts[^1].Length > 4 && parts.All(part => part.Length > 0 && !part.EndsWith('.') && !part.EndsWith(' ')
            && !part.Any(c => char.IsControl(c) || c is Targets.Sep or '/' or ':' or '*' or '?' or '"' or '<' or '>'));
    }

    // null — недостаточно данных для всего пакета; пустой список — подходящих игр не осталось.
    // A read-only structural check, not proof that this executable is the running game.
    public static bool HasKnownSingleBrainPath(SystemProfile p, string exe)
    {
        if (p.Games is not { Count: > 0 and <= 256 } games || !BrainLexicalPath(exe, true) ||
            p.Os is not { Build: >= 17134 } || p.Device is not { FormFactorUnverified: false, IsVirtualMachine: false } ||
            p.Power?.OnAcPower != true) return false;
        GameInfo? selected = null;
        var roots = new List<string>(games.Count);
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var game in games)
        {
            if (game is null || !BrainLexicalPath(game.InstallDir, false) ||
                game.Executables is not { Count: > 0 and <= 16 } files ||
                game.ExeGpuPreferences is not { } prefs || prefs.Count > files.Count) return false;
            var root = game.InstallDir!;
            if (roots.Any(other => string.Equals(root, other, StringComparison.OrdinalIgnoreCase) ||
                root.StartsWith(other + "\\", StringComparison.OrdinalIgnoreCase) ||
                other.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)) ||
                files.Any(f => !BrainLexicalPath(f, true) || !f.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase) ||
                    !seenFiles.Add(f)) || prefs.Keys.Any(k => !files.Contains(k, StringComparer.OrdinalIgnoreCase))) return false;
            roots.Add(root);
            if (files is [var only] && string.Equals(only, exe, StringComparison.Ordinal))
            {
                if (selected is not null || game.Launcher is not (GameLauncher.Steam or GameLauncher.Epic or GameLauncher.Gog or GameLauncher.Xbox) ||
                    string.IsNullOrWhiteSpace(game.Name)) return false;
                selected = game;
            }
            else if (prefs.Count != files.Count ||
                files.Any(f => !prefs.Keys.Contains(f, StringComparer.OrdinalIgnoreCase))) return false;
        }
        // Repeat the full structural gate at the one-file executor boundary.
        // This is a lexical snapshot check, not held file identity or atomicity.
        if (selected is null || Candidates(p) is null) return false;
        var leaf = exe.Split('\\').Last().ToLowerInvariant();
        string[] protectedNames = ["chrome", "rustdesk", "obs", "steam", "spotify", "msedge", "firefox", "discord", "launcher", "helper", "updater", "anticheat", "battleye"];
        return !protectedNames.Any(leaf.Contains);
    }

    private static bool BrainLexicalPath(string? path, bool exe)
    {
        if (path is not { Length: >= 4 and <= 260 } || !char.IsAsciiLetter(path[0]) ||
            path[1] != ':' || path[2] != '\\' ||
            (exe && !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))) return false;
        return path[3..].Split('\\').All(part => part.Length > 0 && !part.EndsWith('.') && !part.EndsWith(' ') &&
            !part.Any(c => char.IsControl(c) || c is '/' or ':' or '*' or '?' or '"' or '<' or '>' or '|') &&
            !Reserved(part.Split('.')[0].TrimEnd(' '))) && (!exe || path[(path.LastIndexOf('\\') + 1)..].Length > 4);

        static bool Reserved(string part)
        {
            string upper = part.ToUpperInvariant();
            return upper is "CON" or "NUL" or "AUX" or "PRN" or "CONIN$" or "CONOUT$" ||
                upper.Length == 4 && (upper.StartsWith("COM", StringComparison.Ordinal) || upper.StartsWith("LPT", StringComparison.Ordinal)) &&
                (upper[3] is >= '1' and <= '9' or '¹' or '²' or '³');
        }
    }

    // This local executor option can ONLY narrow the ordinary bulk fix. The
    // workflow derives it from the exact approved row after dispatch validation;
    // it is not saved to the session, imported or accepted as authorization.
    public const string BrainExactTargetOption = "brainExactGpuTarget";

    private static List<string[]>? Candidates(SystemProfile p)
    {
        if (!KnownHybrid(p)) return null;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new List<string[]>();
        foreach (var game in p.Games)
        {
            if (string.IsNullOrWhiteSpace(game.InstallDir) || game.Executables is not { Count: > 0 }
                || game.ExeGpuPreferences is null) return null;
            var root = game.InstallDir.Replace('/', '\\').TrimEnd('\\');
            var files = game.Executables.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (files.Any(e => !KnownExe(e, root) || !seen.Add(e))
                || game.ExeGpuPreferences.Keys.Any(e => !files.Contains(e, StringComparer.OrdinalIgnoreCase))) return null;
            if (game.ExeGpuPreferences.Count == 0) pending.Add(files);
        }
        return pending;
    }

    protected override void Execute(ChangeContext ctx)
    {
        var games = Candidates(ctx.Profile) ??
            throw new ChangeAbortedException("Не удалось проверить видеокарты или список файлов игр. Повторите анализ.");
        if (ctx.Options.TryGetValue(BrainExactTargetOption, out var exact))
        {
            // Revalidate at execution, after the session/journal/restore-point steps.
            // Never expand a reviewed one-file operation even if the snapshot changed.
            if (games is not [var files] || files is not [var only] ||
                !string.Equals(only, exact, StringComparison.Ordinal) ||
                !HasKnownSingleBrainPath(ctx.Profile, only))
                throw new ChangeAbortedException("Состав игр изменился. Повторите анализ перед настройкой видеокарты.");
            ctx.SetIfMissing(ChangeType.Registry, Targets.Reg(Key, only), StateValue.Str("GpuPreference=2;"));
            return;
        }
        foreach (var files in games)
        {
            // Проверяем всю игру до первой записи: выбор для последнего .exe защищает и первый.
            var targets = files.Select(exe => Targets.Reg(Key, exe)).ToArray();
            if (targets.Any(t => ctx.Read(ChangeType.Registry, t).Exists)) continue;
            foreach (var target in targets)
            {
                ctx.SetIfMissing(ChangeType.Registry, target, StateValue.Str("GpuPreference=2;"));
                if (ctx.Unverified.Count > 0) return;
            }
        }
    }
}

public sealed class WindowedOptimizationsFix : FixBase
{
    public const string ValueName = "DirectXUserGlobalSettings";
    public override string Id => FixIds.WindowedOptimizations;
    public override EvidenceLevel Evidence => EvidenceLevel.Varies;
    public override string Title => "Оптимизация оконных игр и VRR (Windows 11)";
    public override string Explanation => "Включает «Оптимизацию для игр в окне» и «Оптимизацию переменной частоты обновления» в настройках графики Windows. " +
                                          "Остальные глобальные настройки DirectX сохраняются.";
    public override FixCategory Category => FixCategory.GameSettings;

    public override bool IsApplicable(SystemProfile p) =>
        p.Os.IsWindows11 && p.Graphics.WindowedOptimizationsEnabled is bool windowed &&
        p.Graphics.VrrOptimizationsEnabled is bool vrr && (!windowed || !vrr) &&
        (vrr || (p.Displays is { Count: > 0 } && p.Displays.All(d => d?.VrrSupported == true)));
    public override bool IsAlreadyApplied(SystemProfile p) =>
        p.Graphics.WindowedOptimizationsEnabled == true && p.Graphics.VrrOptimizationsEnabled == true;

    protected override void Execute(ChangeContext ctx)
    {
        if (IsAlreadyApplied(ctx.Profile)) return;
        if (!IsApplicable(ctx.Profile))
            throw new ChangeAbortedException("Недостаточно данных для изменения настроек оконных игр и VRR. Повторите анализ.");

        var target = Targets.Reg(GpuPreferenceDgpuFix.Key, ValueName);
        var current = ctx.Read(ChangeType.Registry, target);
        if (current is not { Exists: true, Kind: "String", Value: string raw } || raw.Contains('\0') ||
            FlagPosition(raw, "SwapEffectUpgradeEnable") is not int windowed ||
            FlagPosition(raw, "VRROptimizeEnable") is not int vrr)
            throw new ChangeAbortedException("Не удалось однозначно прочитать настройки оконных игр и VRR. Повторите анализ.");

        if (raw[windowed] == '1' && raw[vrr] == '1') return;
        if ((raw[windowed] == '1') != ctx.Profile.Graphics.WindowedOptimizationsEnabled ||
            (raw[vrr] == '1') != ctx.Profile.Graphics.VrrOptimizationsEnabled)
            throw new ChangeAbortedException("После анализа настройки оконных игр или VRR изменились. Повторите анализ.");

        // Меняем только цифры проверенных флагов, не пересобирая остальные параметры DirectX.
        var updated = raw.ToCharArray();
        updated[windowed] = updated[vrr] = '1';
        ctx.SetIfCurrent(ChangeType.Registry, target, current, StateValue.Str(new string(updated)));
    }

    // Та же грамматика, что в GraphicsSettingsCollector: один флаг 0/1, без дубликатов.
    private static int? FlagPosition(string raw, string key)
    {
        int? position = null;
        var parts = raw.AsSpan().Split(';');
        while (parts.MoveNext())
        {
            var range = parts.Current;
            var token = raw.AsSpan(range).TrimEnd();
            var part = token.TrimStart();
            int i = part.IndexOf('=');
            var name = i < 0 ? part : part[..i];
            if (!name.TrimEnd().Equals(key.AsSpan(), StringComparison.OrdinalIgnoreCase)) continue;
            if (position.HasValue || i != key.Length || part.Length != i + 2 || part[^1] is not ('0' or '1'))
                return null;
            position = range.Start.Value + token.Length - 1;
        }
        return position;
    }

    /// <summary>Слияние строки вида «A=1;B=0;» с сохранением неизвестных ключей и их порядка.</summary>
    public static string Merge(string? existing, params (string Key, string Value)[] set)
    {
        var pairs = new List<(string K, string V)>();
        foreach (var part in (existing ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int i = part.IndexOf('=');
            if (i > 0) pairs.Add((part[..i], part[(i + 1)..]));
        }
        foreach (var (k, v) in set)
        {
            int idx = pairs.FindIndex(p => string.Equals(p.K, k, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0) pairs[idx] = (pairs[idx].K, v); else pairs.Add((k, v));
        }
        return string.Concat(pairs.Select(p => $"{p.K}={p.V};"));
    }

    public static Dictionary<string, string> Parse(string? s)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in (s ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int i = part.IndexOf('=');
            if (i > 0) d[part[..i]] = part[(i + 1)..];
        }
        return d;
    }
}

public sealed class GameModeOnFix : FixBase
{
    public override string Id => FixIds.GameModeOn;
    public override EvidenceLevel Evidence => EvidenceLevel.Varies;
    public override string Title => "Включить игровой режим Windows";
    public override string Explanation => "Включает игровой режим, только если он был выключен при анализе и остаётся выключенным.";
    public override FixCategory Category => FixCategory.GameSettings;
    public override bool IsApplicable(SystemProfile p) => p.Graphics.GameModeEnabled == false;
    public override bool IsAlreadyApplied(SystemProfile p) => p.Graphics.GameModeEnabled == true;

    protected override void Execute(ChangeContext ctx)
    {
        if (IsAlreadyApplied(ctx.Profile)) return;
        if (!IsApplicable(ctx.Profile))
            throw new ChangeAbortedException("Анализ не подтвердил, что игровой режим выключен. Повторите анализ.");

        var target = Targets.Reg(@"HKCU\Software\Microsoft\GameBar", "AutoGameModeEnabled");
        var current = ctx.Read(ChangeType.Registry, target);
        if (current == StateValue.DWord(1)) return;
        if (current != StateValue.DWord(0))
            throw new ChangeAbortedException("Настройка игрового режима изменилась или недоступна. Повторите анализ.");
        ctx.SetIfCurrent(ChangeType.Registry, target, current, StateValue.DWord(1));
    }
}

// Keep the historical ID for journal/report compatibility. The supported current route is
// manual Windows Settings; no new registry writes, even from a stale or direct apply request.
public sealed class GameDvrOffFix : FixBase
{
    public override string Id => FixIds.GameDvrOff;
    public override string Title => "Фоновая запись Xbox Game Bar";
    public override string Explanation => "Проверьте фоновую запись вручную в параметрах Windows. Opti не отключает запись и не трогает OBS.";
    public override FixCategory Category => FixCategory.GameSettings;
    public override RiskLevel Risk => RiskLevel.Moderate;
    public override EvidenceLevel Evidence => EvidenceLevel.Varies;
    public override bool NeedsUserChoice => true;
    public override bool IsApplicable(SystemProfile p) => false;
    public override bool IsAlreadyApplied(SystemProfile p) => false;
    protected override void Execute(ChangeContext ctx) =>
        throw new ChangeAbortedException("Фоновая запись проверяется только вручную в параметрах Windows. Настройки не изменены.");
}

public sealed class MpoResetFix : FixBase
{
    public const string Key = @"HKLM\SOFTWARE\Microsoft\Windows\Dwm";
    public override string Id => FixIds.MpoReset;
    public override EvidenceLevel Evidence => EvidenceLevel.Varies;
    public override string Title => "Сбросить системную настройку MPO";
    public override string Explanation => "Удаляет только значение OverlayTestMode = 5 для всего ПК. Потребуется перезагрузка. " +
                                          "Если вы задали его из-за мерцания, оставьте настройку без изменений.";
    public override FixCategory Category => FixCategory.Display;
    public override bool RequiresReboot => true;
    public override bool IsApplicable(SystemProfile p) => p.Os.IsWin11_24H2OrLater && p.Graphics.OverlayTestMode == 5;
    public override bool IsAlreadyApplied(SystemProfile p) => p.Graphics.OverlayTestMode is null;

    protected override void Execute(ChangeContext ctx)
    {
        if (!IsApplicable(ctx.Profile))
            throw new ChangeAbortedException("Для сброса MPO нужно подтвердить Windows 11 24H2 или новее и значение OverlayTestMode = 5.");

        var target = Targets.Reg(Key, "OverlayTestMode");
        var current = ctx.Read(ChangeType.Registry, target);
        if (current == StateValue.Missing) return;
        if (current != StateValue.DWord(5))
            throw new ChangeAbortedException("Настройка MPO изменилась или имеет неизвестный формат. Повторите анализ.");
        ctx.SetIfCurrent(ChangeType.Registry, target, current, StateValue.Missing);
    }
}

/// <summary>
/// HAGS: переключает в противоположное состояние (вариант «B» для A/B-замера).
/// Опция «variant» = on|off задаёт состояние явно.
/// </summary>
public sealed class HagsAbFix : FixBase
{
    public const string Key = @"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers";
    public override string Id => FixIds.HagsAb;
    public override EvidenceLevel Evidence => EvidenceLevel.Varies;
    public override string Title => "Аппаратное планирование GPU (HAGS): проверить оба варианта";
    public override string Explanation => "Переключает HAGS для A/B-сравнения. Если улучшение не подтверждено, Opti попытается вернуть прежнее значение. Требуется перезагрузка.";
    public override RiskLevel Risk => RiskLevel.Moderate;
    public override bool RequiresReboot => true;
    public override bool RequiresAbTest => true;
    public override FixCategory Category => FixCategory.Experimental;

    public override bool IsApplicable(SystemProfile p) => p.Graphics is { HagsSupported: true, HagsEnabled: not null };
    public override bool IsAlreadyApplied(SystemProfile p) => false;

    protected override void Execute(ChangeContext ctx)
    {
        if (ctx.Profile.Graphics is not { HagsSupported: true, HagsEnabled: bool enabled })
            throw new ChangeAbortedException("Не удалось подтвердить поддержку HAGS и исходный вариант A.");

        // StartAb сохраняет и снимает именно «variant». Не превращаем старый или
        // неоднозначный выбор в команду выключить HAGS.
        bool? selected = ctx.Options.ToArray() switch
        {
            [] => null,
            [{ Key: "variant", Value: var v }] when string.Equals(v, "on", StringComparison.OrdinalIgnoreCase) => true,
            [{ Key: "variant", Value: var v }] when string.Equals(v, "off", StringComparison.OrdinalIgnoreCase) => false,
            _ => throw new ChangeAbortedException("Вариант HAGS не распознан. Выберите on или off."),
        };

        var target = Targets.Reg(Key, "HwSchMode");
        var desired = StateValue.DWord((selected ?? !enabled) ? 2u : 1u);
        StateValue current;
        try { current = ctx.Read(ChangeType.Registry, target); }
        catch (Exception ex) { throw new ChangeAbortedException("Не удалось прочитать настройку HAGS.", ex); }
        if (current == desired) return;

        // Без явного выбора B меняем только подтверждённое значение A (1 ↔ 2).
        // Системный режим без записи не равнозначен ни одному из этих значений.
        if (current == StateValue.Missing)
        {
            if (selected is null)
                throw new ChangeAbortedException("Режим HAGS не задан явно. Нельзя автоматически выбрать вариант B.");
            if (selected == enabled) return;
        }
        else if (current is not { Exists: true, Kind: "DWord", Value: "1" or "2" })
            throw new ChangeAbortedException("Неизвестное значение HAGS. Настройка не изменена.");

        ctx.SetIfCurrent(ChangeType.Registry, target, current, desired);
    }
}
