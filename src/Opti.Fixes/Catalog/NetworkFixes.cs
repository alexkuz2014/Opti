using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Fixes.Backends;

namespace Opti.Fixes.Catalog;

/// <summary>Отключение алгоритма Нейгла и отложенных подтверждений TCP на активных сетевых адаптерах.</summary>
public sealed class NagleOffFix : FixBase
{
    public const string InterfacesKey = @"HKLM\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\";

    public override string Id => FixIds.NetNagleOff;
    public override EvidenceLevel Evidence => EvidenceLevel.Varies;
    public override string Title => "Отправлять пакеты TCP без задержки (отключить алгоритм Нейгла)";
    public override string Explanation => "Для активных сетевых адаптеров ставит TcpAckFrequency = 1 и TCPNoDelay = 1: Windows перестаёт придерживать мелкие пакеты и подтверждения. " +
                                          "Снижает задержку в играх на TCP (MMO, часть MOBA и стратегий). Шутерам на UDP не помогает и не мешает. " +
                                          "Скорость скачивания не меняется. Вступает в силу после перезагрузки.";
    public override RiskLevel Risk => RiskLevel.Moderate;
    public override bool RequiresReboot => true;
    public override FixCategory Category => FixCategory.Network;

    private static IEnumerable<NetAdapterInfo> Candidates(SystemProfile p) =>
        p.Network.Where(n => n.IsUp && !string.IsNullOrEmpty(n.InterfaceGuid) && n.Kind is NetAdapterKind.Ethernet or NetAdapterKind.WiFi);

    public override bool IsApplicable(SystemProfile p) => Candidates(p).Any();
    public override bool IsAlreadyApplied(SystemProfile p) => Candidates(p).All(n => n.NagleDisabled == true);

    protected override void Execute(ChangeContext ctx)
    {
        foreach (var a in Candidates(ctx.Profile).Where(n => n.NagleDisabled != true))
        {
            SetDword(ctx, InterfacesKey + a.InterfaceGuid, "TcpAckFrequency", 1);
            SetDword(ctx, InterfacesKey + a.InterfaceGuid, "TCPNoDelay", 1);
        }
    }
}

// Бэкенд адресует адаптер по имени и не умеет восстановить отсутствующее свойство драйвера.
internal static class AdapterSwitches
{
    internal static IEnumerable<NetAdapterInfo> Active(SystemProfile p)
    {
        // Имя должно однозначно указывать на один адаптер, а не задавать шаблон для PowerShell.
        foreach (var group in p.Network.GroupBy(a => a.Name, StringComparer.OrdinalIgnoreCase))
        {
            string name = group.Key;
            if (group.Count() != 1 || string.IsNullOrWhiteSpace(name) || name != name.Trim()
                || name.Any(c => char.IsControl(c) || c is Targets.Sep or '*' or '?' or '[' or ']' or '`')) continue;
            var a = group.Single();
            if (a.IsUp && a.Kind is NetAdapterKind.Ethernet or NetAdapterKind.WiFi) yield return a;
        }
    }

    internal static void Apply(ChangeContext ctx, IEnumerable<string> targets, string before, string after)
    {
        var source = StateValue.Str(before);
        var desired = StateValue.Str(after);
        bool NeedsChange(string target)
        {
            var current = ctx.Read(ChangeType.NetAdapter, target);
            if (current == desired) return false;
            if (current != source)
                throw new ChangeAbortedException($"Драйвер не подтвердил исходное значение «{target}». Повторите анализ.");
            return true;
        }

        // Сначала проверяем весь набор, чтобы не прерывать связь ради заведомо неполного исправления.
        var requested = targets.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (requested.Length == 0)
            throw new ChangeAbortedException("Нет подтверждённых параметров активного сетевого адаптера. Повторите анализ.");
        var pending = requested.Where(NeedsChange).ToArray();
        foreach (var target in pending)
        {
            // После предыдущего изменения драйвер мог пересоздать или убрать свойство.
            if (ctx.Records.Count > 0 && !NeedsChange(target)) continue;
            ctx.Set(ChangeType.NetAdapter, target, desired);
            if (ctx.Unverified.Count > 0) break;
        }
    }
}

