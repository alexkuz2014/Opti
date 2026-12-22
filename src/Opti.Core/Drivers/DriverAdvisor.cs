using System.Text.RegularExpressions;
using Opti.Core.Findings;
using Opti.Core.Profile;

namespace Opti.Core.Drivers;

public enum DriverStatus { Ok, Old, Generic, Missing }

/// <summary>Куда идти за драйвером: официальный сайт производителя чипа или устройства.</summary>
public sealed record DriverLink(string Title, string Url);

/// <summary>
/// Оценка драйверов и ссылки на официальные страницы загрузки. Онлайн-проверки версий нет:
/// Opti не скачивает драйверы и не ходит в сеть без команды — только говорит, где взять свежий.
/// </summary>
public static partial class DriverAdvisor
{
    /// <summary>Возраст, после которого драйвер видеокарты стоит обновить (новые игры, исправления).</summary>
    public static readonly TimeSpan GpuMaxAge = TimeSpan.FromDays(548);
    /// <summary>Сеть, звук, Bluetooth, чипсет обновляются реже — тревожимся после трёх лет.</summary>
    public static readonly TimeSpan OtherMaxAge = TimeSpan.FromDays(3 * 365);

    public static readonly DriverCategory[] KeyCategories =
        { DriverCategory.Display, DriverCategory.Network, DriverCategory.Audio, DriverCategory.Chipset, DriverCategory.Bluetooth, DriverCategory.Storage };

    public static DriverStatus Evaluate(DriverInfo d, DateTimeOffset now)
    {
        if (d.Category == DriverCategory.Display && (d.DeviceName.Contains("Basic Display", StringComparison.OrdinalIgnoreCase)
            || d.DeviceName.Contains("Базовый видеоадаптер", StringComparison.OrdinalIgnoreCase))) return DriverStatus.Missing;
        // Стандартный драйвер Microsoft для сети/звука/Bluetooth работает, но без функций и исправлений производителя
        if (d.IsGenericMicrosoft && d.Category is DriverCategory.Network or DriverCategory.Audio or DriverCategory.Bluetooth && VendorOf(d) != ChipVendor.Unknown)
            return DriverStatus.Generic;
        var maxAge = d.Category == DriverCategory.Display ? GpuMaxAge : OtherMaxAge;
        // Даты 2006/1968 у встроенных драйверов Windows условные — по ним возраст не оценить
        if (d.Date is { } date && date.Year > 2008 && !d.IsGenericMicrosoft)
        {
            // Видеокарты, снятые с поддержки: «старый» — только если старее последнего выпущенного драйвера
            bool old = d.Category == DriverCategory.Display
                ? Opti.Core.Hardware.GpuSupport.IsDriverOutdated(GpuVendorOf(d), d.DeviceName, date, now, maxAge)
                : now - date > maxAge;
            if (old) return DriverStatus.Old;
        }
        return DriverStatus.Ok;
    }

    private static GpuVendor GpuVendorOf(DriverInfo d) => VendorOf(d) switch
    {
        ChipVendor.Nvidia => GpuVendor.Nvidia,
        ChipVendor.Amd => GpuVendor.Amd,
        ChipVendor.Intel => GpuVendor.Intel,
        _ => GpuVendor.Unknown,
    };

    public enum ChipVendor { Unknown, Nvidia, Amd, Intel, Realtek, Qualcomm, MediaTek, Broadcom, Samsung, Asmedia, Marvell }

