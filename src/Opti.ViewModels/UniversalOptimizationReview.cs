using Opti.Analysis.Detectors;
using Opti.Core.Profile;
using Opti.Workflow.Cleanup;
using Opti.Workflow.Sessions;

namespace Opti.ViewModels;

/// <summary>
/// Один исходный снимок для главной, анализа и сравнения. Не запрашивает список файлов,
/// установленных программ или процессов, не запускает игровой замер в чужом процессе.
/// </summary>
internal sealed record UniversalOptimizationReview(string Summary, string? PauseReason)
{
    internal static UniversalOptimizationReview? From(TuneSession? session)
    {
        if (session?.Profile is not { } p) return null;
        // Старую сессию можно открыть без полного снимка. Не выдаём по ней
        // рекомендацию и не мешаем добраться до журнала для ручного отката.
        if (p.Os is null || p.ProblemDevices?.All(d => d is not null) != true ||
            p.Drivers?.All(d => d is not null) != true || p.Gpus?.All(g => g is not null) != true ||
            p.CollectorErrors?.All(e => e is not null) != true) return null;
        var setup = WindowsSetupEvidence.From(p);
        var maintenance = MaintenanceAssessment.Assess(p);
        // Положительный сигнал, а не отсутствие данных. Не принимаем незавершённое
        // обновление или базовый видеодрайвер за надёжные условия для 3D-теста.
        string? pause = setup switch
        {
            { PendingRestart: true } => "Есть признак ожидающей перезагрузки. Сверьте статус в Центре обновления Windows и повторите проверку.",
            { BasicDisplay: true } => "Обнаружен базовый видеодрайвер Windows. Сначала проверьте видеокарту в разделе «Драйверы».",
            _ => null,
        };
        string windows = setup.NetworkDriverMissing ? "У сетевого адаптера нет драйвера (код 28)."
            : setup.MissingDriverRows > 0 ? $"Без драйвера (код 28): {setup.MissingDriverRows}."
            : pause is not null ? "" : setup.Priority + ".";
        if (pause is not null) windows = (windows + " " + pause).TrimStart();

        // Для старых снимков ноль без числа доступных байтов означает «неизвестно».
        if (maintenance.WindowsVolume is { FreeGb: 0 })
            pause ??= "На томе Windows не осталось места. Сначала проверьте раздел «Очистка».";
        string recent = OsUpdatesStaleDetector.LatestHotfixDate(p) is { } date
            ? $"Последняя дата в Get-HotFix: {date:dd.MM.yyyy}. Это не доказывает причину."
            : "Нет надёжной даты в Get-HotFix.";
        string space = maintenance.WindowsVolume is { } volume
            ? $"{volume.Letter} свободно {VolumeSpace.Number(volume.FreeGb)} ГБ" +
                (volume.BelowGuide ? " (меньше 10 %). Удаление только с подтверждением" : "")
            : "Свободное место на диске Windows неизвестно";
        string startup = maintenance.Startup switch
        {
            { WorthReview: true } => "Проверьте автозагрузку.",
            { Partial: false } list => $"В автозагрузке включено: {list.Enabled}.",
            _ => "Автозагрузка: неполные данные.",
        };
        string games = session.Findings?.Any(f => f?.Id == "BG_CPU_HOG") == true
            ? $"В снимке есть нагрузка от {BackgroundCpuHogDetector.ThresholdPercent:0} % ЦП. Это не доказывает связь с игрой."
            : "Влияние фона на FPS не измерено.";

        return new(string.Join(Environment.NewLine,
            "Windows: " + windows,
            "Недавние изменения: " + recent + " Сверьте даты в «Программах».",
            "Обслуживание: " + space + ". " + startup,
            "Игры: " + games + " Проверьте игровой эпизод в разделе «Фризы»."), pause);
    }
}
