using System.Diagnostics;
using Opti.Native;

namespace Opti.Workflow.Game;

public enum ProcPriority { Idle, BelowNormal, Normal, AboveNormal, High, Other }

/// <summary>Запущенный процесс в минимальном виде — достаточно для списка «Перед игрой» и для приглушения фона.</summary>
public sealed record ProcInfo(int Pid, string Name, long WorkingSetBytes, ProcPriority Priority, bool HasWindow)
{
    /// <summary>Для сверки оконных приложений. Один и тот же PID Windows может выдать заново.</summary>
    public long? StartedAtUtcTicks { get; init; }

    internal bool SameInstance(ProcInfo current) =>
        Pid == current.Pid && string.Equals(Name, current.Name, StringComparison.OrdinalIgnoreCase) &&
        (StartedAtUtcTicks is { } start ? current.StartedAtUtcTicks == start : ReferenceEquals(this, current));
}

/// <summary>Шов над процессами Windows: в тестах подменяется, в программе работает через System.Diagnostics.</summary>
public partial interface IProcessControl
{
    IReadOnlyList<ProcInfo> List();
    /// <summary>Отдельный временный режим: список и запуск только по запросу, без чтения сохранённых флагов.</summary>
    BackgroundFocus? CreateBackgroundFocus(TimeProvider? clock = null) => null;
    WorkingSetTrim? CreateWorkingSetTrim(TimeProvider? clock = null) => null;
    /// <summary>Опрос только для чтения; отсутствие счётчиков не разрешает менять процессы по имени.</summary>
    GameCpuSnapshot? ReadGameCpu(Func<string, bool> isGame, bool includeTargets) => null;
    /// <summary>По одному PID нельзя подтвердить экземпляр приложения.</summary>
    bool TryClose(int pid, TimeSpan grace) => false;
    /// <summary>Только штатное закрытие проверенного окна. Отказ или тайм-аут не разрешают завершить процесс.</summary>
    bool TryClose(ProcInfo expected, TimeSpan grace) => TryClose(expected.Pid, grace);
}

public sealed partial class SystemProcessControl : IProcessControl
{
    private readonly BackgroundActionGate _resourceActions = new();

    public BackgroundFocus? CreateBackgroundFocus(TimeProvider? clock = null) =>
        OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)
            ? new BackgroundFocus(ProcessPowerNative.ReviewBackground, ProcessPowerNative.OpenBackground, clock, _resourceActions) : null;

    public WorkingSetTrim? CreateWorkingSetTrim(TimeProvider? clock = null) =>
        OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)
            ? new WorkingSetTrim(ProcessPowerNative.ReviewBackground, ProcessPowerNative.OpenWorkingSetTrim, _resourceActions, clock) : null;

    public IReadOnlyList<ProcInfo> List()
    {
        var result = new List<ProcInfo>();
        using var self = Process.GetCurrentProcess();
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                var prio = p.PriorityClass switch
                {
                    ProcessPriorityClass.Idle => ProcPriority.Idle,
                    ProcessPriorityClass.BelowNormal => ProcPriority.BelowNormal,
                    ProcessPriorityClass.Normal => ProcPriority.Normal,
                    ProcessPriorityClass.AboveNormal => ProcPriority.AboveNormal,
                    ProcessPriorityClass.High => ProcPriority.High,
                    _ => ProcPriority.Other,
                };
                string name = p.ProcessName;
                long? started = null;
                bool window = false;
                try
                {
                    bool visible = p.MainWindowHandle != IntPtr.Zero;
                    if (visible && p.SessionId != 0 && p.SessionId == self.SessionId)
                    {
                        started = p.StartTime.ToUniversalTime().Ticks;
                        window = visible;
                    }
                }
                catch { /* Нет данных для изменения процесса, но он по-прежнему виден мониторингу. */ }
                result.Add(new ProcInfo(p.Id, name, p.WorkingSet64, prio, window)
                {
                    StartedAtUtcTicks = started,
                });
            }
            catch { /* системный процесс или уже завершился */ }
            finally { p.Dispose(); }
        }
        return result;
    }

    public GameCpuSnapshot? ReadGameCpu(Func<string, bool> isGame, bool includeTargets) =>
        OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)
            ? ProcessPowerNative.ReadGameCpu(isGame, includeTargets) : null;

    public bool TryClose(ProcInfo expected, TimeSpan grace)
    {
        if (!OperatingSystem.IsWindows() || !GamePrep.CanOffer(expected) || !expected.HasWindow ||
            expected.StartedAtUtcTicks is not { } start || grace < TimeSpan.Zero || grace.TotalMilliseconds > int.MaxValue)
            return false;

        try
        {
            using var self = Process.GetCurrentProcess();
            using var p = Process.GetProcessById(expected.Pid);
            if (p.HasExited || p.SessionId == 0 || p.SessionId != self.SessionId ||
                !string.Equals(p.ProcessName, expected.Name, StringComparison.OrdinalIgnoreCase) ||
                p.StartTime.ToUniversalTime().Ticks != start || p.MainWindowHandle == IntPtr.Zero)
                return false;

            // Приложение может ждать сохранения документа. Никогда не прерываем его принудительно.
            return p.CloseMainWindow() && p.WaitForExit(grace);
        }
        catch { return false; }
    }
}
