using Opti.Workflow.Adaptive;

namespace Opti.ViewModels;

/// <summary>One read-only card containing the exact opaque offer displayed to the user.
/// No caller-supplied process/detail strings or writable approval parameters.</summary>
public sealed class ClosedLoopTrialApprovalCard
{
    internal ClosedLoopTrialApprovalCard(ClosedLoopTrialOffer offer, string description)
        => (Offer, Description) = (offer, description);
    public ClosedLoopTrialOffer Offer { get; }
    public string Description { get; }
}

internal static class ClosedLoopTrialPresentation
{
    internal static ClosedLoopTrialApprovalCard? Approval(ClosedLoopTrialOffer? offer)
    {
        if (offer is null || offer.Setting != ClosedLoopTrialSetting.EcoQos ||
            offer.MaximumTrialSeconds is < 1 or > 60) return null;
        string? app = offer.App switch
        {
            ClosedLoopTrialApp.Paint => "Paint",
            ClosedLoopTrialApp.Photos => "Фотографии Windows",
            _ => null,
        };
        if (app is null) return null;
        return new(offer, $"Только {app}: временно включить экономичный режим выполнения (EcoQoS) не дольше {offer.MaximumTrialSeconds} с. "
            + "Приложение может работать медленнее; его не закрываем. Браузер, удалённое соединение, звук, запись и загрузки не являются целью изменения. "
            + "Opti сравнит системные показатели и проверит возвращение исходного значения; улучшение FPS не обещано. "
            + $"Разрешение действует до {offer.ApprovalExpiresAtUtc.ToLocalTime():HH:mm:ss}.");
    }

    internal static string Phase(ClosedLoopTrialPhase phase, bool stopping) => stopping
        ? "Запрошена остановка пробы. Итог и возврат значения пока проверяются."
        : phase switch
        {
            ClosedLoopTrialPhase.Applying => "Проверяю временную настройку…",
            ClosedLoopTrialPhase.Comparing => "Сравниваю системные показатели…",
            ClosedLoopTrialPhase.RetainingWithinLease => "Продолжаю краткую пробу в пределах разрешённого срока…",
            ClosedLoopTrialPhase.Restoring => "Проверяю возвращение исходного значения…",
            _ => "Подготавливаю согласованную пробу…",
        };

    internal static bool RequiresAttention(ClosedLoopTrialReceipt? receipt) => receipt is not null &&
        (receipt.PendingJournal || receipt.Outcome == ClosedLoopTrialOutcome.RecoveryRequired ||
            receipt.Restoration == ClosedLoopTrialRestoration.Unconfirmed);

    internal static string? Receipt(ClosedLoopTrialReceipt? receipt)
    {
        if (receipt is null || receipt.Outcome == ClosedLoopTrialOutcome.Unavailable) return null;
        // The current disconnected actor only supplies fixture evidence. Even if the
        // typed model says "Restored", it must not claim a change on the user's PC.
        string qualifier = receipt.IsNativeEvidence ? "" : "Модельная квитанция: изменения на этом ПК не подтверждены.\n";
        string outcome = receipt.Outcome switch
        {
            ClosedLoopTrialOutcome.NotStarted => "Проба не началась.",
            ClosedLoopTrialOutcome.Completed => "Проба завершена.",
            ClosedLoopTrialOutcome.Stopped => "Проба остановлена.",
            ClosedLoopTrialOutcome.RecoveryRequired => "Требуется проверка возврата.",
            _ => "Итог пробы не подтверждён.",
        };
        string applied = receipt.ApplyReadbackConfirmed ? "Временное значение: подтверждено чтением."
            : "Запись временного значения не подтверждена.";
        if (receipt.Outcome == ClosedLoopTrialOutcome.NotStarted &&
            !receipt.ApplyReadbackConfirmed && receipt.Restoration == ClosedLoopTrialRestoration.NotRequired)
            applied = "Изменение не подтверждено как выполненное.";

        string effect = receipt.Effect switch
        {
            ClosedLoopTrialEffect.RepeatedResourceRelief when receipt.ComparablePairs == 2 && !RequiresAttention(receipt) => "В двух сопоставимых системных окнах отмечено снижение нагрузки; эффект FPS не измерен.",
            ClosedLoopTrialEffect.RepeatedResourceRelief => "Польза по системным показателям не подтверждена.",
            ClosedLoopTrialEffect.Inconclusive => "Польза по системным показателям не подтверждена.",
            ClosedLoopTrialEffect.RegressionOrQualityUnconfirmed => "Улучшение либо сохранение качества не подтверждено.",
            _ => "Сравнение эффекта не выполнено.",
        };
        string restoration = receipt.Restoration switch
        {
            ClosedLoopTrialRestoration.OriginalObserved => "Исходное значение уже наблюдалось; повторная запись не потребовалась.",
            ClosedLoopTrialRestoration.ProcessExited => "Целевое приложение завершилось; возврат значения не подтверждался как запись.",
            ClosedLoopTrialRestoration.Restored when !RequiresAttention(receipt) => "Возврат исходного значения подтверждён чтением.",
            ClosedLoopTrialRestoration.NotRequired => "Подтверждённой записи, требующей возврата, нет.",
            _ => "Возврат исходного значения не подтверждён.",
        };
        string journal = RequiresAttention(receipt) ? "\nОстаётся незавершённая проверка возврата; новая проба недоступна." : "";
        return qualifier + outcome + "\n" + applied + "\n" + effect + "\n" + restoration + journal;
    }

    internal static string? RecoveryAttention(ClosedLoopTrialReceipt? receipt) => !RequiresAttention(receipt) ? null :
        receipt!.IsNativeEvidence ? "Возврат исходного значения не подтверждён. Новая проба недоступна."
        : "Модельная квитанция: возврат не подтверждён. Изменения на этом ПК не подтверждены.";
}
