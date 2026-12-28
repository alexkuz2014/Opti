using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Fixes.Backends;
using Opti.Fixes.Services;

namespace Opti.Fixes.Catalog;

public static class PowerGuids
{
    public const string HighPerformance = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";
    public const string UltimatePerformance = "e9a42b02-d5df-448d-aa00-03f14749eb61";

    public const string SubProcessor = "54533251-82be-4824-96c1-47b60b740d00";
    public const string ProcThrottleMax = "bc5038f7-23e0-4960-96da-33abaf5935ec";
    public const string CpMinCores = "0cc5b647-c1df-4637-891a-dec35c318583";

    public const string SubUsb = "2a737441-1930-4402-8d77-b2bebba308a3";
    public const string UsbSelectiveSuspend = "48e6b7a6-50f5-4782-a5d4-53bb8f07e226";

    public const string SubPciExpress = "501a4d13-42af-4429-9fd1-a8218c268e20";
    public const string PcieAspm = "ee12f906-d277-404b-b6da-e5fa1a576df5";

    /// <summary>Режим питания Windows «Максимальная производительность».</summary>
    public const string OverlayBestPerformance = "ded574b5-45a0-4f42-8737-46345c09c238";

    public const string SubWireless = "19cbb8fa-5279-450e-9fac-8a3d5fedd0c1";
    public const string WirelessPowerSaving = "12bbebe6-58d6-4636-95bb-3217ef867c1a";
}

/// <summary>Только для ПК: переключает активную схему на «Высокая производительность» (или «Максимальная», если она уже есть).</summary>
public sealed class PowerSchemePerfFix : FixBase
{
    public override string Id => FixIds.PowerSchemePerf;
    public override EvidenceLevel Evidence => EvidenceLevel.Varies;
    public override string Title => "Схема питания «Высокая производительность»";
    public override string Explanation => "Процессор быстрее выходит на высокие частоты и не паркует ядра. Если в системе есть только «Сбалансированная» схема, создаётся скрытая «Максимальная производительность» " +
                                          "(как командой powercfg -duplicatescheme). Выигрыш обычно небольшой — единицы процентов; зато плавнее отклик. Только для настольных ПК; на ноутбуке меняются лишь параметры от сети. " +
                                          "При откате прежняя схема возвращается, созданная остаётся в списке и ничего не расходует.";
    public override FixCategory Category => FixCategory.Power;
    public override int Priority => -10; // раньше POWER_AC_TUNING, чтобы тонкая настройка применялась к новой схеме

    public static string? PickScheme(SystemProfile p) =>
        p.Power.AvailableSchemeGuids.FirstOrDefault(g => Eq(g, PowerGuids.UltimatePerformance))
        ?? p.Power.AvailableSchemeGuids.FirstOrDefault(g => Eq(g, PowerGuids.HighPerformance));

    /// <summary>Скрытую схему «Максимальная производительность» можно создать на настольном ПК с Windows 10 1803 и новее.</summary>
    public static bool CanCreateUltimate(SystemProfile p) => Desktop(p) && p.Os.Build >= 17134;

    internal static bool Desktop(SystemProfile p) => !p.Device.FormFactorUnverified && !p.Device.IsLaptop && !p.Device.HasBattery;
    internal static bool KnownAcScheme(SystemProfile p) => p.Power.OnAcPower == true
        && Guid.TryParse(p.Power.ActiveSchemeGuid, out var scheme) && scheme != Guid.Empty;

    // Пустой или противоречивый список не означает, что доступна только «Сбалансированная».
    private static bool HasSourceScheme(SystemProfile p)
    {
        if (p.Power.AvailableSchemeGuids is not { Count: > 0 } schemes ||
            !Guid.TryParse(p.Power.ActiveSchemeGuid, out var active)) return false;
        var seen = new HashSet<Guid>();
        foreach (var scheme in schemes)
            if (!Guid.TryParse(scheme, out var id) || id == Guid.Empty || !seen.Add(id)) return false;
        return seen.Contains(active);
    }

    public override bool IsApplicable(SystemProfile p) => Desktop(p) && KnownAcScheme(p) && HasSourceScheme(p)
        && (PickScheme(p) is not null || CanCreateUltimate(p));
    public override bool IsAlreadyApplied(SystemProfile p) =>
        Eq(p.Power.ActiveSchemeGuid, PowerGuids.HighPerformance) || Eq(p.Power.ActiveSchemeGuid, PowerGuids.UltimatePerformance);