/// <summary>Отключение Energy Efficient Ethernet и «зелёных» режимов сетевой карты.</summary>
public sealed class NetEeeOffFix : FixBase
{
    public override string Id => FixIds.NetEeeOff;
    public override EvidenceLevel Evidence => EvidenceLevel.Varies;
    public override string Title => "Отключить энергосбережение сетевой карты (EEE, Green Ethernet)";
    public override string Explanation => "Отключает распознанные переключатели энергосбережения активной проводной карты. " +
                                          "Если драйвер не подтвердит исходный режим, исправление остановится. Изменения вступят в силу после перезагрузки.";
    public override bool RequiresReboot => true;
    public override FixCategory Category => FixCategory.Network;

    // Только известные NetworkCollector.EnergyKeywords. Сохранённый профиль не расширяет список.
    private static readonly HashSet<string> Supported = new(StringComparer.OrdinalIgnoreCase)
        { "*EEE", "EEE", "EEELinkAdvertisement", "AdvancedEEE", "EnableGreenEthernet", "PowerSavingMode", "AutoPowerSaveModeEnabled" };

    private static IEnumerable<string> Candidates(SystemProfile p) =>
        from a in AdapterSwitches.Active(p)
        where a.Kind == NetAdapterKind.Ethernet
        from keyword in a.EnergySavingKeywords ?? []
        where Supported.Contains(keyword)
        select Targets.NetAdapterAdvanced(a.Name, keyword);

    public override bool IsApplicable(SystemProfile p) => Candidates(p).Any();
    // Сборщик перечисляет только включённые опции. Пустой список не доказывает, что EEE выключен.
    public override bool IsAlreadyApplied(SystemProfile p) => false;

    protected override void Execute(ChangeContext ctx) => AdapterSwitches.Apply(ctx, Candidates(ctx.Profile), "1", "0");
}

/// <summary>
/// Снимает ограничения загрузки, оставленные через msconfig или «оптимизаторы»: число процессоров меньше имеющегося,
/// предел памяти, режим одного процессора.
/// </summary>
public sealed class BcdBootLimitsResetFix : FixBase
{
    public override string Id => FixIds.BcdBootLimitsReset;
    public override string Title => "Снять ограничения загрузки (число процессоров, предел памяти)";
    public override string Explanation => "Удаляет из параметров загрузки значения numproc, maxmem, onecpu, truncatememory, которые ограничивают Windows. " +
                                          "Сами по себе они ничего не ускоряют: Windows и так использует все ядра и всю память. Вступает в силу после перезагрузки.";
    public override RiskLevel Risk => RiskLevel.Moderate;
    public override bool RequiresReboot => true;
    public override bool TouchesBcd => true;
    public override FixCategory Category => FixCategory.Timers;
    public override int Priority => -5;

    public override bool IsApplicable(SystemProfile p) => Opti.Core.Os.BootLimits.Find(p).Count > 0;
    public override bool IsAlreadyApplied(SystemProfile p) => !IsApplicable(p);

    protected override void Execute(ChangeContext ctx)
    {
        if (ctx.Profile.Security.BitLockerOnSystemDrive == true && !ctx.Options.ContainsKey("bitlockerAcknowledged"))
            throw new ChangeAbortedException("Включён BitLocker: подтвердите, что ключ восстановления под рукой (опция bitlockerAcknowledged).",
                bcdFailure: new(BcdFailurePhase.Guard, BcdFailureReason.AcknowledgementRequired));
        foreach (var limit in Opti.Core.Os.BootLimits.Find(ctx.Profile))
        {
            var t = Targets.Bcd(limit.Element);
            if (ctx.Read(ChangeType.Bcd, t).Exists) ctx.Delete(ChangeType.Bcd, t);
        }
    }
}

