namespace Opti.Workflow.Game;

/// <summary>Программа или группа процессов с одним именем (chrome ×58) в списке «Перед игрой».</summary>
public sealed record AppGroup(string Name, int Count, long Bytes, IReadOnlyList<int> Pids);

public sealed record CloseResult(int Closed, int Failed, long FreedBytes);

/// <summary>
/// «Перед игрой»: показывает, что занимает память в фоне, и по выбору пользователя закрывает.
/// Системные, защитные и драйверные процессы не показываются и не закрываются никогда.
/// «Очистка оперативной памяти» утилитами — миф: Windows и так освобождает память по требованию, поэтому здесь только закрытие программ.
/// </summary>
public sealed class GamePrep
{
    private readonly IProcessControl _procs;
    private IReadOnlyList<ProcInfo>? _reviewed;
    public GamePrep(IProcessControl procs) => _procs = procs;

    /// <summary>Не показываем и не трогаем: система, оболочка, защита, драйверы, сам Opti, средства разработки и сами игры.</summary>
    public static readonly HashSet<string> Protected = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "Registry", "Memory Compression", "smss", "csrss", "wininit", "winlogon", "services", "lsass", "lsm", "svchost", "dwm", "fontdrvhost",
        "explorer", "sihost", "taskhostw", "ctfmon", "RuntimeBroker", "ShellExperienceHost", "StartMenuExperienceHost", "SearchHost", "SearchApp", "TextInputHost",
        "audiodg", "spoolsv", "dllhost", "conhost", "WmiPrvSE", "MsMpEng", "NisSrv", "SecurityHealthService", "SecurityHealthSystray", "MpDefenderCoreService",
        "Opti", "Opti.Dev", "opti-cli", "dotnet", "cmd", "powershell", "pwsh", "WindowsTerminal", "Taskmgr",
        "nvcontainer", "NVDisplay.Container", "NVIDIA Web Helper", "RadeonSoftware", "AMDRSServ", "cncmd", "igfxEM", "igfxCUIService", "RtkAudUService64", "RtkNGUI64",
        "GTA5", "GTAV", "altv", "Majestic", "RockstarService",
        // Голос и общая кнопка PTT/mute, аудио, захват, клиенты игр и защита.
        "Discord", "DiscordCanary", "DiscordPTB", "DiscordDevelopment", "DiscordHookHelper", "DiscordHookHelper64",
        "VoiceMeeter", "VoiceMeeterBanana", "VoiceMeeterPotato", "VoiceModDesktop", "SteelSeriesGG", "RazerAppEngine",
        "GameBar", "GameBarFTServer", "GameBarPresenceWriter", "Streamlabs OBS", "NVIDIA Share", "NVIDIA Overlay",
        "steam", "steamwebhelper", "SteamService", "EpicWebHelper", "EpicGamesLauncher", "Battle.net", "Agent",
        "GalaxyClient", "Origin", "EADesktop", "Ubisoft Game Launcher", "upc", "RiotClientUx", "RiotClientServices",
        "Launcher", "LauncherPatcher", "Rockstar Games Launcher", "SocialClubHelper", "MajesticLauncher",
        "BEService", "BEService_x64", "EasyAntiCheat", "EasyAntiCheat_EOS", "vgc", "vgtray", "FACEITService",
        "obs64", "obs32", "msedgewebview2", "SecHealthUI", "SecurityHealthHost", "ApplicationFrameHost", "SystemSettings",
    };

    internal static bool CanOffer(ProcInfo p) =>
        p.Pid > 0 && p.Pid != Environment.ProcessId && !string.IsNullOrWhiteSpace(p.Name) &&
        !Protected.Contains(p.Name) && !BackgroundThrottler.KnownGames.Contains(p.Name, StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<AppGroup> Scan(int top = 20, long minBytes = 40L * 1024 * 1024)
    {
        _reviewed = Array.Empty<ProcInfo>();
        var apps = _procs.List().Where(CanOffer).ToList();
        var groups = apps.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Any(p => p.HasWindow))
            .Select(g => new AppGroup(g.Key, g.Count(), g.Sum(x => x.WorkingSetBytes), g.Select(x => x.Pid).ToList()))
            .Where(g => g.Bytes >= minBytes)
            .OrderByDescending(g => g.Bytes)
            .Take(top)
            .ToList();

        // Рабочие процессы входят в общий расход памяти, но закрывать можно только показанные окна.
        var shown = groups.Select(g => g.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _reviewed = apps.Where(p => p.HasWindow && shown.Contains(p.Name)).ToArray();
        return groups;
    }

    /// <summary>Просим закрыться только те экземпляры, которые были показаны до подтверждения.</summary>
    public CloseResult Close(IEnumerable<string> names, TimeSpan? grace = null)
    {
        var wanted = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (wanted.Count == 0 || _reviewed is { Count: 0 }) return new CloseResult(0, 0, 0);
        // Интерфейс всегда вызывает Scan. Для прямого вызова по именам сверяем два снимка.
        var reviewed = _reviewed ?? _procs.List();
        _reviewed = Array.Empty<ProcInfo>();
        var current = _procs.List();
        int closed = 0, failed = 0;
        long freed = 0;
        foreach (var app in reviewed.Where(p => p.HasWindow && CanOffer(p) && wanted.Contains(p.Name)))
        {
            var live = current.FirstOrDefault(p => p.Pid == app.Pid);
            if (live is null || !live.HasWindow || !app.SameInstance(live) ||
                !_procs.TryClose(live, grace ?? TimeSpan.FromSeconds(3)))
            {
                failed++;
                continue;
            }

            closed++;
            freed += live.WorkingSetBytes;
        }
        return new CloseResult(closed, failed, freed);
    }
}