    protected override void Execute(ChangeContext ctx)
    {
        // ApplyService допускает и прямой вызов без отбора в StrategyEngine.
        if (!Desktop(ctx.Profile))
            throw new ChangeAbortedException("Переключение всей схемы доступно только на настольном ПК без батареи.");
        if (!HasSourceScheme(ctx.Profile))
            throw new ChangeAbortedException("Список схем питания не подтверждает исходную схему. Повторите анализ.");
        var active = RequireActive(ctx, ctx.Profile.Power.ActiveSchemeGuid);
        if (IsAlreadyApplied(ctx.Profile)) return;
        var scheme = PickScheme(ctx.Profile) ?? (CanCreateUltimate(ctx.Profile) ? PowerGuids.UltimatePerformance
            : throw new ChangeAbortedException("Схема высокой производительности не найдена"));
        RequireLiveAc(ctx);
        ctx.SetIfCurrent(ChangeType.PowerSetting, Targets.ActiveScheme, active, StateValue.Str(Guid.Parse(scheme).ToString()));
    }

    internal static StateValue RequireActive(ChangeContext ctx, string? expected)
    {
        if (!KnownAcScheme(ctx.Profile))
            throw new ChangeAbortedException("Не подтверждены питание от сети и активная схема. Повторите анализ.");
        if (ctx.Read(ChangeType.PowerSetting, Targets.ActiveScheme) is not { Exists: true, Kind: "String" } live
            || !Eq(live.Value, expected))
            throw new ChangeAbortedException("Активная схема питания изменилась или недоступна. Повторите анализ.");
        return live;
    }

    // Снимок позволяет предложить действие, но не подтверждает питание при записи.
    // Это проверка в данный момент, не атомарная гарантия питания до конца операции.
    internal static void RequireLiveAc(ChangeContext ctx)
    {
        const string unknown = "Не удалось подтвердить питание от сети перед записью. Проверьте подключение и повторите анализ.";
        StateValue state;
        try { state = ctx.Read(ChangeType.PowerSetting, Targets.AcLinePower); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or NotSupportedException or System.Security.SecurityException)
        { throw new ChangeAbortedException(unknown, ex); }

        if (state == StateValue.DWord(1)) return;
        throw new ChangeAbortedException(state == StateValue.DWord(0)
            ? "Перед записью Windows показала «питание от сети: нет». Проверьте подключение и повторите анализ."
            : unknown);
    }

    internal static bool Eq(string? a, string? b) => Guid.TryParse(a, out var left) && left != Guid.Empty
        && Guid.TryParse(b, out var right) && left == right;
}

/// <summary>Параметры активной схемы только для работы от сети: без ограничения частоты, без энергосбережения USB/PCIe/Wi-Fi.</summary>
public sealed class PowerAcTuningFix : FixBase
{
    public override string Id => FixIds.PowerAcTuning;
    public override EvidenceLevel Evidence => EvidenceLevel.Varies;
    public override string Title => "Питание от сети: без энергосберегающих ограничений";
    public override string Explanation => "Для режима «от сети»: режим питания Windows «Максимальная производительность» (если стоит «Экономия заряда»), " +
                                          "максимальное состояние процессора 100 %, без парковки ядер (только ПК), выключено выборочное отключение USB, " +
                                          "энергосбережение PCIe (ASPM) и Wi-Fi. Параметры батареи не меняются.";
    public override FixCategory Category => FixCategory.Power;

    public override bool IsApplicable(SystemProfile p) => PowerSchemePerfFix.KnownAcScheme(p);
    public override bool IsAlreadyApplied(SystemProfile p) =>
        p.Power.AcMaxProcessorState is 100 && (!PowerSchemePerfFix.Desktop(p) || p.Power.AcCoreParkingMinCores is 100)
        && !string.Equals(p.Power.PowerModeOverlay, "BetterBattery", StringComparison.OrdinalIgnoreCase);

    protected override void Execute(ChangeContext ctx) => Tune(ctx, null);

