using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Opti.Native;

public enum BackgroundFocusApp { Photos, Paint }

public readonly record struct BackgroundFocusOwner(string? UserSid, uint Session, bool? IsElevated)
{
    // WPF already runs elevated. Its token gives no authority over a different desktop user,
    // a different interactive session, or an elevated target, even if Windows grants a handle.
    public bool Permits(BackgroundFocusOwner target) =>
        Session != 0 && target.Session == Session && IsElevated is not null && target.IsElevated == false &&
        !string.IsNullOrWhiteSpace(UserSid) && string.Equals(UserSid, target.UserSid, StringComparison.Ordinal);
}

/// <summary>Не основание для записи само по себе: нужно повторно подтвердить этот снимок на дескрипторе.</summary>
public readonly record struct BackgroundFocusProcess(BackgroundFocusApp App, int ProcessId, long CreatedFileTime,
    uint SessionId, nint Window)
{
    public bool IsValid => Enum.IsDefined(App) && ProcessId > 0 && ProcessId != Environment.ProcessId &&
        CreatedFileTime > 0 && SessionId != 0 && Window != 0;

    // Только точные AUMID из примера Start Layout Microsoft Learn и их семейства пакетов.
    // Имя процесса, заголовок окна, путь и похожие строки не дают права на изменение.
    public static BackgroundFocusApp? Identify(string? family, string? aumid) => family switch
    {
        not null when family.Equals("Microsoft.Windows.Photos_8wekyb3d8bbwe", StringComparison.OrdinalIgnoreCase)
            && string.Equals(aumid, "Microsoft.Windows.Photos_8wekyb3d8bbwe!App", StringComparison.OrdinalIgnoreCase) => BackgroundFocusApp.Photos,
        not null when family.Equals("Microsoft.Paint_8wekyb3d8bbwe", StringComparison.OrdinalIgnoreCase)
            && string.Equals(aumid, "Microsoft.Paint_8wekyb3d8bbwe!App", StringComparison.OrdinalIgnoreCase) => BackgroundFocusApp.Paint,
        _ => null,
    };
}

public enum BackgroundEfficiency { Unknown, Exited, SystemManaged, EcoQoS, Other }
public readonly record struct BackgroundFocusRead(BackgroundEfficiency Efficiency, bool IsBackground)
{
    public static BackgroundEfficiency Interpret(uint version, uint controlMask, uint stateMask) =>
        (version, controlMask, stateMask) switch
        {
            (1, 0, 0) => BackgroundEfficiency.SystemManaged,
            (1, 1, 1) => BackgroundEfficiency.EcoQoS,
            (1, _, _) when (controlMask & ~5u) == 0 && (stateMask & ~controlMask) == 0 => BackgroundEfficiency.Other,
            _ => BackgroundEfficiency.Unknown,
        };
}

public enum BackgroundFocusWrite { Refused, Unconfirmed, Accepted }

/// <summary>Удерживает только один проверенный экземпляр. Другие флаги, приоритет и потоки недоступны.</summary>
public interface IBackgroundFocusTarget : IDisposable
{
    BackgroundFocusProcess Identity { get; }
    BackgroundFocusRead Read();
    BackgroundFocusWrite EnableFromSystemManaged();
    BackgroundFocusWrite RestoreSystemManaged();
}

