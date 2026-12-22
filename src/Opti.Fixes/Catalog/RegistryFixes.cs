using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Registry;
using Opti.Fixes.Backends;

namespace Opti.Fixes.Catalog;

/// <summary>
/// Возвращает стандартные значения Windows для нарушенных правил аудита реестра.
/// Можно ограничить набор правил опцией «rules» (Id через запятую). Каждое значение журналируется и откатывается.
/// </summary>
public abstract class RegistryDefaultsFixBase : FixBase
{
    public const string RulesOption = "rules";
    protected abstract RegistryRuleGroup Group { get; }
    public override FixCategory Category => FixCategory.Registry;
    public override RiskLevel Risk => RiskLevel.Moderate;
    public override bool RequiresReboot => true;

    public override bool IsApplicable(SystemProfile p) => RegistryAuditCatalog.Violations(p.RegistryAudit, Group).Any();
    public override bool IsAlreadyApplied(SystemProfile p) => !IsApplicable(p);

    protected override void Execute(ChangeContext ctx)
    {
        var rules = RegistryAuditCatalog.Violations(ctx.Profile.RegistryAudit, Group);
        // После загрузки JSON словарь теряет сравнение ключей CLI без учёта регистра.
        // Только отсутствие фильтра означает весь набор. Сверяем выбор целиком до первой записи.
        var filters = ctx.Options.Where(p => string.Equals(p.Key, RulesOption, StringComparison.OrdinalIgnoreCase))
            .Select(p => p.Value).Take(2).ToArray();
        // Неизвестный ключ в сохранённом выборе твиков не означает согласие на весь набор или его часть.
        if (Group == RegistryRuleGroup.Performance && ctx.Options.Count != filters.Length)
            throw new ChangeAbortedException("Не удалось подтвердить параметры выбора правил реестра. Выберите правила заново.");
        if (filters.Length != 0)
        {
            if (filters is not [string only] || string.IsNullOrWhiteSpace(only))
                throw new ChangeAbortedException("Выбор правил реестра пуст или неоднозначен. Выберите правила заново.");
            var ids = only.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var selected = rules.Where(r => ids.Contains(r.Id)).ToArray();
            if (ids.Count == 0 || selected.Length != ids.Count)
                throw new ChangeAbortedException("Выбранные правила не совпадают с результатом проверки реестра. Проверьте выбор заново.");
            rules = selected;
        }

        // Проверяем все выбранные удаления до первой записи группы. Не перечитываем
        // список нарушений между проверкой и применением: он не должен расшириться.
        Dictionary<RegistryRule, StateValue>? removals = null;
        if (Group == RegistryRuleGroup.Performance)
        {
            rules = rules.ToArray();
            var selected = rules.Where(r => r.DefaultDword is null)
                .Select(r => (Rule: r, Text: ctx.Profile.RegistryAudit[r.Id])).ToArray();
            removals = selected.ToDictionary(x => x.Rule, x => CheckRemoval(ctx, x.Rule, x.Text));
        }

        foreach (var r in rules)
        {
            var target = Targets.Reg(r.Key, r.ValueName);
            if (r.DefaultDword is { } d) ctx.Set(ChangeType.Registry, target, StateValue.DWord(d));
            else if (removals is not null)
            {
                var expected = removals[r];
                if (expected != StateValue.Missing)
                    ctx.SetIfCurrent(ChangeType.Registry, target, expected, StateValue.Missing);
            }
            else ctx.Delete(ChangeType.Registry, target);
        }
    }

    private static StateValue CheckRemoval(ChangeContext ctx, RegistryRule rule, string? text)
    {
        var target = Targets.Reg(rule.Key, rule.ValueName);
        StateValue current;
        try { current = ctx.Read(ChangeType.Registry, target); }
        catch (Exception ex) { throw new ChangeAbortedException("Не удалось проверить значение реестра. Повторите анализ.", ex); }
        if (current == StateValue.Missing) return current;

        // В аудите хранится только текст. Для удаления нужны и точная десятичная
        // запись, и подтверждённый сейчас DWORD, а не строка или QWORD с тем же числом.
        if (!uint.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var original)
            || current != StateValue.DWord(original) || current.Value != text)
            throw new ChangeAbortedException("Значение реестра изменилось или не подтверждено. Повторите анализ.");
        return current;
    }
}

public sealed class RegistryPerfDefaultsFix : RegistryDefaultsFixBase
{
    protected override RegistryRuleGroup Group => RegistryRuleGroup.Performance;
    public override string Id => FixIds.RegistryPerfDefaults;
    public override string Title => "Вернуть стандартные значения реестра (вредные «твики»)";
    public override string Explanation => "Убирает значения, оставленные «оптимизаторами»: большой системный кеш, отключённое восстановление видеодрайвера, " +
                                          "отключённые SysMain и Prefetch и т. п. Ставит значения, как в чистой Windows. Вступает в силу после перезагрузки.";
}

public sealed class RegistrySecurityDefaultsFix : RegistryDefaultsFixBase
{
    protected override RegistryRuleGroup Group => RegistryRuleGroup.UpdatesAndSecurity;
    public override string Id => FixIds.RegistrySecurityDefaults;
    public override string Title => "Включить обратно обновления и защиту Windows";
    public override string Explanation => "Снимает запреты на Центр обновления, драйверы из него, службы BITS и звука, Microsoft Defender и защиту процессора — " +
                                          "если их отключили через реестр. Вступает в силу после перезагрузки.";
}
