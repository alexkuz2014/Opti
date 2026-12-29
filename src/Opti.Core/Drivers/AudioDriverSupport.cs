using System.Text.RegularExpressions;
using Opti.Core.Findings;
using Opti.Core.Profile;

namespace Opti.Core.Drivers;

/// <summary>Selected local MEDIA driver inventory only, not a current Core Audio endpoint, stream, or incident.</summary>
public static partial class AudioDriverSupport
{
    public const string MicrosoftSupport = "https://support.microsoft.com/en-us/windows/hardware/drivers/update-drivers-through-device-manager-in-windows";
    public const string InventoryNote = "Установленный пакет; активный выход, маршрут и связь со сбоем неизвестны.";
    private static readonly DriverLink Microsoft = new("Microsoft: проверка драйвера", MicrosoftSupport);

    // High Definition Audio function group ID. Compatible/short IDs and unsupported bus types
    // are intentionally not treated as exact model evidence. The active endpoint is a different API.
    // https://learn.microsoft.com/en-us/windows-hardware/drivers/install/identifiers-for-hdaudio-devices
    // https://learn.microsoft.com/windows/win32/api/mmdeviceapi/nf-mmdeviceapi-immdeviceenumerator-getdefaultaudioendpoint
    [GeneratedRegex(@"\AHDAUDIO\\FUNC_01&VEN_(?<vendor>[0-9A-F]{4})&DEV_(?!0000)[0-9A-F]{4}&SUBSYS_[0-9A-F]{8}&REV_[0-9A-F]{4}\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FullHardwareId();
    [GeneratedRegex(@"\A[0-9]{1,6}(?:\.[0-9]{1,6}){3}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Version();

    public static DriverLink LinkFor(DriverInfo driver, DeviceInfo device, bool inventoryComplete)
    {
        if (!inventoryComplete || driver.Category != DriverCategory.Audio || device.IsVirtualMachine ||
            driver.HardwareId is not { Length: >0 and <=128 } id ||
            driver.Version is not { Length: >0 and <=32 } version || !Version().IsMatch(version)) return Microsoft;
        var match=FullHardwareId().Match(id);
        if (!match.Success) return Microsoft;
        var chip=match.Groups["vendor"].Value.ToUpperInvariant() switch
        {
            "10EC"=>DriverAdvisor.ChipVendor.Realtek,
            "10DE"=>DriverAdvisor.ChipVendor.Nvidia,
            "1002"=>DriverAdvisor.ChipVendor.Amd,
            "8086"=>DriverAdvisor.ChipVendor.Intel,
            _=>DriverAdvisor.ChipVendor.Unknown,
        };
        if (chip==DriverAdvisor.ChipVendor.Unknown || DriverAdvisor.VendorOf(driver)!=chip) return Microsoft;
        var provider=driver.Provider?.Trim().ToUpperInvariant();
        bool inbox=provider=="MICROSOFT";
        bool sameVendor=(chip,provider) switch
        {
            (DriverAdvisor.ChipVendor.Realtek,"REALTEK" or "REALTEK SEMICONDUCTOR CORP." or "REALTEK SEMICONDUCTOR CORP")=>true,
            (DriverAdvisor.ChipVendor.Nvidia,"NVIDIA" or "NVIDIA CORPORATION")=>true,
            (DriverAdvisor.ChipVendor.Amd,"AMD" or "ADVANCED MICRO DEVICES, INC." or "ADVANCED MICRO DEVICES, INC")=>true,
            (DriverAdvisor.ChipVendor.Intel,"INTEL" or "INTEL CORPORATION" or "INTEL(R) CORPORATION")=>true,
            _=>false,
        };
        if (!inbox&&!sameVendor) return Microsoft;
        // OEM audio can depend on board codec/controller, laptop tuning and extensions, even for
        // a Microsoft inbox driver. Do not select a vendor's generic executable on that basis.
        var oem=ExactOem(device.Manufacturer) ?? (!device.IsLaptop&&!device.FormFactorUnverified?ExactOem(device.BoardManufacturer):null);
        if (oem is not null) return oem;
        if (device.IsLaptop || device.FormFactorUnverified || inbox) return Microsoft;
        return chip switch
        {
            DriverAdvisor.ChipVendor.Nvidia=>new("NVIDIA: проверить пакет",Sources.NvidiaDrivers),
            DriverAdvisor.ChipVendor.Amd=>new("AMD: проверить пакет",Sources.AmdDrivers),
            _=>Microsoft,
        };
    }

    private static DriverLink? ExactOem(string? brand)=>brand?.Trim().ToUpperInvariant() switch
    {
        "ASUS" or "ASUSTEK COMPUTER INC."=>new("Поддержка ASUS","https://www.asus.com/support/download-center/"),
        "LENOVO"=>new("Поддержка Lenovo","https://pcsupport.lenovo.com/"),
        "DELL INC." or "DELL"=>new("Поддержка Dell","https://www.dell.com/support/home/"),
        "HP" or "HEWLETT-PACKARD"=>new("Поддержка HP","https://support.hp.com/drivers"),
        "ACER" or "ACER INC."=>new("Поддержка Acer","https://www.acer.com/us-en/support/drivers-and-manuals"),
        "MSI" or "MICRO-STAR INTERNATIONAL CO., LTD."=>new("Поддержка MSI","https://www.msi.com/support/download"),
        _=>null,
    };
}
