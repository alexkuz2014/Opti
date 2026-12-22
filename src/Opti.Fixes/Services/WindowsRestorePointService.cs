using System.Management;
using System.Runtime.Versioning;
using Opti.Core.Fixes;

namespace Opti.Fixes.Services;

/// <summary>SequenceNumber — ключ SystemRestore. Ни число точек, ни последняя запись не указывают, кто их создал.</summary>
public static class RestorePointEvidence
{
    public static bool Confirms(string requested, IReadOnlyDictionary<uint, string?> before, IReadOnlyDictionary<uint, string?> after) =>
        Compare(requested, before, after) == Observation.Confirmed;

    internal enum Observation { NotVisible, Confirmed, Ambiguous }

    internal static Observation Compare(string requested, IReadOnlyDictionary<uint, string?> before,
        IReadOnlyDictionary<uint, string?> after)
    {
        if (string.IsNullOrWhiteSpace(requested) || before.Values.Contains(requested, StringComparer.Ordinal))
            return Observation.Ambiguous;

        // В журнал попадает только описание. Оно должно однозначно указывать на одну новую запись.
        bool found = false;
        foreach (var (sequence, description) in after)
        {
            if (!string.Equals(description, requested, StringComparison.Ordinal)) continue;
            if (found || before.ContainsKey(sequence)) return Observation.Ambiguous;
            found = true;
        }
        return found ? Observation.Confirmed : Observation.NotVisible;
    }
}

/// <summary>Возвращает только описание подтверждённой новой точки, пригодное для поиска в Windows.</summary>
public sealed class WindowsRestorePointService(
    Func<IReadOnlyDictionary<uint, string?>> readPoints, Func<string, uint?> requestPoint) : IRestorePointService
{
    [SupportedOSPlatform("windows")]
    public WindowsRestorePointService() : this(Wmi.ReadPoints, Wmi.RequestPoint) { }

    public string? TryCreate(string description, out string? error)
    {
        error = null;
        var stage = "Не удалось прочитать список точек восстановления до запроса. Создание не запрашивалось";
        try
        {
            var before = new Dictionary<uint, string?>(readPoints());
            // Оставляем в MAX_DESC_W место под уникальную метку даже при повторном применении той же сессии.
            var label = description[..Math.Min(description.Length, 200)];
            var requested = label + " #" + Guid.NewGuid().ToString("N")[..16];
            stage = "Не удалось запросить точку восстановления";
            var rc = requestPoint(requested);
            if (rc != 0)
            {
                error = rc switch
                {
                    null => "Создание точки восстановления не подтверждено: Windows не вернула код результата.",
                    1058 or 0x80070422 => "Служба Windows отключена. Точка восстановления не создана. Проверьте «Защиту системы».",
                    _ => $"Windows вернула ошибку при создании точки восстановления (код {rc}).",
                };
                return null;
            }

            // S_OK возвращается и при пропуске. Если запись появилась не сразу, повторяем только чтение.
            stage = "Не удалось подтвердить создание точки восстановления";
            var observation = RestorePointEvidence.Compare(requested, before, readPoints());
            if (observation == RestorePointEvidence.Observation.NotVisible)
            {
                Thread.Sleep(500);
                observation = RestorePointEvidence.Compare(requested, before, readPoints());
            }
            if (observation == RestorePointEvidence.Observation.Confirmed) return requested;
            if (observation == RestorePointEvidence.Observation.Ambiguous)
            {
                error = "Новая точка восстановления не подтверждена: описание не указывает однозначно на одну новую запись.";
                return null;
            }
            error = "Новая точка восстановления не подтверждена. Windows может пропустить создание, если за последние 24 часа уже была создана точка.";
        }
        catch (Exception ex)
        {
            error = $"{stage}: {ex.Message}";
        }
        return null;
    }

    [SupportedOSPlatform("windows")]
    private static class Wmi
    {
        private static ManagementClass SystemRestore() =>
            new(new ManagementScope(@"\\.\root\default"), new ManagementPath("SystemRestore"), null);

        public static IReadOnlyDictionary<uint, string?> ReadPoints()
        {
            using var cls = SystemRestore();
            using var points = cls.GetInstances(new System.Management.EnumerationOptions
            {
                ReturnImmediately = true,
                Rewindable = false,
                Timeout = TimeSpan.FromSeconds(10),
            });
            var snapshot = new Dictionary<uint, string?>();
            foreach (ManagementObject point in points)
            {
                using (point)
                {
                    if (point["SequenceNumber"] is not uint id || !snapshot.TryAdd(id, point["Description"] as string))
                        throw new InvalidDataException("Windows вернула некорректный номер точки восстановления.");
                }
            }
            return snapshot;
        }

        public static uint? RequestPoint(string description)
        {
            const int MODIFY_SETTINGS = 12, BEGIN_SYSTEM_CHANGE = 100;
            using var cls = SystemRestore();
            using var inParams = cls.GetMethodParameters("CreateRestorePoint");
            inParams["Description"] = description;
            inParams["RestorePointType"] = MODIFY_SETTINGS;
            inParams["EventType"] = BEGIN_SYSTEM_CHANGE;
            using var outParams = cls.InvokeMethod("CreateRestorePoint", inParams, null);
            return outParams?["ReturnValue"] as uint?;
        }
    }
}
