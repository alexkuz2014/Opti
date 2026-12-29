using System.Text.Json;
using Opti.Core.Json;
using Opti.Core.Strategy;
using Opti.Fixes.Backends;

namespace Opti.Workflow;

/// <summary>Настройки программы (C:\ProgramData\Opti\settings.json).</summary>
public sealed class OptiSettings
{
    public UserGoal DefaultGoal { get; set; } = UserGoal.Smoothness;
    /// <summary>Исправления, которые никогда не предлагать.</summary>
    public List<string> ExcludedFixIds { get; set; } = new();
    /// <summary>Свой путь к папке конфигурации OBS (если OBS портативный).</summary>
    public string? ObsConfigDir { get; set; }
    public int MeasureRuns { get; set; } = 3;
    public int MeasureDurationSec { get; set; } = 60;
    public int MeasureWarmupSec { get; set; } = 10;
    /// <summary>Длительность прогона синтетического теста: сцена одинаковая, поэтому хватает 30 секунд.</summary>
    public int SyntheticDurationSec { get; set; } = 30;
    /// <summary>Путь к PresentMon.exe. Если пусто — ищется рядом с программой.</summary>
    public string? PresentMonPath { get; set; }
    private const string DefaultNetworkTarget = "1.1.1.1";
    public string NetworkTarget { get; set; } = DefaultNetworkTarget;
    /// <summary>Сетевые пробы анализа включаются только явным выбором.</summary>
    public bool NetworkCheckInAnalysis { get; set; }
    /// <summary>Откатывать изменения, если замер не показал улучшения (принцип 2 ТЗ). Иначе — только пометка.</summary>
    public bool RollbackWhenNoEffect { get; set; }
    /// <summary>Проверять наличие новой версии на GitHub (только уведомление, ничего не скачивается).</summary>
    public bool CheckForUpdates { get; set; } = true;
    /// <summary>Пассивные счётчики только пока пользователь открыл Opti. Не автозапуск Windows.</summary>
    public bool StartupPassiveObservation { get; set; } = true;
    /// <summary>Отдельное согласие на измеряемый EcoQoS. Старый флаг ThrottleBackground не переносится.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("gameCpuEcoQoS")]
    public bool ThrottleBackground { get; set; }
    /// <summary>Старый флаг не является согласием на установку драйверов. Не читаем и не сохраняем его.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool MaxIncludeDrivers { get => false; set { } }
    /// <summary>Программы, отмеченные в «Перед игрой» в прошлый раз.</summary>
    public List<string> PrepareCloseList { get; set; } = new();

    public static OptiSettings Load(string? path = null)
    {
        try
        {
            // Открытый читатель видит прежний снимок, но не блокирует атомарную замену в Windows.
            using var file = File.Open(path ?? OptiPaths.SettingsPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var reader = new StreamReader(file);
            var settings = OptiJson.Deserialize<OptiSettings>(reader.ReadToEnd());
            // Явный null в JSON перезаписывает значения из инициализаторов.
            settings.ExcludedFixIds ??= new();
            settings.PrepareCloseList ??= new();
            if (settings.NetworkTarget is null)
            {
                // Раньше null исключал сетевые проверки из анализа. Не включаем их при восстановлении адреса.
                settings.NetworkTarget = DefaultNetworkTarget;
                settings.NetworkCheckInAnalysis = false;
            }
            return settings;
        }
        catch { return new(); }
    }

    public void Save(string? path = null)
    {
        path = Path.GetFullPath(path ?? OptiPaths.SettingsPath);
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, $".settings-{Guid.NewGuid():N}.tmp");
        var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (file)
            {
                JsonSerializer.Serialize(file, this, OptiJson.Options);
                file.Flush(flushToDisk: true);
            }

            // Не перезаписываем исходный файл на месте, даже если замена не поддерживается.
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
        }
        catch
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* сохраняем исходную ошибку */ }
            throw;
        }
    }
}
