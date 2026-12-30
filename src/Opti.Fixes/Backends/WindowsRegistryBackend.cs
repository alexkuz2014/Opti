using System.Globalization;
using System.Runtime.Versioning;
using Opti.Core.Fixes;
using Microsoft.Win32;
using Opti.Native;

namespace Opti.Fixes.Backends;

/// <summary>Реестр Windows (64-битное представление). Target: «HKLM\path|ValueName».</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsRegistryBackend : IStateBackend
{
    public ChangeType Type => ChangeType.Registry;

    public StateValue Read(string target)
    {
        var (keyPath, name) = Targets.Split2(target);
        // Match only the fixed Game Mode value used by the catalog. Collector,
        // apply preflight, readback and rollback share one typed read.
        if (IsGameModePreferenceTarget(keyPath, name))
            return ConfirmGameModePreference(WindowsGameModePreferenceNative.Read());
        using var key = OpenKey(keyPath, writable: false, create: false);
        bool gpuPreference = IsGpuPreferenceTarget(keyPath, name);
        if (key is null)
        {
            // OpenSubKey may return null for failures other than FILE_NOT_FOUND.
            // Do not infer the per-game value is absent when the parent is unreadable.
            if (gpuPreference) return ConfirmMissingGpuPreference(name, null);
            return StateValue.Missing;
        }
        var raw = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (raw is null)
        {
            // GetValue does not support REG_NONE/REG_LINK and can return its default
            // for an existing value. For the per-game graphics preference only,
            // require a second, exact case-insensitive name observation. Access
            // failures from GetValueNames propagate instead of becoming absence.
            // These are best-effort reads, not an atomic registry compare/exchange.
            if (gpuPreference)
                return ConfirmMissingGpuPreference(name, key.GetValueNames());
            return StateValue.Missing;
        }
        return ToState(key.GetValueKind(name), raw);
    }

    internal static bool IsGameModePreferenceTarget(string keyPath, string name) =>
        (string.Equals(keyPath, @"HKCU\Software\Microsoft\GameBar", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(keyPath, @"HKEY_CURRENT_USER\Software\Microsoft\GameBar", StringComparison.OrdinalIgnoreCase)) &&
        string.Equals(name, "AutoGameModeEnabled", StringComparison.OrdinalIgnoreCase);

    internal static StateValue ConfirmGameModePreference(GameModePreferenceObservation observed) => observed switch
    {
        { Kind: GameModePreferenceKind.ExactDword, RawDword: uint raw } => StateValue.DWord(raw),
        { Kind: GameModePreferenceKind.ExactMissing, RawDword: null } => StateValue.Missing,
        _ => throw new InvalidDataException("Исходное значение игрового режима недоступно или не подтверждено."),
    };

    // Legacy rollback is allowed only for destinations this exact reader can verify.
    // Reject malformed/opaque historical destinations before opening any writable key.
    internal static void ValidateGameModeDestination(StateValue value)
    {
        if (value == StateValue.Missing || (value.Exists && value.Kind == "DWord" &&
            uint.TryParse(value.Value, NumberStyles.None, CultureInfo.InvariantCulture, out uint raw) &&
            value == StateValue.DWord(raw))) return;
        throw new InvalidDataException("Исходное значение игрового режима нельзя подтвердить после восстановления. Настройка оставлена без изменений.");
    }

    private static bool IsGpuPreferenceKey(string keyPath) =>
        string.Equals(keyPath, @"HKCU\Software\Microsoft\DirectX\UserGpuPreferences", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(keyPath, @"HKEY_CURRENT_USER\Software\Microsoft\DirectX\UserGpuPreferences", StringComparison.OrdinalIgnoreCase);

    private static bool IsGpuPreferenceTarget(string keyPath, string name) =>
        IsGpuPreferenceKey(keyPath) && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

    // Per-game preference authority depends on a readable existing parent. Never
    // recreate it behind a stale read, unlike unrelated catalog registry settings.
    internal static bool MayCreateValueParent(string keyPath, string name) =>
        !IsGpuPreferenceTarget(keyPath, name) && !IsGameModePreferenceTarget(keyPath, name);

    internal static StateValue ConfirmMissingGpuPreference(string name, IEnumerable<string>? observedNames)
    {
        if (observedNames is null) throw new InvalidDataException("Папка настроек GPU не подтверждена. Opti сохраняет её без изменений.");
        if (observedNames.Any(existing => string.Equals(existing, name, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Существующая настройка GPU недоступна для чтения. Opti сохраняет её без изменений.");
        return StateValue.Missing;
    }

    public void Write(string target, StateValue value)
    {
        var (keyPath, name) = Targets.Split2(target);
        bool gameMode = IsGameModePreferenceTarget(keyPath, name);
        if (gameMode) ValidateGameModeDestination(value);
        if (!value.Exists)
        {
            using (var k = OpenKey(keyPath, writable: true, create: false))
            {
                if (k is null)
                {
                    if (gameMode) throw new IOException("Папка настроек игрового режима недоступна.");
                    return;
                }
                k.DeleteValue(name, throwOnMissingValue: false);
            }
            // Значение по умолчанию («») само по себе создаёт смысл ключа (например, переопределение COM-класса
            // для классического контекстного меню). При откате удаляем ключ, если он остался пустым, и его пустого родителя.
            if (name.Length == 0) PruneEmptyKey(keyPath, levels: 2);
            return;
        }
        bool create = MayCreateValueParent(keyPath, name);
        using var key = OpenKey(keyPath, writable: true, create: create)
                        ?? throw new IOException(create ? $"Не удалось открыть ключ {keyPath}"
                            : gameMode ? "Папка настроек игрового режима не подтверждена. Opti сохраняет её без изменений."
                            : "Папка настроек GPU не подтверждена. Opti сохраняет её без изменений.");
        var (kind, data) = FromState(value);
        key.SetValue(name, data, kind);
    }

    public static StateValue ToState(RegistryValueKind kind, object raw) => kind switch
    {
        RegistryValueKind.DWord => new StateValue(true, "DWord", unchecked((uint)(int)raw).ToString(CultureInfo.InvariantCulture)),
        RegistryValueKind.QWord => new StateValue(true, "QWord", unchecked((ulong)(long)raw).ToString(CultureInfo.InvariantCulture)),
        RegistryValueKind.String => new StateValue(true, "String", (string)raw),
        RegistryValueKind.ExpandString => new StateValue(true, "ExpandString", (string)raw),
        RegistryValueKind.MultiString => new StateValue(true, "MultiString", string.Join('\0', (string[])raw)),
        RegistryValueKind.Binary => new StateValue(true, "Binary", Convert.ToHexString((byte[])raw)),
        _ => new StateValue(true, kind.ToString(), raw.ToString()),
    };

    public static (RegistryValueKind Kind, object Data) FromState(StateValue v) => v.Kind switch
    {
        "DWord" => (RegistryValueKind.DWord, unchecked((int)uint.Parse(v.Value!, CultureInfo.InvariantCulture))),
        "QWord" => (RegistryValueKind.QWord, unchecked((long)ulong.Parse(v.Value!, CultureInfo.InvariantCulture))),
        "String" => (RegistryValueKind.String, v.Value ?? ""),
        "ExpandString" => (RegistryValueKind.ExpandString, v.Value ?? ""),
        "MultiString" => (RegistryValueKind.MultiString, (v.Value ?? "").Split('\0')),
        "Binary" => (RegistryValueKind.Binary, Convert.FromHexString(v.Value ?? "")),
        _ => throw new NotSupportedException($"Тип значения реестра {v.Kind} не поддерживается"),
    };

    private static void PruneEmptyKey(string keyPath, int levels)
    {
        for (int i = 0; i < levels; i++)
        {
            int sep = keyPath.LastIndexOf('\\');
            if (sep < 0 || keyPath.Count(c => c == '\\') < 3) return; // не трогаем ключи верхних уровней
            using (var k = OpenKey(keyPath, writable: false, create: false))
            {
                if (k is null || k.ValueCount > 0 || k.SubKeyCount > 0) return;
            }
            using (var parent = OpenKey(keyPath[..sep], writable: true, create: false))
                parent?.DeleteSubKey(keyPath[(sep + 1)..], throwOnMissingSubKey: false);
            keyPath = keyPath[..sep];
        }
    }

    private static RegistryKey? OpenKey(string path, bool writable, bool create)
    {
        int i = path.IndexOf('\\');
        string hive = i < 0 ? path : path[..i];
        string sub = i < 0 ? "" : path[(i + 1)..];
        var root = hive.ToUpperInvariant() switch
        {
            "HKLM" or "HKEY_LOCAL_MACHINE" => RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64),
            "HKCU" or "HKEY_CURRENT_USER" => RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64),
            "HKU" or "HKEY_USERS" => RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Registry64),
            "HKCR" or "HKEY_CLASSES_ROOT" => RegistryKey.OpenBaseKey(RegistryHive.ClassesRoot, RegistryView.Registry64),
            _ => throw new ArgumentException($"Неизвестный раздел реестра: {hive}"),
        };
        using (root)
            return create ? root.CreateSubKey(sub, writable) : root.OpenSubKey(sub, writable);
    }
}
