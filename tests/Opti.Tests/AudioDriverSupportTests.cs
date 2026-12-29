using Opti.Core.Drivers;
using Opti.Core.Findings;
using Opti.Core.Profile;

namespace Opti.Tests;

public sealed class AudioDriverSupportTests
{
    private static DriverInfo Audio(string vendor="10EC",string provider="Realtek")=>new()
    {
        Category=DriverCategory.Audio,DeviceName="Audio device",Provider=provider,Version="6.0.1.1234",
        HardwareId=$@"HDAUDIO\FUNC_01&VEN_{vendor}&DEV_0256&SUBSYS_123410EC&REV_1001"
    };

    [Fact]
    public void FullRealtekCodecIdAndInstalledProviderCanUseExactOemSupport()
    {
        var driver=Audio();
        var oem=new DeviceInfo{IsLaptop=true,Manufacturer="LENOVO"};
        Assert.Equal("https://pcsupport.lenovo.com/",AudioDriverSupport.LinkFor(driver,oem,true).Url);
        driver.Provider="Microsoft";
        Assert.Equal("https://pcsupport.lenovo.com/",AudioDriverSupport.LinkFor(driver,oem,true).Url);
        Assert.Equal(AudioDriverSupport.MicrosoftSupport,AudioDriverSupport.LinkFor(driver,new(),true).Url);
    }

    [Theory]
    [InlineData("short")]
    [InlineData("unknown-chip")]
    [InlineData("contradictory-provider")]
    [InlineData("contradictory-label")]
    [InlineData("missing-version")]
    [InlineData("partial")]
    [InlineData("unverified-oem")]
    public void MissingOrInconsistentAudioIdentityDoesNotSelectVendor(string conflict)
    {
        var driver=Audio();var dev=new DeviceInfo{IsLaptop=true,Manufacturer="LENOVO"};bool complete=true;
        switch(conflict)
        {
            case "short":driver.HardwareId=@"HDAUDIO\FUNC_01&VEN_10EC&DEV_0256";break;
            case "unknown-chip":driver=Audio("ABCD");break;
            case "contradictory-provider":driver.Provider="NVIDIA";break;
            case "contradictory-label":driver.Manufacturer="Intel";break;
            case "missing-version":driver.Version=null;break;
            case "partial":complete=false;break;
            case "unverified-oem":dev.Manufacturer="not a Lenovo";break;
        }
        Assert.Equal(AudioDriverSupport.MicrosoftSupport,AudioDriverSupport.LinkFor(driver,dev,complete).Url);
    }

    [Fact]
    public void GpuAudioUsesCompatibleVendorSupportOnlyIfProviderMatchesAndNoKnownOem()
    {
        var nvidia=Audio("10DE","NVIDIA");
        var amd=Audio("1002","Advanced Micro Devices, Inc.");
        Assert.Equal(Sources.NvidiaDrivers,AudioDriverSupport.LinkFor(nvidia,new(),true).Url);
        Assert.Equal(Sources.AmdDrivers,AudioDriverSupport.LinkFor(amd,new(),true).Url);
        Assert.Equal(AudioDriverSupport.MicrosoftSupport,AudioDriverSupport.LinkFor(nvidia,new(){IsLaptop=true},true).Url);
        Assert.Contains("маршрут",AudioDriverSupport.InventoryNote);
        Assert.Contains("связь со сбоем неизвестны",AudioDriverSupport.InventoryNote);
    }
}