    internal void Tune(ChangeContext ctx, FixApplyResult? priorSwitch)
    {
        var expected = ctx.Profile.Power.ActiveSchemeGuid;
        // Допускаем только подтверждённое переключение с исходной схемы в том же вызове Apply.
        // Старый журнал, параметры пользователя и совпадение с «Высокой» схемой сами по себе не разрешение.
        if (priorSwitch is { Outcome: not FixOutcome.NothingToChange })
        {
            if (priorSwitch is not { Outcome: FixOutcome.Applied, Changes: [
                    { Type: ChangeType.PowerSetting, Target: Targets.ActiveScheme, FixId: FixIds.PowerSchemePerf, RolledBack: false } change] }
                || change.SessionId != ctx.SessionId || !PowerSchemePerfFix.Eq(change.Previous?.Value, expected)
                || !PowerSchemePerfFix.Eq(change.After.Value, PowerSchemePerfFix.PickScheme(ctx.Profile) ?? PowerGuids.UltimatePerformance))
                throw new ChangeAbortedException("Переключение схемы не подтверждено. Настройки от сети не изменены.");
            expected = change.After.Value;
        }

        PowerSchemePerfFix.RequireActive(ctx, expected);
        string scheme = Guid.Parse(expected!).ToString();
        if (string.Equals(ctx.Profile.Power.PowerModeOverlay, "BetterBattery", StringComparison.OrdinalIgnoreCase))
        {
            const string betterBattery = "961cc777-2547-4f9d-8174-7d86181b8a7a";
            var overlay = ctx.Read(ChangeType.PowerSetting, Targets.PowerOverlay);
            if (overlay is not { Exists: true, Kind: "String" } || !PowerSchemePerfFix.Eq(overlay.Value, betterBattery))
                throw new ChangeAbortedException("Режим питания изменился или недоступен. Повторите анализ.");
            PowerSchemePerfFix.RequireLiveAc(ctx);
            ctx.Set(ChangeType.PowerSetting, Targets.PowerOverlay, StateValue.Str(PowerGuids.OverlayBestPerformance));
        }

        void Set(string sub, string setting, uint v)
        {
            if (ctx.Unverified.Count != 0) return;
            string target = Targets.PowerAc(scheme, sub, setting);
            // У параметров схемы нет операции удаления. Без исходного индекса откат невозможен.
            var current = ctx.Read(ChangeType.PowerSetting, target);
            if (!current.Exists) return;
            if (current.Kind != "String" || !uint.TryParse(current.Value, out var index))
                throw new ChangeAbortedException("Не удалось проверить исходный параметр схемы питания.");
            if (index == v) return;
            PowerSchemePerfFix.RequireActive(ctx, scheme);
            PowerSchemePerfFix.RequireLiveAc(ctx);
            ctx.Set(ChangeType.PowerSetting, target, StateValue.Str(v.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }

        Set(PowerGuids.SubProcessor, PowerGuids.ProcThrottleMax, 100);
        if (PowerSchemePerfFix.Desktop(ctx.Profile)) Set(PowerGuids.SubProcessor, PowerGuids.CpMinCores, 100);
        Set(PowerGuids.SubUsb, PowerGuids.UsbSelectiveSuspend, 0);
        Set(PowerGuids.SubPciExpress, PowerGuids.PcieAspm, 0);
        Set(PowerGuids.SubWireless, PowerGuids.WirelessPowerSaving, 0);
        if (ctx.Records.Count > 0) PowerSchemePerfFix.RequireActive(ctx, scheme);
    }
}

public sealed class PowerThrottlingOffFix : FixBase
{
    public const string Key = @"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerThrottling";
    internal static readonly string PolicyTarget = Targets.Reg(Key, "PowerThrottlingOff");
    public override string Id => FixIds.PowerThrottlingOff;
    public override EvidenceLevel Evidence => EvidenceLevel.Varies;
    public override string Title => "Отключить Power Throttling при питании от сети и от батареи";
    public override string Explanation => "Отключает энергосбережение фоновых процессов для всего ПК. Настройка сохраняется при переходе на батарею и может увеличить нагрев и расход заряда. " +
                                          "Если политика уже задана, Opti её не заменяет.";
    public override RiskLevel Risk => RiskLevel.Moderate;
    public override bool RequiresReboot => true;
    public override FixCategory Category => FixCategory.Power;
    public override bool IsApplicable(SystemProfile p) => p.Power.OnAcPower == true;
    public override bool IsAlreadyApplied(SystemProfile p) => p.Power.PowerThrottlingDisabledGlobally == true;

    protected override void Execute(ChangeContext ctx)
    {
        if (IsAlreadyApplied(ctx.Profile)) return;
        if (!IsApplicable(ctx.Profile))
            throw new ChangeAbortedException("Питание от сети не подтверждено. Подключите питание и повторите анализ.");

        // Снимок не отличает явно заданный 0 от отсутствия политики. Не заменяем ни одно заданное значение.
        var current = ctx.Read(ChangeType.Registry, PolicyTarget);
        var off = StateValue.DWord(1);
        if (current == off) return;
        if (current != StateValue.Missing)
            throw new ChangeAbortedException("Политика Power Throttling уже задана или имеет неизвестный формат. Opti её не меняет.");
        ctx.SetIfMissing(ChangeType.Registry, PolicyTarget, off);
    }
}

public sealed class BcdTimersResetFix : FixBase
{
    public override string Id => FixIds.BcdTimersReset;
    public override string Title => "Вернуть стандартные настройки системного таймера (BCD)";
    public override string Explanation => "Удаляет useplatformclock и useplatformtick из конфигурации загрузки — Windows сама выберет оптимальный таймер. Результат проверяется замером.";
    public override RiskLevel Risk => RiskLevel.Moderate;
    public override bool RequiresReboot => true;
    public override bool TouchesBcd => true;
    public override FixCategory Category => FixCategory.Timers;

    public override bool IsAlreadyApplied(SystemProfile p) => p.Timers.UsePlatformClock != true && p.Timers.UsePlatformTick != true;

    protected override void Execute(ChangeContext ctx)
    {
        if (ctx.Profile.Security.BitLockerOnSystemDrive == true && !ctx.Options.ContainsKey("bitlockerAcknowledged"))
            throw new ChangeAbortedException("Включён BitLocker: подтвердите, что ключ восстановления под рукой (опция bitlockerAcknowledged).",
                bcdFailure: new(BcdFailurePhase.Guard, BcdFailureReason.AcknowledgementRequired));
        foreach (var el in new[] { "useplatformclock", "useplatformtick" })
        {
            var t = Targets.Bcd(el);
            if (ctx.Read(ChangeType.Bcd, t).Exists) ctx.Delete(ChangeType.Bcd, t);
        }
    }
}

public sealed class TimerResolutionGlobalFix : FixBase
{
    public const string Key = @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\kernel";
    public override string Id => FixIds.TimerResGlobal;
    public override EvidenceLevel Evidence => EvidenceLevel.Varies;
    public override string Title => "Глобальные запросы разрешения таймера (Windows 11)";
    public override string Explanation => "Меняет область действия запросов разрешения таймера на поддерживаемых Windows 11. Время Sleep(1) не измеряет FPS или задержку игры. Если улучшение в A/B не подтверждено, Opti попытается вернуть прежнее значение.";
    public override RiskLevel Risk => RiskLevel.Moderate;
    public override bool RequiresReboot => true;
    public override bool RequiresAbTest => true;
    public override FixCategory Category => FixCategory.Timers;
    public override bool IsApplicable(SystemProfile p) => p.Os.IsWindows11;
    public override bool IsAlreadyApplied(SystemProfile p) => p.Timers.GlobalTimerResolutionRequests == true;
    protected override void Execute(ChangeContext ctx) => SetDword(ctx, Key, "GlobalTimerResolutionRequests", 1);
}

public sealed class StartupDisableFix : FixBase
{
    public override string Id => FixIds.StartupDisable;
    public override string Title => "Отключить выбранные программы в автозагрузке";
    public override string Explanation => "Отключает только отмеченные вами пункты тем же способом, что и «Диспетчер задач». Программы не удаляются; включить обратно можно в любой момент.";
    public override FixCategory Category => FixCategory.Background;
    public override bool NeedsUserChoice => true;

    public override bool IsApplicable(SystemProfile p) => p.Background.StartupItems.Any(i => i.Enabled && i.ApprovedKey is not null);
    public override bool IsAlreadyApplied(SystemProfile p) => false;

    /// <summary>Only exact, unambiguous enabled entries can be selected in the name-based preview.</summary>
    public static IEnumerable<StartupItem> SelectableStartupItems(IEnumerable<StartupItem> items)
    {
        var candidates = items.Where(i => !string.IsNullOrWhiteSpace(i.ApprovedKey)).ToArray();
        var names = candidates.ToLookup(i => i.Name, StringComparer.OrdinalIgnoreCase);
        var keys = candidates.ToLookup(i => i.ApprovedKey!, StringComparer.OrdinalIgnoreCase);
        return candidates.Where(i => i.Enabled && StartupService.IsUserEntry(i)
            && i.Name == i.Name.Trim() && !i.Name.Contains('\r') && !i.Name.Contains('\n')
            && names[i.Name].Count() == 1 && keys[i.ApprovedKey!].Count() == 1);
    }

    /// <summary>Опция «items»: имена пунктов через перевод строки.</summary>
    protected override void Execute(ChangeContext ctx)
    {
        if (!ctx.Options.TryGetValue("items", out var raw)) return;
        var names = raw.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Other callers can replay a saved plan without the UI's duplicate check.
        // Match against all current candidates, including disabled ones, before changing anything.
        var candidates = ctx.Profile.Background.StartupItems.Where(i => i.ApprovedKey is not null).ToArray();
        var selected = candidates.Where(i => names.Contains(i.Name)).ToArray();
        var usable = SelectableStartupItems(candidates).ToHashSet();
        if (selected.Any(i => i.Enabled && !usable.Contains(i))
            || selected.GroupBy(i => i.Name, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1))
            throw new InvalidOperationException("Некоторые выбранные пункты неоднозначны или не принадлежат текущему пользователю. Проверьте автозагрузку в Диспетчере задач.");

        // Validate the live state before any write. Read failures or unsupported flag formats
        // stop the whole fix; already-disabled entries keep their existing timestamp.
        var enabledTargets = selected.Where(i => i.Enabled)
            .Select(i => i.ApprovedKey!)
            .Select(target => (Target: target, Flag: ctx.Read(ChangeType.Registry, target)))
            .Where(item => StartupService.IsEnabled(item.Flag))
            .ToArray();
        // 03 00 00 00 + FILETIME — так помечает отключённые пункты Диспетчер задач
        var disabled = "03000000" + Convert.ToHexString(BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc()));
        // При чтении для журнала флаг должен совпасть целиком, включая тип и метку времени.
        foreach (var (target, flag) in enabledTargets)
            ctx.SetIfCurrent(ChangeType.Registry, target, flag, new StateValue(true, "Binary", disabled));
    }
}

public sealed class NetAdapterPowerOffFix : FixBase
{
    public override string Id => FixIds.NetAdapterPowerOff;
    public override EvidenceLevel Evidence => EvidenceLevel.Varies;
    public override string Title => "Запретить отключение сетевого адаптера для экономии энергии";
    public override string Explanation => "Снимает флажок «Разрешить отключение этого устройства для экономии энергии» у поддерживаемых адаптеров Ethernet и Wi-Fi, подключённых при анализе. " +
                                          "Доступно, если анализ подтвердил питание от сети. Настройка действует и при работе от батареи, поэтому она может разряжаться быстрее.";
    public override RiskLevel Risk => RiskLevel.Moderate;
    public override FixCategory Category => FixCategory.Network;

