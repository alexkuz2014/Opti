using Opti.Core.Findings;
using Opti.Core.Games;
using Opti.Core.Json;
using Opti.Core.Profile;

namespace Opti.Tests;

public sealed class GameTextureEvidenceTests
{
    private static string TextureReview(SystemProfile p)
    {
        p.Games = TestProfiles.Load("gta-majestic-pc").Games;
        string before = OptiJson.Serialize(p);
        var tip = Assert.Single(GameProfiles.Gta5Tips(p), t => t.Text.StartsWith("Качество текстур:"));
        Assert.Equal(TipImpact.Check, tip.Impact);
        var f = Assert.Single(TestProfiles.Findings(p), row => row.Id == GameProfiles.Gta5Id);
        Assert.Equal(Severity.Advice, f.Severity);
        Assert.Contains("не считывает настройки", f.Explanation);
        Assert.Contains("не измеряет", f.Explanation);
        Assert.Contains("FPS", f.Explanation);
        Assert.Empty(f.FixIds);
        Assert.Contains($"[проверка] {tip.Text}", f.ManualSteps);
        Assert.Contains("один маршрут", tip.Text);
        Assert.Contains("верните исходное", tip.Text);
        foreach (var claim in new[] { "Видеопамяти мало", "Видеопамяти достаточно", "«Стандарт»", "не выше", "FPS" })
            Assert.DoesNotContain(claim, tip.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before, OptiJson.Serialize(p));
        return tip.Text;
    }

    [Theory]
    [InlineData(GpuVendor.Intel, 128)]
    [InlineData(GpuVendor.Amd, 512)]
    [InlineData(GpuVendor.Amd, 0)]
    [InlineData(GpuVendor.Amd, 8192)]
    public void IntegratedGraphics_DedicatedBytesAreNotTheTextureBudget(GpuVendor vendor, long dedicated)
    {
        var p = TestProfiles.Load("laptop-igpu");
        p.Gpus[0].Vendor = vendor;
        p.Gpus[0].Name = vendor == GpuVendor.Intel ? "Intel Iris Xe Graphics" : "AMD Radeon 780M";
        p.Gpus[0].DedicatedVramMb = dedicated;
        var text = TextureReview(p);
        Assert.Contains("оперативную память", text);
        Assert.DoesNotContain("МиБ", text);
        Assert.DoesNotContain("ГБ", text);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("zero")]
    [InlineData("negative")]
    [InlineData("basic")]
    [InlineData("software")]
    [InlineData("vm")]
    [InlineData("unknown-vendor")]
    public void UnreliableOrMissingMemoryIsNotRated(string scenario)
    {
        var p = TestProfiles.Load("gta-majestic-pc");
        var gpu = p.Gpus[0];
        gpu.DedicatedVramMb = 512;
        switch (scenario)
        {
            case "missing": p.Gpus.Clear(); break;
            case "zero": gpu.DedicatedVramMb = 0; break;
            case "negative": gpu.DedicatedVramMb = -1; break;
            case "basic": gpu.UsingBasicDriver = true; break;
            case "software": gpu.IsSoftware = true; break;
            case "vm": p.Device.IsVirtualMachine = true; break;
            case "unknown-vendor": gpu.Vendor = GpuVendor.Unknown; break;
        }
        var text = TextureReview(p);
        Assert.Contains("данных о видеопамяти нет", text);
        Assert.DoesNotContain("МиБ", text);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MultipleAdapters_DoNotIdentifyRendererFromOrderOrDisplayRoute(bool hybrid)
    {
        var p = TestProfiles.Load("laptop-optimus");
        p.Gpus[0].IsIntegrated = hybrid;
        p.Hybrid.IsHybrid = hybrid;
        var text = TextureReview(p);
        p.Gpus.Reverse();
        Assert.Equal(text, TextureReview(p));
        Assert.Contains("какой GPU", text);
        Assert.DoesNotContain("МиБ", text);
    }

    [Theory]
    [InlineData(2048, true)]
    [InlineData(6144, false)]
    [InlineData(12288, false)]
    public void SingleDiscreteAdapter_ReportsCapacity_NotMeasuredFreeMemory(long dedicated, bool limited)
    {
        var p = TestProfiles.Load("desktop-rtx");
        p.Gpus[0].DedicatedVramMb = dedicated;
        var text = TextureReview(p);
        Assert.Contains($"{dedicated} МиБ выделенной видеопамяти", text);
        Assert.Equal(limited, text.Contains("может быть ограничен"));
        Assert.Equal(!limited, text.Contains("не объём свободной"));
    }
}
