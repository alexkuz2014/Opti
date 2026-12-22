using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Tweaks;
using Opti.Fixes.Services;
using Opti.Workflow.Cleanup;

namespace Opti.Workflow.Maximum;

/// <summary>Один шаг «Максимума оптимизации» для списка «что сделано»: хранится в сессии и переживает перезагрузку.</summary>
public sealed class MaxStep
{
    public string Title { get; set; } = "";
    public string Status { get; set; } = "";
    /// <summary>good / warn / bad / neutral — как у остальных списков интерфейса.</summary>
    public string Tone { get; set; } = "neutral";
    public List<string> Details { get; set; } = new();
}

/// <summary>Итог установки драйверов через Центр обновления Windows.</summary>
public sealed class DriverUpdateReport
{
    public List<string> Installed { get; set; } = new();
    public List<string> Failed { get; set; } = new();
    /// <summary>Видеодрайверы Центр обновления предлагал, но мы их не ставим: свежий видеодрайвер надёжнее брать у производителя.</summary>
    public List<string> SkippedDisplay { get; set; } = new();
    public bool RebootRequired { get; set; }
    /// <summary>Не удалось связаться с Центром обновления (нет сети, служба отключена, нет прав).</summary>
    public string? Error { get; set; }
}

public interface IDriverUpdater
{
    Task<DriverUpdateReport> UpdateAsync(IProgress<string>? progress, CancellationToken ct);
}

/// <summary>
/// Только обратимые твики, которые действуют сразу и попадают в журнал сессии.
/// Очистка, драйверы и настройки с отложенным эффектом остаются в ручных разделах.
/// </summary>
public sealed class MaxOptimizer
{
    private readonly TweakService _tweaks;
    private readonly int _osBuild;
    private readonly SystemProfile? _profile;

    public MaxOptimizer(TweakService tweaks, int osBuild, SystemProfile? profile = null)
    {
        _profile = profile;
        _tweaks = tweaks;
        _osBuild = osBuild;
    }

    // Совместимость с прежними вызовами. Даже при updateDrivers: true у автоцикла нет
    // доступа к установщику и очистке: не сохраняем сервисы и не запрашиваем список файлов.
    public MaxOptimizer(TweakService tweaks, Func<IReadOnlyList<ICleanupTarget>> cleanup, IDriverUpdater? drivers,
        int osBuild, SystemProfile? profile = null) : this(tweaks, osBuild, profile) { }

    public Task<Result> RunAsync(string sessionId, IProgress<MaxStep>? stepDone, IProgress<string>? status,
        bool updateDrivers, CancellationToken ct) => RunAsync(sessionId, stepDone, status, ct);

    public sealed record Result(List<MaxStep> Steps, bool RebootRequired)
    {
        public bool Canceled { get; init; }
    }

    public readonly record struct TweakReadiness(int Pending, int AlreadySet, int Unverified);

    /// <summary>Снимок до замера, не разрешение на запись. Перед применением читаем заново.</summary>
    public TweakReadiness CheckTweaks()
    {
        int pending = 0, alreadySet = 0, unverified = 0;
        foreach (var id in TweakCatalog.MaxIdsFor(_profile))
        {
            if (EligibleTweak(id) is not { } t) continue;
            var current = _tweaks.ReadImmediateGaming(t);
            if (current is null) unverified++;
            else if (current == StateValue.DWord(0)) alreadySet++;
            else pending++;
        }
        return new(pending, alreadySet, unverified);
    }

    public bool HasPendingTweaks() => CheckTweaks().Pending > 0;

    private Tweak? EligibleTweak(string id)
    {
        var t = TweakCatalog.Find(id);
        return t is { Category: TweakCategory.Gaming, ApplyMode: TweakApplyMode.Immediate }
            && t.Evidence != EvidenceLevel.Hypothesis && _tweaks.IsAvailable(t, _osBuild) ? t : null;
    }

    public async Task<Result> RunAsync(string sessionId, IProgress<MaxStep>? stepDone, IProgress<string>? status, CancellationToken ct)
    {
        var steps = new List<MaxStep>();
        if (!ct.IsCancellationRequested)
        {
            // Реестр и журнал синхронные. Оставляем UI доступным для отмены,
            // а уже записанные твики возвращаем даже при остановке в середине шага.
            var step = await Task.Run(() => ApplyTweaks(sessionId, status, ct));
            if (step is not null)
            {
                steps.Add(step);
                stepDone?.Report(step);
            }
        }
        return new Result(steps, RebootRequired: false) { Canceled = ct.IsCancellationRequested };
    }

    private MaxStep? ApplyTweaks(string sessionId, IProgress<string>? status, CancellationToken ct)
    {
        var step = new MaxStep { Title = "Твики для игр" };
        int done = 0, failed = 0;
        foreach (var id in TweakCatalog.MaxIdsFor(_profile))
        {
            if (ct.IsCancellationRequested) break;
            if (EligibleTweak(id) is not { } t) continue;
            var observed = _tweaks.ReadImmediateGaming(t);
            if (ct.IsCancellationRequested) break;
            if (observed is null)
            {
                step.Details.Add("исходное значение не подтверждено: " + t.Title);
                failed++;
                continue;
            }
            if (observed == StateValue.DWord(0)) continue;
            status?.Report(t.Title + "…");
            if (ct.IsCancellationRequested) break;
            try
            {
                // После отбора твика значение могло измениться вне Opti. Совпадение
                // итогового состояния само по себе не доказывает запись в этом запуске.
                bool changed = _tweaks.EnableImmediateGamingIfCurrent(t, observed, sessionId);
                if (_tweaks.ReadImmediateGaming(t) != StateValue.DWord(0))
                {
                    step.Details.Add("настройка не подтверждена: " + t.Title);
                    failed++;
                }
                else if (!changed)
                    step.Details.Add("уже настроено: " + t.Title);
                else
                {
                    step.Details.Add("включено: " + t.Title);
                    done++;
                }
            }
            catch (Exception ex)
            {
                step.Details.Add($"не удалось: {t.Title}: {ex.Message}");
                failed++;
            }
        }
        if (ct.IsCancellationRequested && done + failed == 0) return null;
        (step.Status, step.Tone) = (done, failed) switch
        {
            (0, 0) => ("изменений не требуется", "neutral"),
            (_, 0) => ($"включено: {done}", "good"),
            (0, _) => ("не удалось подтвердить", "bad"),
            _ => ($"включено {done}, не удалось {failed}", "warn"),
        };
        if (ct.IsCancellationRequested) (step.Status, step.Tone) = ("остановлено · " + step.Status, "warn");
        return step;
    }
}