    [GeneratedRegex(@"(?:^|[\\&])(?:VEN|VID)_([^\\&]*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VendorIdRx();

    // Killer — торговое название, а не однозначный производитель чипа. «Intelligent» не означает Intel.
    [GeneratedRegex(@"\b(?:nvidia|amd|radeon|advanced micro devices|intel|realtek|qualcomm|atheros|mediatek|broadcom|samsung)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VendorLabelRx();

    public static ChipVendor VendorOf(DriverInfo d)
    {
        var vendor = ChipVendor.Unknown;
        if (d.HardwareId is { } id && (id.Contains("VEN_", StringComparison.OrdinalIgnoreCase)
            || id.Contains("VID_", StringComparison.OrdinalIgnoreCase)))
        {
            // Сверяем всё поле, не первые четыре символа. При повреждённом или неизвестном ID
            // не подменяем производителя догадкой по имени устройства.
            var match = VendorIdRx().Match(id);
            if (!match.Success || match.NextMatch().Success) return ChipVendor.Unknown;
            vendor = match.Groups[1].Value.ToUpperInvariant() switch
            {
                "10DE" => ChipVendor.Nvidia,
                "1002" or "1022" => ChipVendor.Amd,
                "8086" or "8087" => ChipVendor.Intel,
                "10EC" or "0BDA" => ChipVendor.Realtek,
                "168C" or "17CB" or "1969" or "0CF3" => ChipVendor.Qualcomm,
                "14C3" or "0E8D" => ChipVendor.MediaTek,
                "14E4" or "0A5C" => ChipVendor.Broadcom,
                "144D" => ChipVendor.Samsung,
                "1B21" => ChipVendor.Asmedia,
                "1B4B" or "11AB" => ChipVendor.Marvell,
                _ => ChipVendor.Unknown,
            };
            if (vendor == ChipVendor.Unknown) return vendor;
        }

        foreach (Match brand in VendorLabelRx().Matches(d.Manufacturer + " " + d.DeviceName))
        {
            var label = brand.Value.ToLowerInvariant() switch
            {
                "nvidia" => ChipVendor.Nvidia,
                "amd" or "radeon" or "advanced micro devices" => ChipVendor.Amd,
                "intel" => ChipVendor.Intel,
                "realtek" => ChipVendor.Realtek,
                "qualcomm" or "atheros" => ChipVendor.Qualcomm,
                "mediatek" => ChipVendor.MediaTek,
                "broadcom" => ChipVendor.Broadcom,
                "samsung" => ChipVendor.Samsung,
                _ => ChipVendor.Unknown,
            };
            if (vendor != ChipVendor.Unknown && vendor != label) return ChipVendor.Unknown;
            vendor = label;
        }
        return vendor;
    }

    /// <summary>Официальная страница поддержки производителя ПК / ноутбука / материнской платы.</summary>
    public static DriverLink? OemSupport(DeviceInfo dev)
    {
        // Для ноутбука важен производитель ноутбука, для настольного — материнской платы
        var name = ((dev.IsLaptop ? dev.Manufacturer : dev.BoardManufacturer ?? dev.Manufacturer) ?? "").ToLowerInvariant();
        if (name.Contains("asus")) return new("Поддержка ASUS", "https://www.asus.com/support/download-center/");
        if (name.Contains("micro-star") || name.Contains("msi")) return new("Поддержка MSI", "https://www.msi.com/support/download");
        if (name.Contains("gigabyte") || name.Contains("aorus")) return new("Поддержка GIGABYTE", "https://www.gigabyte.com/Support");
        if (name.Contains("asrock")) return new("Поддержка ASRock", "https://www.asrock.com/support/index.asp");
        if (name.Contains("acer")) return new("Поддержка Acer", "https://www.acer.com/us-en/support/drivers-and-manuals");
        if (name.Contains("lenovo")) return new("Поддержка Lenovo", "https://pcsupport.lenovo.com/");
        if (name.Contains("hewlett") || name.StartsWith("hp", StringComparison.Ordinal)) return new("Поддержка HP", "https://support.hp.com/drivers");
        if (name.Contains("dell") || name.Contains("alienware")) return new("Поддержка Dell", "https://www.dell.com/support/home/");
        if (name.Contains("huawei")) return new("Поддержка Huawei", "https://consumer.huawei.com/en/support/");
        if (name.Contains("samsung")) return new("Поддержка Samsung", "https://www.samsung.com/us/support/");
        if (name.Contains("microsoft")) return new("Поддержка Surface", "https://support.microsoft.com/surface");
        return null;
    }

    /// <summary>Лучшая ссылка для обновления драйвера устройства.</summary>
    public static DriverLink LinkFor(DriverInfo d, DeviceInfo dev)
    {
        var vendor = VendorOf(d);
        var oem = OemSupport(dev);
        // Ссылку на Intel показываем только при подтверждённом производителе чипа.
        // Звук, LAN/Wi-Fi Realtek/MediaTek/Broadcom и чипсет ноутбуков — у производителя ПК: драйвер адаптирован под плату.
        return (d.Category, vendor) switch
        {
            (DriverCategory.Display, ChipVendor.Nvidia) => new("Драйверы NVIDIA", Sources.NvidiaDrivers),
            (DriverCategory.Display, ChipVendor.Amd) => new("Драйверы AMD", Sources.AmdDrivers),
            (DriverCategory.Display, ChipVendor.Intel) => new("Intel Driver & Support Assistant", Sources.IntelDsa),
            (DriverCategory.Chipset, ChipVendor.Amd) when !dev.IsLaptop => new("Драйвер чипсета AMD", Sources.AmdDrivers),
            (DriverCategory.Chipset, ChipVendor.Intel) when !dev.IsLaptop => new("Intel Driver & Support Assistant", Sources.IntelDsa),
            (_, ChipVendor.Intel) => new("Intel Driver & Support Assistant", Sources.IntelDsa),
            (DriverCategory.Storage, ChipVendor.Samsung) => new("Samsung Magician и NVMe-драйвер", "https://semiconductor.samsung.com/consumer-storage/support/tools/"),
            _ when oem is not null => oem,
            (_, ChipVendor.Amd) => new("Драйверы AMD", Sources.AmdDrivers),
            (_, ChipVendor.Nvidia) => new("Драйверы NVIDIA", Sources.NvidiaDrivers),
            _ => new("Необязательные обновления Windows", Sources.WindowsOptionalUpdates),
        };
    }

    public static string CategoryName(DriverCategory c) => c switch
    {
        DriverCategory.Display => "Видео",
        DriverCategory.Network => "Сеть",
        DriverCategory.Audio => "Звук",
        DriverCategory.Chipset => "Чипсет",
        DriverCategory.Storage => "Накопители",
        DriverCategory.Bluetooth => "Bluetooth",
        DriverCategory.Usb => "USB",
        DriverCategory.Input => "Ввод",
        _ => "Прочее",
    };

    /// <summary>Категория по классу устройства Windows (DeviceClass в Win32_PnPSignedDriver).</summary>
    public static DriverCategory CategoryFromClass(string? cls, string? name) => (cls ?? "").ToUpperInvariant() switch
    {
        "DISPLAY" => DriverCategory.Display,
        "NET" => DriverCategory.Network,
        "MEDIA" or "AUDIOENDPOINT" => DriverCategory.Audio,
        "BLUETOOTH" => DriverCategory.Bluetooth,
        "SCSIADAPTER" or "HDC" or "DISKDRIVE" => DriverCategory.Storage,
        "USB" => DriverCategory.Usb,
        "HIDCLASS" or "MOUSE" or "KEYBOARD" => DriverCategory.Input,
        "SYSTEM" when IsChipsetName(name) => DriverCategory.Chipset,
        _ => DriverCategory.Other,
    };

    private static bool IsChipsetName(string? n) => n is not null && (
        n.Contains("SMBus", StringComparison.OrdinalIgnoreCase) || n.Contains("Management Engine", StringComparison.OrdinalIgnoreCase)
        || n.Contains("PSP", StringComparison.Ordinal) || n.Contains("GPIO", StringComparison.OrdinalIgnoreCase)
        || n.Contains("Serial IO", StringComparison.OrdinalIgnoreCase) || n.Contains("PPM Provisioning", StringComparison.OrdinalIgnoreCase)
        || n.Contains("Chipset", StringComparison.OrdinalIgnoreCase) || n.Contains("Dynamic Tuning", StringComparison.OrdinalIgnoreCase));
}