/// <summary>
/// Режим эффективности процесса (EcoQoS, «Режим эффективности» в Диспетчере задач). В Windows 11 планировщик старается держать такие
/// процессы на энергоэффективных ядрах (на гибридных процессорах Intel) и не поднимает им частоту. Включается только для чужих
/// фоновых процессов, которые пользователь сам разрешил приглушать; игра и её защита не затрагиваются.
/// </summary>
[SupportedOSPlatform("windows")]
public static partial class ProcessPowerNative
{
    private const int ProcessPowerThrottling = 4;
    private const uint PROCESS_POWER_THROTTLING_CURRENT_VERSION = 1;
    private const uint PROCESS_POWER_THROTTLING_EXECUTION_SPEED = 0x1;
    private const uint PROCESS_SET_INFORMATION = 0x0200;

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_POWER_THROTTLING_STATE
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    // Разовый обзор обычных окон. Не берём права записи, пока конкретная строка не подтверждена.
    public static IReadOnlyList<BackgroundFocusProcess>? ReviewBackground()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return null;
        using var self = OpenFocusProcess(QueryLimited, false, Environment.ProcessId);
        if (!TryReadOwner(self, out var owner)) return null;
        var pids = CandidatePids();
        if (pids.Count == 0) return [];
        var windows = new List<(int Pid, nint Hwnd)>();
        const int maxWindows = 512;
        if (!EnumWindows((window, _) =>
        {
            if (windows.Count >= maxWindows) return false;
            if (TryWindowOwner(window, out var pid) && pids.Contains(pid) && IsTopLevelVisible(window))
                windows.Add((pid, window));
            return true;
        }, 0)) return null;

