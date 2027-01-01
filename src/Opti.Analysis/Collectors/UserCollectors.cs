using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Opti.Core.Profile;
using Opti.Native;

namespace Opti.Analysis.Collectors;

public sealed class BackgroundCollector(
    Func<string, IEnumerable<(string Name, object? Value)>> readValues,
    Func<Environment.SpecialFolder, string> folderPath,
    Func<string, IEnumerable<string>> files,
    Func<Process[]> processes) : ICollector
{
    [SupportedOSPlatform("windows")]
    public BackgroundCollector() : this(WindowsValues,
        folder => Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify),
        Directory.EnumerateFiles, Process.GetProcesses) { }

    /// <summary>Automatic monitoring follow-up: local registry/process metadata, no redirected startup directories.</summary>
    [SupportedOSPlatform("windows")]
    public static BackgroundCollector CreateMonitoringOnly() => CreateMonitoringOnly(WindowsValues, Process.GetProcesses);

    internal static BackgroundCollector CreateMonitoringOnly(Func<string, IEnumerable<(string Name, object? Value)>> readValues,
        Func<Process[]> processes) => new(readValues, _ => "", _ => Array.Empty<string>(), processes) { CollectObservedWorkload = true };

    private bool CollectObservedWorkload { get; init; }

    public string Name => "Фоновые программы";

    private const string Explorer = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved";
    private static readonly (string RunKey, string ApprovedKey)[] RunKeys =
    {
        (@"HKCU\Software\Microsoft\Windows\CurrentVersion\Run", @"HKCU\" + Explorer + @"\Run"),
        (@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run", @"HKLM\" + Explorer + @"\Run"),
        (@"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run", @"HKLM\" + Explorer + @"\Run32"),
    };

    /// <summary>Процесс → название оверлея.</summary>
    public static readonly Dictionary<string, string> OverlayProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Discord"] = "Discord (оверлей, если включён)",
        ["steam"] = "Steam (оверлей)",
        ["RTSS"] = "RivaTuner Statistics Server",
        ["Overwolf"] = "Overwolf",
        ["NVIDIA Overlay"] = "NVIDIA App / GeForce Experience (оверлей)",
        ["RadeonSoftware"] = "AMD Software (оверлей)",
        ["GameBar"] = "Xbox Game Bar",
        ["Medal"] = "Medal.tv",
        ["Outplayed"] = "Outplayed",
        ["MSIAfterburner"] = "MSI Afterburner (через RTSS)",
    };

    /// <summary>Автозагрузка (Run, папки «Автозагрузка») с состоянием из StartupApproved — как во вкладке «Автозагрузка» Диспетчера задач.</summary>
    [SupportedOSPlatform("windows")]
    public static List<StartupItem> ReadStartupItems() => new BackgroundCollector().ReadStartup(null);

    private List<StartupItem> ReadStartup(SystemProfile? profile)
    {
        var list = new List<StartupItem>();
        bool partial = false;
        foreach (var (runKey, approvedKey) in RunKeys)
            AddBranch(runKey, approvedKey, () => readValues(runKey), folder: false);
        foreach (var (special, approvedKey) in new[]
                 {
                     (Environment.SpecialFolder.Startup, @"HKCU\" + Explorer + @"\StartupFolder"),
                     (Environment.SpecialFolder.CommonStartup, @"HKLM\" + Explorer + @"\StartupFolder"),
                 })
        {
            try
            {
                var path = folderPath(special);
                if (string.IsNullOrWhiteSpace(path)) continue;
                AddBranch(path, approvedKey, () => files(path)
                    .Select(file => (Name: Path.GetFileName(file), Value: (object?)file))
                    .Where(x => !x.Name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)), folder: true);
            }
            catch (Exception ex) when (ReadFailed(ex)) { partial = true; }
        }

        if (partial) profile?.CollectorErrors.Add("Автозагрузка: список неполный. Недоступные или неоднозначные записи пропущены. Проверьте их в Диспетчере задач.");
        return list;

        void AddBranch(string location, string approvedKey, Func<IEnumerable<(string Name, object? Value)>> entries, bool folder)
        {
            var commands = Unique(entries, out _, folder);
            if (commands.Count == 0) return;
            var approvals = Unique(() => readValues(approvedKey), out bool complete);
            foreach (var (name, value) in commands)
            {
                // Запись без флага включена по умолчанию только после успешного чтения всего раздела.
                bool? enabled = approvals.TryGetValue(name, out var flag) ? ParseFlag(flag) : complete ? true : null;
                var label = folder ? Path.GetFileNameWithoutExtension(name) : name;
                if (enabled is null || value is not string command || string.IsNullOrWhiteSpace(command)
                    || string.IsNullOrWhiteSpace(label) || label != label.Trim() || name.Contains('|') || name.Any(char.IsControl))
                {
                    partial = true;
                    continue;
                }
                list.Add(new StartupItem
                {
                    Name = label, Command = command, Location = location, Enabled = enabled.Value,
                    // Общесистемные записи видны, но не предлагаются для переключения от имени пользователя.
                    ApprovedKey = approvedKey.StartsWith(@"HKCU\", StringComparison.OrdinalIgnoreCase) ? approvedKey + "|" + name : null,
                });
            }
        }

        Dictionary<string, object?> Unique(Func<IEnumerable<(string Name, object? Value)>> read, out bool complete, bool folder = false)
        {
            var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            complete = true;
            try
            {
                foreach (var (name, value) in read())
                {
                    if (string.IsNullOrEmpty(name)) continue;
                    if (!result.TryAdd(name, value)) result[name] = null; // даже одинаковый регистр не гарантирован
                }
            }
            catch (DirectoryNotFoundException) when (folder && result.Count == 0) { /* папки ещё нет */ }
            catch (Exception ex) when (ReadFailed(ex)) { complete = false; partial = true; }
            return result;
        }
    }

    private static bool ReadFailed(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException;

    [SupportedOSPlatform("windows")]
    private static IEnumerable<(string Name, object? Value)> WindowsValues(string path)
    {
        var hive = path.StartsWith(@"HKCU\", StringComparison.OrdinalIgnoreCase) ? RegistryHive.CurrentUser : RegistryHive.LocalMachine;
        using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
        using var key = root.OpenSubKey(path[5..], writable: false);
        if (key is null) yield break;
        foreach (var name in key.GetValueNames())
        {
            object? value;
            try
            {
                value = key.GetValueKind(name) is RegistryValueKind.String or RegistryValueKind.ExpandString or RegistryValueKind.Binary
                    ? key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) : null;
            }
            catch (Exception ex) when (ReadFailed(ex)) { value = null; } // значение исчезло или недоступно, остальные читаем
            yield return (name, value);
        }
    }

    public void Collect(SystemProfile p)
    {
        p.Background.ObservedWorkload = null;
        p.Background.StartupItems.AddRange(ReadStartup(p));
        var observedAtUtc = DateTimeOffset.UtcNow;
        if (CollectObservedWorkload)
            p.Background.ObservedWorkload = new(observedAtUtc, WorkloadObservationCoverage.Unavailable, ObservedWorkloadClass.None);
        var procs = processes();
        try
        {
            var observation = CollectObservedWorkload ? new WorkloadNameObservation(procs.Length, observedAtUtc) : null;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var t0 = new Dictionary<int, (string Name, TimeSpan Cpu, long Ws)>();
            foreach (var pr in procs)
            {
                string? observedName = null;
                try
                {
                    var name = pr.ProcessName;
                    observedName = name;
                    names.Add(name);
                    t0[pr.Id] = (name, pr.TotalProcessorTime, pr.WorkingSet64);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
                finally { observation?.Observe(observedName); } // a name match alone never depends on successful CPU/memory access
            }
            if (observation is not null) p.Background.ObservedWorkload = observation.Snapshot();
            p.Background.RunningOverlays = OverlayProcesses.Where(kv => names.Contains(kv.Key)).Select(kv => kv.Value).ToList();
            p.Background.NetworkHeavyApps = Opti.Core.Network.NetworkApps.Match(names).ToList();
            p.Background.PeripheralApps = Opti.Core.Hardware.PeripheralApps.Match(names).ToList();

            // Загрузка CPU за 1 секунду
            if (t0.Count == 0) return;
            var sw = Stopwatch.StartNew();
            Thread.Sleep(1000);
            var elapsed = sw.Elapsed.TotalMilliseconds * Environment.ProcessorCount;
            var usage = new List<ProcessUsage>();
            foreach (var pr in procs)
            {
                try
                {
                    if (!t0.TryGetValue(pr.Id, out var a)) continue;
                    pr.Refresh();
                    var cpu = (pr.TotalProcessorTime - a.Cpu).TotalMilliseconds / elapsed * 100;
                    usage.Add(new ProcessUsage { Name = a.Name, Pid = pr.Id, WorkingSetMb = a.Ws / (1024 * 1024), CpuPercent = Math.Round(cpu, 1) });
                }
                catch { /* процесс завершился или нет доступа */ }
            }
            p.Background.HeavyProcesses = usage.Where(u => u.Name is not ("Idle" or "System") && (u.CpuPercent >= 2 || u.WorkingSetMb >= 500))
                .OrderByDescending(u => u.CpuPercent).ThenByDescending(u => u.WorkingSetMb).Take(15).ToList();
        }
        finally { foreach (var pr in procs) pr.Dispose(); }
    }

    // Поддерживаем только известные заголовки с необязательной меткой FILETIME.
    private static bool? ParseFlag(object? value) => value is byte[] { Length: 4 or 12 } b
        && b[1] == 0 && b[2] == 0 && b[3] == 0
        ? b[0] switch { 2 or 6 => true, 3 or 7 => false, _ => null } : null;

    public static bool IsEnabled(byte[]? flag) => flag is null || ParseFlag(flag) == true;
}

[SupportedOSPlatform("windows")]
public sealed class ObsCollector : ICollector
{
    private readonly string? _configDirOverride;
    /// <param name="configDirOverride">Папка настроек портативного OBS (из настроек Opti).</param>
    public ObsCollector(string? configDirOverride = null) => _configDirOverride = configDirOverride;
    public string Name => "OBS";

    public void Collect(SystemProfile p)
    {
        var installDir = Reg.Str(@"HKLM\SOFTWARE\OBS Studio", "") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "obs-studio");
        var exe = Path.Combine(installDir, "bin", "64bit", "obs64.exe");
        var configDir = !string.IsNullOrWhiteSpace(_configDirOverride) && Directory.Exists(_configDirOverride)
            ? _configDirOverride
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "obs-studio");
        // Портативный OBS: config лежит рядом с программой, exe — на уровень выше
        if (!File.Exists(exe) && _configDirOverride is not null)
        {
            var portableExe = Path.GetFullPath(Path.Combine(configDir, "..", "..", "bin", "64bit", "obs64.exe"));
            if (File.Exists(portableExe)) exe = portableExe;
        }
        if (!File.Exists(exe) && !Directory.Exists(configDir)) return;

        var obs = new ObsInfo
        {
            Installed = File.Exists(exe),
            ExePath = File.Exists(exe) ? exe : null,
            ConfigDir = Directory.Exists(configDir) ? configDir : null,
            Running = ObsKnownProcessGuard.BlocksSceneEdit(),
        };
        if (obs.ExePath is not null)
        {
            obs.RunsAsAdmin = new[]
            {
                Reg.Str(@"HKCU\Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers", obs.ExePath),
                Reg.Str(@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers", obs.ExePath),
            }.Any(v => v?.Split(' ').Contains("RUNASADMIN") == true);
            if (GraphicsSettingsCollector.ReadExePreferences().TryGetValue(obs.ExePath, out var pref)) obs.GpuPreference = pref;
        }

        ObsConfig.ReadSavedSceneCollections(obs);

        ObsConfig.ReadSelectedProfileConfiguration(configDir, obs);
        p.Obs = obs;
    }
}

/// <summary>Разбор конфигов OBS (без привязки к Windows — покрыт тестами).</summary>
public static class ObsConfig
{
    /// <summary>Bounded read-only collection inventory. Incomplete enumeration can retain
    /// a factual saved-source finding, but cannot confer authority to edit any scene.</summary>
    public static void ReadSavedSceneCollections(ObsInfo obs)
    {
        ObsSceneReview.Retire(obs);
        obs.SceneFilesWithDisplayCapture.Clear();
        obs.UsesDisplayCapture = false;
        if (obs.ConfigDir is not { } config || !Path.IsPathFullyQualified(config)) return;
        string? candidate = null;
        byte[]? candidateBytes = null;
        bool complete = true;
        try
        {
            var scenes = Path.GetFullPath(Path.Combine(config, "basic", "scenes"));
            if (!ObsSceneReview.OrdinaryPath(scenes, true)) return;
            var files = Directory.EnumerateFiles(scenes, "*.json").Take(ObsSceneReview.MaximumCollections + 1).ToArray();
            if (files.Length > ObsSceneReview.MaximumCollections) complete = false;
            int totalBytes = 0;
            foreach (var file in files.Take(ObsSceneReview.MaximumCollections))
            {
                int remaining = ObsSceneReview.MaximumTotalSceneBytes - totalBytes;
                if (remaining <= 0) { complete = false; break; }
                // Bound total allocated/read payload even if a file fails mid-read.
                var bytes = ObsSceneReview.ReadBoundedFile(file, remaining, out int charged);
                totalBytes += charged;
                if (!ObsSceneReview.TryInspect(ObsSceneReview.Decode(bytes), out bool display)) { complete = false; continue; }
                if (!display) continue;
                obs.SceneFilesWithDisplayCapture.Add(file);
                if (obs.SceneFilesWithDisplayCapture.Count == 1) { candidate = file; candidateBytes = bytes; }
                else { candidate = null; candidateBytes = null; }
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException) { complete = false; }
        obs.UsesDisplayCapture = obs.SceneFilesWithDisplayCapture.Count > 0;
        if (complete && candidate is not null) ObsSceneReview.Capture(obs, candidate, candidateBytes);
    }

    public static bool SceneHasDisplayCapture(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("sources", out var sources) && sources.ValueKind == JsonValueKind.Array &&
                   sources.EnumerateArray().Any(s => s.TryGetProperty("id", out var id) && id.GetString() == "monitor_capture");
        }
        catch (JsonException) { return false; }
    }

    public static Dictionary<string, Dictionary<string, string>> ParseIni(string text)
    {
        var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        var section = result[""] = new(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim().TrimStart('﻿');
            if (line.Length == 0 || line[0] is ';' or '#') continue;
            if (line[0] == '[' && line[^1] == ']') { section = result[line[1..^1]] = new(StringComparer.OrdinalIgnoreCase); continue; }
            int i = line.IndexOf('=');
            if (i > 0) section[line[..i].Trim()] = line[(i + 1)..].Trim();
        }
        return result;
    }

    public static string? FindCurrentProfileIni(string configDir) => FindCurrentProfileIni(configDir, canonicalUserSelection: false);

    private static string? FindCurrentProfileIni(string configDir, bool canonicalUserSelection)
    {
        foreach (var name in canonicalUserSelection ? new[] { "user.ini" } : new[] { "user.ini", "global.ini" })
        {
            var path = Path.Combine(configDir, name);
            if (!File.Exists(path)) continue;
            // Словарь ParseIni оставляет последнее значение. При двух указаниях профиля
            // нельзя выбирать одно из них или искать произвольный basic.ini в архиве.
            string? dir = null;
            bool basic = false, sawBasic = false;
            foreach (var raw in File.ReadLines(path))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line[0] is ';' or '#') continue;
                if (line[0] == '[')
                {
                    basic = line.Equals("[Basic]", StringComparison.OrdinalIgnoreCase);
                    if (canonicalUserSelection)
                    {
                        if (line[^1] != ']') return null;
                        if (line[1..^1].Trim().Equals("Basic", StringComparison.OrdinalIgnoreCase))
                        {
                            if (raw != "[Basic]" || sawBasic) return null;
                            sawBasic = true;
                        }
                    }
                    continue;
                }
                if (!basic) continue;
                int i = line.IndexOf('=');
                var key = i < 0 ? line : line[..i].Trim();
                if (!key.Equals("ProfileDir", StringComparison.OrdinalIgnoreCase)) continue;
                if (i < 0 || dir is not null) return null;
                dir = line[(i + 1)..].Trim();
                if (canonicalUserSelection && raw != "ProfileDir=" + dir) return null;
                if (dir.Length == 0 || dir.EndsWith('.') || dir.Any(char.IsControl) ||
                    dir.IndexOfAny(['\\', '/', ':', '"', '?', '*', '|', '<', '>']) >= 0) return null;
            }
            // Старый global.ini подходит только при отсутствии выбора в user.ini.
            if (dir is null) continue;
            var selected = Path.Combine(configDir, "basic", "profiles", dir, "basic.ini");
            return File.Exists(selected) ? selected : null;
        }
        return null;
    }

    /// <summary>Reads the same explicitly selected profile as the collector. No profile writes.</summary>
    public static void ReadSelectedProfileConfiguration(string configDir, ObsInfo obs)
    {
        obs.ConfiguredX264Recording = null;
        var profileIni = FindCurrentProfileIni(configDir);
        if (profileIni is null) return;
        string? explicitSelection = null;
        try { explicitSelection = FindCurrentProfileIni(configDir, canonicalUserSelection: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        var profileText = File.ReadAllText(profileIni);
        ReadReplayBuffer(profileText, obs);
        // Keep the new evidence unknown if the explicit selector changed while reading.
        // This is a saved-file snapshot, not proof of the current OBS output or continuous identity.
        try
        {
            if (string.Equals(profileIni, explicitSelection, StringComparison.Ordinal) &&
                string.Equals(profileIni, FindCurrentProfileIni(configDir, canonicalUserSelection: true), StringComparison.Ordinal))
                obs.ConfiguredX264Recording = ReadConfiguredX264Recording(profileText);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Read only explicit, unambiguous software encoder choices in the already selected basic.ini.
    /// No default, legacy mode, custom FFmpeg, arbitrary encoder names or live output state is inferred.</summary>
    public static ObsX264RecordingSelection? ReadConfiguredX264Recording(string basicIni)
    {
        if (basicIni.Length > 1_048_576 || basicIni.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
            return null;
        var relevant = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["Output"] = ["Mode"],
            ["SimpleOutput"] = ["RecQuality", "RecEncoder", "StreamEncoder"],
            ["AdvOut"] = ["RecType", "RecEncoder", "Encoder"],
        };
        var settings = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        string? section = null;
        using var reader = new StringReader(basicIni);
        bool firstLine = true;
        while (reader.ReadLine() is { } raw)
        {
            var line = firstLine ? raw.TrimStart('\uFEFF') : raw;
            firstLine = false;
            if (line.Contains('\uFEFF')) return null;
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed[0] is ';' or '#') continue;
            if (trimmed[0] == '[')
            {
                if (trimmed[^1] != ']') return null;
                section = trimmed[1..^1];
                var canonicalSection = relevant.Keys.FirstOrDefault(k => k.Equals(section.Trim(), StringComparison.OrdinalIgnoreCase));
                if (canonicalSection is not null &&
                    (line != "[" + canonicalSection + "]" || !settings.TryAdd(section, new(StringComparer.Ordinal)))) return null;
                continue;
            }
            if (section is null || !relevant.TryGetValue(section, out var keys)) continue;
            var separator = line.IndexOf('=');
            var key = separator < 0 ? line : line[..separator];
            var canonicalKey = keys.FirstOrDefault(k => k.Equals(key.Trim(), StringComparison.OrdinalIgnoreCase));
            if (canonicalKey is null) continue;
            // OBS's string lookup uses exact hash keys; its parser preserves value whitespace.
            // Admit only the canonical on-disk spellings that OBS itself writes.
            if (separator <= 0 || key != canonicalKey || !settings[section].TryAdd(key, line[(separator + 1)..])) return null;
        }
        // The mode and encoder are selected by different keys depending on recording quality.
        // Inherit only when the file explicitly selects the stream encoder.
        string? Get(string name, string key) => settings.GetValueOrDefault(name)?.GetValueOrDefault(key);
        return Get("Output", "Mode") switch
        {
            "Simple" => Get("SimpleOutput", "RecQuality") switch
            {
                "Stream" when Get("SimpleOutput", "StreamEncoder") is "x264" => ObsX264RecordingSelection.SimpleSharedWithStreaming,
                "Small" or "HQ" when Get("SimpleOutput", "RecEncoder") is "x264" => ObsX264RecordingSelection.SimpleDedicated,
                _ => null,
            },
            "Advanced" when Get("AdvOut", "RecType") is "Standard" => Get("AdvOut", "RecEncoder") switch
            {
                "obs_x264" => ObsX264RecordingSelection.AdvancedDedicated,
                "none" when Get("AdvOut", "Encoder") is "obs_x264" => ObsX264RecordingSelection.AdvancedSharedWithStreaming,
                _ => null,
            },
            _ => null,
        };
    }

    public static void ReadReplayBuffer(string basicIni, ObsInfo obs)
    {
        var ini = ParseIni(basicIni);
        bool advanced = ini.TryGetValue("Output", out var o) && o.GetValueOrDefault("Mode")?.Equals("Advanced", StringComparison.OrdinalIgnoreCase) == true;
        var sec = ini.GetValueOrDefault(advanced ? "AdvOut" : "SimpleOutput");
        if (sec is null) return;
        if (sec.TryGetValue("RecRB", out var rb)) obs.ReplayBufferEnabled = rb.Equals("true", StringComparison.OrdinalIgnoreCase);
        if (sec.TryGetValue("RecRBTime", out var t) && int.TryParse(t, out var sec2)) obs.ReplayBufferSeconds = sec2;
        if (sec.TryGetValue("RecRBSize", out var s) && int.TryParse(s, out var mb)) obs.ReplayBufferMaxMb = mb;
    }
}

[SupportedOSPlatform("windows")]
public sealed partial class NetworkCollector : ICollector
{
    public string Name => "Сеть";

    public void Collect(SystemProfile p)
    {
        p.NetSettings.WindowsConnectivityStatus = WindowsConnectivitySnapshotStatus.Unavailable;
        string script =
            "$pm = @{}; Get-NetAdapterPowerManagement -ErrorAction SilentlyContinue | ForEach-Object { $pm[$_.Name] = [string]$_.AllowComputerToTurnOffDevice };" +
            "$rss = @{}; Get-NetAdapterRss -ErrorAction SilentlyContinue | ForEach-Object { $rss[$_.Name] = [string]$_.Enabled };" +
            "$kw = @(" + EnergyKeywordsPs + "); $adv = @{};" +
            "Get-NetAdapterAdvancedProperty -ErrorAction SilentlyContinue | Where-Object { $kw -contains $_.RegistryKeyword } | ForEach-Object {" +
            " $v = [string]($_.RegistryValue | Select-Object -First 1); if ($v -ne '' -and $v -ne '0') { if (-not $adv.ContainsKey($_.Name)) { $adv[$_.Name] = @() }; $adv[$_.Name] += $_.RegistryKeyword } };" +
            WindowsConnectivitySnapshot.ConnectionProfileProjection +
            "$adapters = @(Get-NetAdapter -Physical -ErrorAction Stop | ForEach-Object { [pscustomobject]@{ Name=$_.Name; Desc=$_.InterfaceDescription; Status=[string]$_.Status;" +
            " Speed=$_.ReceiveLinkSpeed; Driver=$_.DriverVersionString; DriverDate=$_.DriverDate; Media=[string]$_.PhysicalMediaType; Pm=$pm[$_.Name];" +
            " Guid=[string]$_.InterfaceGuid; Index=$_.InterfaceIndex; Oper=$_.InterfaceOperationalStatus; Rss=$rss[$_.Name]; Eco=@($adv[$_.Name] | Where-Object { $_ }) } });" +
            "[pscustomobject]@{ Adapters=$adapters; NcsiBefore=$ncsiBefore; NcsiProfiles=$ncsiProfiles } | ConvertTo-Json -Compress -Depth 5";
        var r = ProcessRunner.Instance.RunPowerShell(script, TimeSpan.FromSeconds(30));
        if (!r.Ok) { p.CollectorErrors.Add("Get-NetAdapter: " + r.StdErr.Trim()); return; }
        if (string.IsNullOrWhiteSpace(r.StdOut)) return;
        using var doc = JsonDocument.Parse(r.StdOut);
        var connectivity = WindowsConnectivitySnapshot.Read(doc.RootElement);
        if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("Adapters", out var adapterRows) || adapterRows.ValueKind != JsonValueKind.Array) return;
        foreach (var e in adapterRows.EnumerateArray())
        {
            string? S(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var media = S("Media") ?? "";
            var adapter = new NetAdapterInfo
            {
                Name = S("Name") ?? "",
                Description = S("Desc"),
                Kind = media.Contains("802.11") ? NetAdapterKind.WiFi : media.Contains("802.3") ? NetAdapterKind.Ethernet : NetAdapterKind.Other,
                IsUp = string.Equals(S("Status"), "Up", StringComparison.OrdinalIgnoreCase),
                LinkSpeedMbps = e.TryGetProperty("Speed", out var sp) && sp.ValueKind == JsonValueKind.Number ? sp.GetInt64() / 1_000_000 : null,
                DriverVersion = S("Driver"),
                AllowComputerToTurnOff = S("Pm") switch { "Enabled" => true, "Disabled" => false, _ => null },
                InterfaceGuid = S("Guid") is { Length: > 0 } guid ? guid : null,
            };
            if (adapter.IsUp && Guid.TryParse(adapter.InterfaceGuid, out Guid interfaceId) &&
                connectivity.TryGetValue(interfaceId, out var levels))
            {
                adapter.WindowsIpv4Connectivity = levels.Ipv4;
                adapter.WindowsIpv6Connectivity = levels.Ipv6;
            }
            if (e.TryGetProperty("Eco", out var eco) && eco.ValueKind == JsonValueKind.Array)
                adapter.EnergySavingKeywords = eco.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).Distinct().ToList();
            adapter.NagleDisabled = ReadNagleDisabled(adapter.InterfaceGuid);
            adapter.RssEnabled = S("Rss") switch { "True" => true, "False" => false, _ => null };
            p.Network.Add(adapter);
        }

        p.NetSettings.WindowsConnectivityStatus = WindowsConnectivitySnapshotStatus.InventoryCaptured;
        CollectWifiQuality(p, WifiLinkQualityNative.Read);
        CollectSettings(p);
    }

    // Match the exact physical interface GUID. Never fall back to another adapter or to nearby networks.
    internal static void CollectWifiQuality(SystemProfile profile, Func<Guid, WifiLinkQuality?> read)
    {
        var candidates = profile.Network.Where(n => n.Kind == NetAdapterKind.WiFi && n.IsUp).ToArray();
        profile.NetSettings.WifiNeighbors.Clear(); // no location-sensitive neighbour scan
        foreach (var adapter in profile.Network.Where(n => n.Kind == NetAdapterKind.WiFi))
        {
            adapter.WifiBandGhz = null;
            adapter.WifiSignalPercent = null;
            adapter.WifiChannel = null;
            adapter.WifiRadioType = null;
        }
        if (candidates.Length > 16) return;
        foreach (var adapter in candidates)
        {
            if (!Guid.TryParse(adapter.InterfaceGuid, out Guid id) || id == Guid.Empty ||
                profile.Network.Count(n => Guid.TryParse(n.InterfaceGuid, out Guid other) && other == id) != 1) continue;
            if (read(id) is not { SignalPercent: >= 0 and <= 100 } observation ||
                !adapter.IsUp || adapter.Kind != NetAdapterKind.WiFi ||
                !Guid.TryParse(adapter.InterfaceGuid, out Guid after) || after != id ||
                !profile.Network.Contains(adapter) ||
                profile.Network.Count(n => Guid.TryParse(n.InterfaceGuid, out Guid other) && other == id) != 1) continue;
            adapter.WifiSignalPercent = observation.SignalPercent;
            adapter.WifiBandGhz = observation.BandGhz is 2.4 or 5 or 6 ? observation.BandGhz : null;
            adapter.WifiRadioType = observation.RadioType is "802.11a" or "802.11b" or "802.11g" or "802.11n" or "802.11ac" or "802.11ax" or "802.11be" ? observation.RadioType : null;
        }
    }

    /// <summary>Ключевые слова энергосберегающих функций сетевых драйверов (Intel, Realtek, Killer…).</summary>
    public static readonly string[] EnergyKeywords =
        { "*EEE", "EEE", "EEELinkAdvertisement", "AdvancedEEE", "EnableGreenEthernet", "PowerSavingMode", "AutoPowerSaveModeEnabled" };
    private static string EnergyKeywordsPs => string.Join(",", EnergyKeywords.Select(k => "'" + k + "'"));

    private const string TcpInterfaces = @"HKLM\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\";

    private static bool? ReadNagleDisabled(string? interfaceGuid)
    {
        if (string.IsNullOrEmpty(interfaceGuid)) return null;
        try
        {
            var key = TcpInterfaces + interfaceGuid;
            if (!Reg.KeyExists(key)) return null;
            return Reg.Int(key, "TcpAckFrequency") == 1 && Reg.Int(key, "TCPNoDelay") == 1;
        }
        catch { return null; }
    }

    private static void CollectSettings(SystemProfile p)
    {
        var s = p.NetSettings;
        try
        {
            s.ActiveVpnAdapters = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up
                            && n.NetworkInterfaceType != System.Net.NetworkInformation.NetworkInterfaceType.Loopback
                            && (n.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Ppp
                                || Opti.Core.Network.NetworkApps.LooksLikeVpn(n.Description, n.Name)))
                .Select(n => n.Description).Distinct().ToList();
        }
        catch (Exception ex) { p.CollectorErrors.Add("VPN-адаптеры: " + ex.Message); }

        const string inet = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Internet Settings";
        s.ProxyEnabled = Reg.Int(inet, "ProxyEnable") is { } pe ? pe != 0 : false;
        s.ProxyServer = s.ProxyEnabled == true ? Reg.Str(inet, "ProxyServer") : null;

        try
        {
            var r = ProcessRunner.Instance.RunPowerShell(
                "[string](Get-NetTCPSetting -SettingName Internet -ErrorAction SilentlyContinue | Select-Object -First 1).AutoTuningLevelLocal", TimeSpan.FromSeconds(20));
            if (r.Ok && r.StdOut.Trim() is { Length: > 0 } level) s.TcpAutoTuning = level;
        }
        catch { /* командлет есть не во всех редакциях */ }
    }

    public static int? ParseWifiSignal(string netshOutput)
    {
        var m = SignalRegex().Match(netshOutput);
        return m.Success && int.TryParse(m.Groups[1].Value, out var v) && v is >= 0 and <= 100 ? v : null;
    }

    public static string? ParseWifiRadio(string netshOutput)
    {
        var m = RadioRegex().Match(netshOutput);
        return m.Success ? m.Value.ToLowerInvariant() : null;
    }

    [GeneratedRegex(@":\s*(\d{1,3})\s*%")] private static partial Regex SignalRegex();
    [GeneratedRegex(@"802\.11[a-z]{1,2}", RegexOptions.IgnoreCase)] private static partial Regex RadioRegex();

    public static double? ParseWifiBand(string netshOutput)
    {
        var m = BandRegex().Match(netshOutput);
        return m.Success && double.TryParse(m.Groups[1].Value.Replace(',', '.'), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var ghz) && ghz is 2.4 or 5 or 6 ? ghz : null;
    }

    [GeneratedRegex(@":\s*(\d+(?:[.,]\d+)?)\s*(?:GHz|ГГц)", RegexOptions.IgnoreCase)] private static partial Regex BandRegex();
}
