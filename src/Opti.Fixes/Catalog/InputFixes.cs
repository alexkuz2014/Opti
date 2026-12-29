using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Fixes.Backends;

namespace Opti.Fixes.Catalog;

public sealed class MouseAccelOffFix : FixBase
{
    public const string Key = @"HKCU\Control Panel\Mouse";
    public override string Id => FixIds.MouseAccelOff;
    public override string Title => "Отключить ускорение мыши";
    public override string Explanation => "Снимает «Повышенную точность установки указателя»: движение курсора становится строго пропорциональным движению руки. " +
                                          "Вступает в силу после выхода из системы и повторного входа.";
    public override FixCategory Category => FixCategory.GameSettings;
    public override bool IsAlreadyApplied(SystemProfile p) => p.Input.MouseAcceleration != true;

    protected override void Execute(ChangeContext ctx)
    {
        SetString(ctx, Key, "MouseSpeed", "0");
        SetString(ctx, Key, "MouseThreshold1", "0");
        SetString(ctx, Key, "MouseThreshold2", "0");
    }
}

public sealed class AccessibilityHotkeysOffFix : FixBase
{
    public const string StickyKey = @"HKCU\Control Panel\Accessibility\StickyKeys";
    public const string FilterKey = @"HKCU\Control Panel\Accessibility\Keyboard Response";
    public override string Id => FixIds.AccessibilityHotkeysOff;
    public override string Title => "Отключить найденные сочетания для залипания клавиш и фильтрации ввода";
    public override string Explanation => "Только для неактивных функций: пять нажатий Shift для залипания клавиш и удержание правого Shift для фильтрации ввода. " +
                                          "Если пользуетесь этими сочетаниями, не отмечайте этот пункт.";
    public override FixCategory Category => FixCategory.GameSettings;
    public override bool NeedsUserChoice => true;
    private static bool Eligible(int? flags) => flags is int n && n >= 0 && (n & 4) != 0 && (n & 1) == 0;
    private static bool Off(int? flags) => flags is int n && n >= 0 && (n & 4) == 0;
    public override bool IsApplicable(SystemProfile p) => Eligible(p.Input.StickyKeysFlags) || Eligible(p.Input.FilterKeysFlags);
    public override bool IsAlreadyApplied(SystemProfile p) =>
        Off(p.Input.StickyKeysFlags) && Off(p.Input.FilterKeysFlags);

    protected override void Execute(ChangeContext ctx)
    {
        if (IsAlreadyApplied(ctx.Profile)) return;
        if (!IsApplicable(ctx.Profile))
            throw new ChangeAbortedException("Анализ не подтвердил доступные сочетания. Повторите проверку.");

        var pending = new List<(string Target, StateValue Before, StateValue After)>();
        void Check(string key, int? snapshot)
        {
            if (snapshot is not int flags || !Eligible(flags)) return;
            var target = Targets.Reg(key, "Flags");
            var before = StateValue.Str(flags.ToString(System.Globalization.CultureInfo.InvariantCulture));
            var after = StateValue.Str((flags & ~4).ToString(System.Globalization.CultureInfo.InvariantCulture));
            var current = ctx.Read(ChangeType.Registry, target);
            if (current == after) return;
            if (current != before)
                throw new ChangeAbortedException("Настройки специальных возможностей изменились или недоступны. Повторите анализ.");
            pending.Add((target, before, after));
        }

        Check(StickyKey, ctx.Profile.Input.StickyKeysFlags);
        Check(FilterKey, ctx.Profile.Input.FilterKeysFlags);
        foreach (var item in pending)
        {
            ctx.SetIfCurrent(ChangeType.Registry, item.Target, item.Before, item.After);
            if (ctx.Unverified.Count != 0) return;
        }
    }
}

public sealed class PageFileAutoFix : FixBase
{
    public const string Key = @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management";
    public override string Id => FixIds.PageFileAuto;
    public override string Title => "Включить системное управление файлом подкачки";
    public override string Explanation => "После перезагрузки Windows сможет выбирать размер файла подкачки. Он займёт место на диске. " +
                                          "Если вы отключили его намеренно, не выбирайте этот пункт.";
    public override RiskLevel Risk => RiskLevel.Moderate;
    // An observed absence can be intentional. Never normalize a baseline in the automatic/guided plan.
    public override bool NeedsUserChoice => true;
    public override bool RequiresReboot => true;
    public override FixCategory Category => FixCategory.Power;
    public override bool IsApplicable(SystemProfile p) => p.Memory.PageFileDisabled == true;
    public override bool IsAlreadyApplied(SystemProfile p) => p.Memory.PageFileDisabled == false;

    protected override void Execute(ChangeContext ctx)
    {
        if (IsAlreadyApplied(ctx.Profile)) return;
        if (!IsApplicable(ctx.Profile))
            throw new ChangeAbortedException("Не удалось подтвердить, что файл подкачки отключён. Повторите анализ.");

        string target = Targets.Reg(Key, "PagingFiles");
        var current = ctx.Read(ChangeType.Registry, target);
        var automatic = new StateValue(true, "MultiString", @"?:\pagefile.sys");
        if (current == automatic) return;

        // Только заведомо пустой список. Отсутствие значения не равно пустому REG_MULTI_SZ.
        // Даже «0 0» рядом с путём может означать явно выбранный диск.
        var disabled = new StateValue(true, "MultiString", "");
        if (current != disabled)
            throw new ChangeAbortedException("Список файлов подкачки изменился или недоступен. Проверьте настройки виртуальной памяти и повторите анализ.");
        ctx.SetIfCurrent(ChangeType.Registry, target, disabled, automatic);
    }
}