    private static IEnumerable<string> Candidates(SystemProfile p) =>
        AdapterSwitches.Active(p).Where(n => n.AllowComputerToTurnOff == true)
            .Select(n => Targets.NetAdapter(n.Name, "AllowComputerToTurnOffDevice"));

    public override bool IsApplicable(SystemProfile p) => p.Power.OnAcPower == true && Candidates(p).Any();
    public override bool IsAlreadyApplied(SystemProfile p)
    {
        var active = AdapterSwitches.Active(p).ToArray();
        return active.Length > 0 && active.All(n => n.AllowComputerToTurnOff == false);
    }

    protected override void Execute(ChangeContext ctx)
    {
        if (IsAlreadyApplied(ctx.Profile)) return;
        if (ctx.Profile.Power.OnAcPower != true)
            throw new ChangeAbortedException("Питание от сети не подтверждено. Подключите питание и повторите анализ.");
        var targets = Candidates(ctx.Profile).ToArray();
        if (targets.Length == 0)
            throw new ChangeAbortedException("Нет подтверждённых настроек питания подключённых адаптеров. Повторите анализ.");

        // Драйвер разрешает восстановить только Enabled или Disabled. Проверяем все цели до первой записи.
        var enabled = StateValue.Str("Enabled");
        var disabled = StateValue.Str("Disabled");
        var pending = new List<string>();
        foreach (var target in targets)
        {
            var current = ctx.Read(ChangeType.NetAdapter, target);
            if (current == disabled) continue;
            if (current != enabled)
                throw new ChangeAbortedException($"Драйвер не подтвердил исходное значение «{target}». Повторите анализ.");
            pending.Add(target);
        }
        foreach (var target in pending)
        {
            ctx.SetIfCurrent(ChangeType.NetAdapter, target, enabled, disabled);
            if (ctx.Unverified.Count != 0) return;
        }
    }
}
