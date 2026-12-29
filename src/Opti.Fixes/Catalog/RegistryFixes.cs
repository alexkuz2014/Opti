using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Registry;
using Opti.Fixes.Backends;

namespace Opti.Fixes.Catalog;

/// <summary>Explicit review of selected registry rules only. The observed value is the
/// user's baseline, not implicit consent to normalize it.</summary>
public abstract class RegistryDefaultsFixBase : FixBase
{
    public const string RulesOption = "rules";
    protected abstract RegistryRuleGroup Group { get; }
    public override FixCategory Category => FixCategory.Registry;
    public override RiskLevel Risk => RiskLevel.Moderate;
    public override bool NeedsUserChoice => true;
    public override bool RequiresReboot => true;

    public override bool IsApplicable(SystemProfile p) => RegistryAuditCatalog.Violations(p.RegistryAudit, Group).Any();
    public override bool IsAlreadyApplied(SystemProfile p) => !IsApplicable(p);

    /// <summary>Validate a fresh explicit selection without reading or changing the system.</summary>
    public IReadOnlyList<RegistryRule> ReviewSelection(SystemProfile profile, IReadOnlyDictionary<string, string>? options)
    {
        // Missing/empty/ambiguous options are not consent to normalize the entire group,
        // including legacy saved sessions and the CLI. Require precisely the reviewed IDs.
        var filters = (options ?? new Dictionary<string, string>()).Where(p => string.Equals(p.Key, RulesOption, StringComparison.OrdinalIgnoreCase))
            .Select(p => p.Value).Take(2).ToArray();
        if (options?.Count != 1 || filters is not [string only] || string.IsNullOrWhiteSpace(only))
            throw new ChangeAbortedException("Выберите конкретные правила реестра заново. Общий выбор группы не разрешает изменения.");
        var parts = only.Split(',', StringSplitOptions.TrimEntries);
        var ids = parts.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (parts.Any(string.IsNullOrEmpty) || ids.Count != parts.Length)
            throw new ChangeAbortedException("Выбор правил реестра пуст или неоднозначен. Выберите правила заново.");
        var rules = RegistryAuditCatalog.Violations(profile.RegistryAudit, Group)
            .Where(r => ids.Contains(r.Id)).ToArray();
        if (rules.Length != ids.Count)
            throw new ChangeAbortedException("Выбранные правила не совпадают с результатом проверки реестра. Повторите анализ.");

        if (rules.Any(r => !uint.TryParse(profile.RegistryAudit[r.Id], System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var n) ||
                profile.RegistryAudit[r.Id] != n.ToString(System.Globalization.CultureInfo.InvariantCulture)))
            throw new ChangeAbortedException("Исходное значение реестра не подтверждено. Повторите анализ.");
        return rules;
    }

    protected override void Execute(ChangeContext ctx)
    {
        var rules = ReviewSelection(ctx.Profile, ctx.Options);
        // Preflight every selected target before the first write. A policy/service value that
        // was changed independently between review and apply is never reinterpreted as consent.
        // SetIfCurrent then rechecks immediately before journaling (not an atomic Windows CAS).
        var checkedRules = rules.Select(r => CheckCurrent(ctx, r, ctx.Profile.RegistryAudit[r.Id])).ToArray();
        foreach (var item in checkedRules)
        {
            if (item.Before == item.After) continue; // already desired externally, no Opti ownership
            ctx.SetIfCurrent(ChangeType.Registry, item.Target, item.Before, item.After);
            if (ctx.Unverified.Count != 0) return;
        }
    }

    private sealed record CheckedRule(string Target, StateValue Before, StateValue After);

    private static CheckedRule CheckCurrent(ChangeContext ctx, RegistryRule rule, string? text)
    {
        var target = Targets.Reg(rule.Key, rule.ValueName);
        var desired = rule.DefaultDword is { } d ? StateValue.DWord(d) : StateValue.Missing;
        StateValue current;
        try { current = ctx.Read(ChangeType.Registry, target); }
        catch (Exception ex) { throw new ChangeAbortedException("Не удалось проверить значение реестра. Повторите анализ.", ex); }
        if (current == desired) return new(target, current, desired);

        // Аудит хранит текст. Для изменения (включая удаление политики) нужны точная
        // десятичная запись и подтверждённый DWORD, а не STRING/QWORD с тем же числом.
        if (!uint.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var original)
            || current != StateValue.DWord(original) || current.Value != text)
            throw new ChangeAbortedException("Значение реестра изменилось или не подтверждено. Повторите анализ.");
        return new(target, current, desired);
    }
}

public sealed class RegistryPerfDefaultsFix : RegistryDefaultsFixBase
{
    protected override RegistryRuleGroup Group => RegistryRuleGroup.Performance;
    public override string Id => FixIds.RegistryPerfDefaults;
    public override string Title => "Изменить выбранные настройки реестра";
    public override string Explanation => "Только отмеченные вами правила. Нестандартное значение само по себе не доказывает проблему. " +
                                          "Если вы настроили систему намеренно, оставьте её как есть. Потребуется перезагрузка.";
}

public sealed class RegistrySecurityDefaultsFix : RegistryDefaultsFixBase
{
    protected override RegistryRuleGroup Group => RegistryRuleGroup.UpdatesAndSecurity;
    public override string Id => FixIds.RegistrySecurityDefaults;
    public override string Title => "Изменить выбранные политики и службы Windows";
    public override string Explanation => "Только отмеченные вами правила обновлений, служб или защиты. Политики могут быть намеренными, а отключение защиты может повышать риск. " +
                                          "Не меняем их автоматически. Потребуется перезагрузка.";
}