        var result = new List<BackgroundFocusProcess>();
        foreach (var (pid, window) in windows.DistinctBy(w => w.Pid))
        {
            if (!IsBackgroundWindow(window, pid)) continue;
            using var handle = OpenFocusProcess(QueryLimited | Synchronize, false, pid);
            if (Inspect(handle, owner, window) is { } candidate && candidate.ProcessId == pid &&
                ReadEfficiency(handle) == BackgroundEfficiency.SystemManaged)
                result.Add(candidate);
        }
        return result;
    }

    /// <summary>Только для выбранного снимка. Нет открытия по имени и нет запасного доступа.</summary>
    public static IBackgroundFocusTarget? OpenBackground(BackgroundFocusProcess expected)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) || !expected.IsValid ||
            !IsBackgroundWindow(expected.Window, expected.ProcessId) || !CandidatePids().Contains(expected.ProcessId)) return null;
        using var self = OpenFocusProcess(QueryLimited, false, Environment.ProcessId);
        if (!TryReadOwner(self, out var owner)) return null;
        using var query = OpenFocusProcess(QueryLimited | Synchronize, false, expected.ProcessId);
        if (Inspect(query, owner, expected.Window) != expected || ReadEfficiency(query) != BackgroundEfficiency.SystemManaged)
            return null;

        var handle = OpenFocusProcess(QueryLimited | Synchronize | PROCESS_SET_INFORMATION, false, expected.ProcessId);
        try
        {
            if (Inspect(handle, owner, expected.Window) == expected &&
                IsBackgroundWindow(expected.Window, expected.ProcessId) &&
                ReadEfficiency(handle) == BackgroundEfficiency.SystemManaged)
            {
                var target = new CheckedFocusTarget(handle, owner, expected);
                handle = null!; // Владение передано: возврат не открывает PID заново.
                return target;
            }
            return null;
        }
        finally { handle?.Dispose(); }
    }

    private static HashSet<int> CandidatePids()
    {
        // Предфильтр только для уменьшения числа открываемых дескрипторов. Ошибка/переименование не дают прав.
        var pids = new HashSet<int>();
        foreach (var name in new[] { "mspaint", "Microsoft.Photos", "Photos" })
            foreach (var p in Process.GetProcessesByName(name))
                using (p) if (p.Id > 0 && p.Id != Environment.ProcessId) pids.Add(p.Id);
        return pids;
    }

    private sealed class CheckedFocusTarget(SafeProcessHandle handle, BackgroundFocusOwner owner, BackgroundFocusProcess identity) : IBackgroundFocusTarget, IHeldBackgroundCpuSource
    {
        private bool _enableAttempted, _canRestore;
        private HeldCpuReadScope? _cpuReadScope;
        public BackgroundFocusProcess Identity { get; } = identity;
        public HeldBackgroundCpuSample? ReadHeldCpu(ForegroundGame expectedGame, BackgroundEfficiency expectedPolicy) =>
            LazyInitializer.EnsureInitialized(ref _cpuReadScope).TryRead(stamp =>
                ReadHeldCpuEvidence(handle, owner, Identity, expectedGame, expectedPolicy, stamp));
        public BackgroundFocusRead Read()
        {
            if (Lifecycle(handle) is not { } live) return default;
            if (!live) return new(BackgroundEfficiency.Exited, false);
            return Inspect(handle, owner, Identity.Window) == Identity
                ? new(ReadEfficiency(handle), IsBackgroundWindow(Identity.Window, Identity.ProcessId)) : default;
        }

        public BackgroundFocusWrite EnableFromSystemManaged()
        {
            if (_enableAttempted || Read() is not { Efficiency: BackgroundEfficiency.SystemManaged, IsBackground: true })
                return BackgroundFocusWrite.Refused;
            _enableAttempted = true;
            _canRestore = SetFocusPolicy(handle, PROCESS_POWER_THROTTLING_EXECUTION_SPEED);
            return _canRestore ? BackgroundFocusWrite.Accepted : BackgroundFocusWrite.Unconfirmed;
        }

        public BackgroundFocusWrite RestoreSystemManaged()
        {
            if (!_canRestore || Read().Efficiency != BackgroundEfficiency.EcoQoS) return BackgroundFocusWrite.Refused;
            _canRestore = false; // Если вызов начат, повторно не записываем даже при неизвестном результате.
            return SetFocusPolicy(handle, 0) ? BackgroundFocusWrite.Accepted : BackgroundFocusWrite.Unconfirmed;
        }

        public void Dispose() => handle.Dispose();
    }

    private const uint QueryLimited = 0x1000, Synchronize = 0x00100000, TokenQuery = 0x0008;
    private const int TokenUser = 1, TokenSessionId = 12, TokenElevation = 20;
    private const int ProcessProtectionLevelInfo = 7;
    private const uint ProtectionLevelNone = 0xFFFFFFFE;
    private static readonly int PolicyBytes = Marshal.SizeOf<PROCESS_POWER_THROTTLING_STATE>();

    private static BackgroundFocusProcess? Inspect(SafeProcessHandle handle, BackgroundFocusOwner owner, nint window)
    {
        if (Lifecycle(handle) != true) return null;
        var family = new StringBuilder(256);
        var aumid = new StringBuilder(256);
        int familySize = family.Capacity, appSize = aumid.Capacity;
        var pid = GetProcessId(handle);
        if (pid <= 0 || pid == Environment.ProcessId || !GetProcessTimes(handle, out long created, out _, out _, out _) ||
            created <= 0 || GetPackageFamilyName(handle, ref familySize, family) != 0 ||
            GetApplicationUserModelId(handle, ref appSize, aumid) != 0 ||
            BackgroundFocusProcess.Identify(family.ToString(), aumid.ToString()) is not { } app ||
            !IsProcessCritical(handle, out var critical) || critical ||
            !GetFocusProtection(handle, ProcessProtectionLevelInfo, out var protection, sizeof(uint)) ||
            protection != ProtectionLevelNone || !TryReadOwner(handle, out var actual) || !owner.Permits(actual) ||
            Lifecycle(handle) != true) return null;
        return new(app, pid, created, actual.Session, window);
    }

    private static bool TryReadOwner(SafeProcessHandle handle, out BackgroundFocusOwner owner)
    {
        owner = default;
        if (handle.IsInvalid || !OpenProcessToken(handle, TokenQuery, out var token)) return false;
        using (token)
        {
            if (!GetTokenNumber(token, TokenSessionId, out var session, sizeof(uint), out var sessionBytes) ||
                sessionBytes != sizeof(uint) || session == 0 ||
                !GetTokenNumber(token, TokenElevation, out var elevated, sizeof(uint), out var elevationBytes) ||
                elevationBytes != sizeof(uint) || elevated > 1) return false;

            GetTokenData(token, TokenUser, 0, 0, out var bytes);
            if (bytes < IntPtr.Size || bytes > 1024) return false;
            var buffer = Marshal.AllocHGlobal(bytes);
            try
            {
                if (!GetTokenData(token, TokenUser, buffer, bytes, out var read) || read < IntPtr.Size || read > bytes)
                    return false;
                var sid = Marshal.ReadIntPtr(buffer);
                if (sid == 0) return false;
                owner = new(new SecurityIdentifier(sid).Value, session, elevated != 0);
                return true;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
    }

    private static bool? Lifecycle(SafeProcessHandle handle) => handle.IsClosed || handle.IsInvalid ? null
        : WaitForSingleObject(handle, 0) switch { 0 => false, 258 => true, _ => null };

    private static BackgroundEfficiency ReadEfficiency(SafeProcessHandle handle)
    {
        var state = new PROCESS_POWER_THROTTLING_STATE { Version = PROCESS_POWER_THROTTLING_CURRENT_VERSION };
        return GetFocusPolicy(handle, ProcessPowerThrottling, ref state, PolicyBytes)
            ? BackgroundFocusRead.Interpret(state.Version, state.ControlMask, state.StateMask) : BackgroundEfficiency.Unknown;
    }

    private static bool SetFocusPolicy(SafeProcessHandle handle, uint mask)
    {
        // Ноль в обоих полях — вернуть выбор Windows. 1/0 означало бы принудительный HighQoS.
        var state = new PROCESS_POWER_THROTTLING_STATE
            { Version = PROCESS_POWER_THROTTLING_CURRENT_VERSION, ControlMask = mask, StateMask = mask };
        return SetFocusInformation(handle, ProcessPowerThrottling, ref state, PolicyBytes);
    }

    private static bool IsTopLevelVisible(nint window) =>
        IsWindowVisible(window) && GetWindow(window, 4 /* GW_OWNER */) == 0;

    private static bool TryWindowOwner(nint window, out int pid) =>
        GetWindowThreadProcessId(window, out pid) != 0 && pid > 0;

    private static bool IsBackgroundWindow(nint window, int pid)
    {
        if (!IsTopLevelVisible(window) || !TryWindowOwner(window, out var owner) || owner != pid) return false;
        var foreground = GetForegroundWindow();
        return foreground != 0 && TryWindowOwner(foreground, out var active) && active != pid &&
            TryWindowOwner(GetAncestor(foreground, 3 /* GA_ROOTOWNER */), out var root) && root != pid;
    }

    [DllImport("kernel32.dll", EntryPoint = "OpenProcess", SetLastError = true)]
    private static extern SafeProcessHandle OpenFocusProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] private static extern int GetProcessId(SafeProcessHandle process);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(SafeProcessHandle process, uint millis);
    [DllImport("kernel32.dll")] private static extern bool GetProcessTimes(SafeProcessHandle process, out long created,
        out long exited, out long kernel, out long user);
    [DllImport("kernel32.dll")]
    private static extern bool IsProcessCritical(SafeProcessHandle process, [MarshalAs(UnmanagedType.Bool)] out bool critical);
    [DllImport("kernel32.dll", EntryPoint = "GetProcessInformation")]
    private static extern bool GetFocusPolicy(SafeProcessHandle process, int infoClass, ref PROCESS_POWER_THROTTLING_STATE state, int size);
    [DllImport("kernel32.dll", EntryPoint = "GetProcessInformation")]
    private static extern bool GetFocusProtection(SafeProcessHandle process, int infoClass, out uint protection, int size);
    [DllImport("kernel32.dll", EntryPoint = "SetProcessInformation")]
    private static extern bool SetFocusInformation(SafeProcessHandle process, int infoClass, ref PROCESS_POWER_THROTTLING_STATE state, int size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackageFamilyName(SafeProcessHandle process, ref int length, StringBuilder family);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetApplicationUserModelId(SafeProcessHandle process, ref int length, StringBuilder modelId);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint rights, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", EntryPoint = "GetTokenInformation", SetLastError = true)]
    private static extern bool GetTokenData(SafeAccessTokenHandle token, int kind, nint buffer, int bytes, out int written);
    [DllImport("advapi32.dll", EntryPoint = "GetTokenInformation", SetLastError = true)]
    private static extern bool GetTokenNumber(SafeAccessTokenHandle token, int kind, out uint number, int bytes, out int written);

    private delegate bool EnumWindowCallback(nint window, nint unused);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowCallback callback, nint unused);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint flags);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out int pid);
}
