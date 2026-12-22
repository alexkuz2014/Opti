namespace Opti.Fixes.Backends;

/// <summary>Форматы адресов настроек (поле ChangeRecord.Target).</summary>
public static class Targets
{
    public const char Sep = '|';

    /// <summary>Реестр: «HKLM\path\key|ValueName».</summary>
    public static string Reg(string keyPath, string valueName) => keyPath + Sep + valueName;
    /// <summary>BCD: «{current}|element».</summary>
    public static string Bcd(string element, string entry = "{current}") => entry + Sep + element;
    /// <summary>Активная схема питания.</summary>
    public const string ActiveScheme = "activescheme";
    /// <summary>Питание от сети в момент чтения: DWord(1/0) или Missing. Только чтение, не запись журнала.</summary>
    public const string AcLinePower = "aclinepower";
    /// <summary>Режим питания Windows (ползунок) для текущего источника питания; значение — GUID режима.</summary>
    public const string PowerOverlay = "overlay";
    /// <summary>Параметр схемы питания: «scheme|subgroup|setting|AC».</summary>
    public static string PowerAc(string scheme, string subgroup, string setting) => string.Join(Sep, scheme, subgroup, setting, "AC");
    /// <summary>Параметр сетевого адаптера: «adapterName|AllowComputerToTurnOffDevice».</summary>
    public static string NetAdapter(string adapter, string property) => adapter + Sep + property;
    /// <summary>Расширенное свойство драйвера сетевой карты по ключевому слову реестра (*EEE и т. п.).</summary>
    public const string AdvancedPrefix = "adv:";
    public static string NetAdapterAdvanced(string adapter, string registryKeyword) => adapter + Sep + AdvancedPrefix + registryKeyword;
    /// <summary>Частота экрана: «\\.\DISPLAY1|refresh».</summary>
    public static string DisplayRefresh(string device) => device + Sep + "refresh";

    public static (string Left, string Right) Split2(string target)
    {
        int i = target.LastIndexOf(Sep);
        if (i < 0) throw new FormatException($"Неверный адрес настройки: {target}");
        return (target[..i], target[(i + 1)..]);
    }
}
