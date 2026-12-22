using System.Runtime.Versioning;
using Opti.Core.Fixes;

namespace Opti.Fixes.Backends;

public static class OptiPaths
{
    /// <summary>
    /// C:\ProgramData\Opti. Переменная окружения OPTI_DATA_DIR переопределяет путь
    /// (портативный режим и тесты).
    /// </summary>
    public static string DataDir =>
        Environment.GetEnvironmentVariable("OPTI_DATA_DIR") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Opti");
    public static string JournalPath => Path.Combine(DataDir, "journal.db");
    public static string BackupDir => Path.Combine(DataDir, "backups");
    public static string ReportsDir => Path.Combine(DataDir, "reports");
    public static string SessionsDir => Path.Combine(DataDir, "sessions");
    public static string SettingsPath => Path.Combine(DataDir, "settings.json");
    public static string LogsDir => Path.Combine(DataDir, "logs");

    /// <summary>Папка данных версии 1.0.0-beta (программа тогда называлась GameTune).</summary>
    public static string LegacyDataDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "GameTune");

    /// <summary>Копирует закрытый журнал GameTune и связанные данные, сохраняя исходную папку.</summary>
    public static string? MigrateLegacyData()
    {
        try
        {
            if (Environment.GetEnvironmentVariable("OPTI_DATA_DIR") is { Length: > 0 }) return null;
            return LegacyStateImport.CopyIfNeeded(LegacyDataDir, DataDir)
                ? "Данные GameTune скопированы в Opti. Исходная папка осталась на месте."
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Do not open a new empty journal after a failed copy; that would hide the legacy history on retry.
            throw new InvalidOperationException("Не удалось импортировать данные GameTune: " + ex.Message, ex);
        }
    }
}

[SupportedOSPlatform("windows")]
public static class WindowsBackends
{
    public static BackendRegistry Create(string? backupDir = null) => new(new IStateBackend[]
    {
        new WindowsRegistryBackend(),
        new WindowsBcdBackend(),
        new WindowsPowerBackend(),
        new WindowsDisplayBackend(),
        new WindowsNetAdapterBackend(),
        new FileBackend(backupDir ?? OptiPaths.BackupDir),
    });
}