/// <summary>Включение Receive Side Scaling: входящие сетевые пакеты обрабатываются не одним ядром процессора.</summary>
public sealed class NetRssOnFix : FixBase
{
    public override string Id => FixIds.NetRssOn;
    public override string Title => "Включить масштабирование приёма пакетов (RSS)";
    public override string Explanation => "RSS распределяет обработку входящих сетевых пакетов по ядрам процессора. " +
                                          "Opti включает RSS, только если драйвер подтверждает, что функция выключена. Связь может ненадолго прерваться.";
    public override EvidenceLevel Evidence => EvidenceLevel.Varies;
    public override FixCategory Category => FixCategory.Network;

    private static IEnumerable<string> Candidates(SystemProfile p) => p.Cpu.Threads < 4 ? [] :
        AdapterSwitches.Active(p).Where(n => n.RssEnabled == false).Select(n => Targets.NetAdapter(n.Name, "Rss"));

    public override bool IsApplicable(SystemProfile p) => Candidates(p).Any();
    public override bool IsAlreadyApplied(SystemProfile p)
    {
        var active = AdapterSwitches.Active(p).ToArray();
        return active.Length > 0 && active.All(n => n.RssEnabled == true);
    }

    protected override void Execute(ChangeContext ctx)
    {
        if (!IsAlreadyApplied(ctx.Profile))
            AdapterSwitches.Apply(ctx, Candidates(ctx.Profile), "Disabled", "Enabled");
    }
}

/// <summary>Включение TRIM для SSD.</summary>
public sealed class TrimOnFix : FixBase
{
    public const string Key = @"HKLM\SYSTEM\CurrentControlSet\Control\FileSystem";
    public const string ValueName = "DisableDeleteNotification";

    public override string Id => FixIds.TrimOn;
    public override string Title => "Разрешить уведомления TRIM в Windows";
    public override string Explanation => "Меняет общую настройку Windows, а не отдельного SSD. После перезагрузки повторите анализ. " +
                                          "Он проверяет настройку NTFS, но не показывает, выполнил ли накопитель команду TRIM.";
    public override RiskLevel Risk => RiskLevel.Moderate;
    public override bool RequiresReboot => true;
    public override FixCategory Category => FixCategory.Background;

    private static bool? ReportedNtfsTrim(SystemProfile p)
    {
        // DiskCollector копирует один ответ NTFS во все SSD и NVMe. Смешанные показания
        // нельзя использовать для системного изменения, даже если у одного диска указано «выкл».
        var states = p.Disks.Where(d => d.MediaType is DiskMediaType.Ssd or DiskMediaType.Nvme)
            .Select(d => d.TrimEnabled).Distinct().Take(2).ToArray();
        return states is [var state] ? state : null;
    }

    public override bool IsApplicable(SystemProfile p) => ReportedNtfsTrim(p) == false;
    public override bool IsAlreadyApplied(SystemProfile p) => ReportedNtfsTrim(p) == true;

    protected override void Execute(ChangeContext ctx)
    {
        if (ReportedNtfsTrim(ctx.Profile) is not bool enabled)
            throw new ChangeAbortedException("Не удалось подтвердить состояние TRIM для SSD. Повторите анализ.");
        if (enabled) return;

        string target = Targets.Reg(Key, ValueName);
        var current = ctx.Read(ChangeType.Registry, target);
        var allow = StateValue.DWord(0);
        if (current == allow) return;
        var blocked = StateValue.DWord(1);
        if (current != blocked)
            throw new ChangeAbortedException("Исходная настройка TRIM недоступна или имеет неизвестное значение. Повторите анализ.");
        ctx.SetIfCurrent(ChangeType.Registry, target, blocked, allow);
    }
}
