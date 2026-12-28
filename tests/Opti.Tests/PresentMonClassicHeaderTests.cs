using Opti.Measure.Capture;
using Opti.Measure.Stats;

namespace Opti.Tests;

public sealed class PresentMonClassicHeaderTests
{
    private const string Identity = "Application,ProcessID,SwapChainAddress,MsBetweenPresents";
    private const string Flip = "Hardware: Independent Flip";
    private const string Composed = "Composed: Flip";

    [Theory]
    [InlineData("Application", "  aPPLICATION  ")]
    [InlineData("ProcessID", "  PROCESSid  ")]
    [InlineData("SwapChainAddress", "  swapCHAINADDRESS  ")]
    [InlineData("MsBetweenPresents", "  MSBETWEENpresents  ")]
    public void AmbiguousIntervalOrIdentityRejectsTheHeaderBeforeReadingRows(string known, string duplicate)
    {
        const string unrelated = "unrelated-fixture-field-not-for-the-error";
        using var input = new HeaderOnlyReader($"{Identity},{unrelated},\"{duplicate}\"");
        var error = Assert.Throws<InvalidDataException>(() => PresentMonCsv.Parse(input));
        Assert.Contains(known, error.Message);
        Assert.DoesNotContain(duplicate, error.Message);
        Assert.DoesNotContain(unrelated, error.Message);
    }

    [Theory]
    [InlineData("PresentMode", "Hardware: Independent Flip")]
    [InlineData("MsPCLatency", "3")]
    [InlineData("DisplayLatency", "20")]
    [InlineData("MsUntilDisplayed", "4")]
    public void DuplicateOptionalFieldWithholdsOnlyItsOwnEvidence(string duplicate, string value)
    {
        using var csv = new StringReader(
            $"{Identity},PresentMode,MsPCLatency,DisplayLatency,MsUntilDisplayed,Dropped,\" {duplicate.ToUpperInvariant()} \"\n" +
            $"fixture.exe,42,0x1,10,{Flip},3,20,4,0,{value}\n" +
            $"fixture.exe,42,0x1,12,{Composed},5,30,8,0,{value}\n" +
            $"fixture.exe,42,0x1,14,{Flip},7,40,12,0,{value}\n");

        var stream = Assert.Single(PresentMonCsv.Parse(csv));
        Assert.Equal("fixture.exe", stream.Application);
        Assert.Equal(42, stream.ProcessId);
        Assert.Equal([10d, 12d, 14d], stream.FrameTimesMs);
        Assert.Equal(duplicate == "PresentMode" ? 0 : 3, stream.PresentModes.Values.Sum());
        Assert.Equal(duplicate == "MsPCLatency" ? Array.Empty<double>() : [3d, 5d, 7d], stream.PcLatencyMs);
        Assert.Equal(duplicate == "DisplayLatency" ? Array.Empty<double>() : [20d, 30d, 40d], stream.FrameStartToDisplayMs);
        Assert.Equal(duplicate == "MsUntilDisplayed" ? Array.Empty<double>() : [4d, 8d, 12d], stream.PresentCallToDisplayMs);
        Assert.Equal(new PresentMonDisplayTimingColumns(duplicate != "DisplayLatency", duplicate != "MsUntilDisplayed"),
            stream.DisplayColumns);

        var tail = stream.MetadataFor([12d, 14d]);
        Assert.Equal(duplicate == "PresentMode" ? 0 : 2, tail.Modes.Values.Sum());
        Assert.Equal(duplicate == "PresentMode" ? null : .5d, tail.IndependentFlipShare);
        Assert.Equal(duplicate == "MsPCLatency" ? null : 6d, tail.AvgPcLatencyMs);
        Assert.Equal(duplicate == "DisplayLatency" ? null : 35d, tail.AvgFrameStartToDisplayMs);
        Assert.Equal(duplicate == "MsUntilDisplayed" ? null : 10d, tail.AvgPresentCallToDisplayMs);
    }

    [Theory]
    [InlineData("", "", "?", 0)]
    [InlineData("Application,", "fixture.exe,", "fixture.exe", 0)]
    [InlineData("ProcessID,", "42,", "?", 42)]
    [InlineData("Application,ProcessID,", "fixture.exe,42,", "fixture.exe", 42)]
    public void MissingIdentifiersKeepLegacyFallback(string headers, string values, string app, int pid)
    {
        using var csv = new StringReader(
            $"{headers}msBetweenPresents,msUntilDisplayed\n{values}10,3\n{values}14,9\n");
        var stream = Assert.Single(PresentMonCsv.Parse(csv));
        Assert.Equal(app, stream.Application);
        Assert.Equal(pid, stream.ProcessId);
        Assert.Equal([10d, 14d], stream.FrameTimesMs);
        Assert.Equal([3d, 9d], stream.PresentCallToDisplayMs);
    }

    [Fact]
    public void MixedAndRepeatedUnrelatedColumnsKeepExactClassicFramesAndStreamGrouping()
    {
        using var csv = new StringReader(
            " Application ,processid,SwapChainAddress,msBetweenPresents,FrameTime,frameTime,Aux, AUX ,PresentMode\n" +
            $"fixture.exe,42,0x1,10,99,199,0,9,{Flip}\n" +
            $"fixture.exe,42,0x2,20,98,198,0,9,{Composed}\n" +
            $"fixture.exe,42,0x1,12,97,197,0,9,{Composed}\n" +
            $"demo.exe,8,0x1,30,96,196,0,9,{Composed}\n");

        Assert.Collection(PresentMonCsv.Parse(csv),
            s => { Assert.Equal("fixture.exe", s.Application); Assert.Equal(42, s.ProcessId); Assert.Equal([10d, 12d], s.FrameTimesMs); Assert.Equal(2, s.PresentModes.Values.Sum()); },
            s => { Assert.Equal("fixture.exe", s.Application); Assert.Equal(42, s.ProcessId); Assert.Equal(20d, Assert.Single(s.FrameTimesMs)); Assert.Equal(1, s.PresentModes[Composed]); },
            s => { Assert.Equal("demo.exe", s.Application); Assert.Equal(8, s.ProcessId); Assert.Equal(30d, Assert.Single(s.FrameTimesMs)); Assert.Equal(1, s.PresentModes[Composed]); });
    }

    [Fact]
    public void ARepeatedFrameTimeStillCannotSubstituteForTheMandatoryInterval()
    {
        using var input = new HeaderOnlyReader("Application,ProcessID,FrameTime,frametime");
        var error = Assert.Throws<InvalidDataException>(() => PresentMonCsv.Parse(input));
        Assert.Contains("FrameTime, но нет MsBetweenPresents", error.Message);
    }

    private sealed class HeaderOnlyReader(string header) : TextReader
    {
        private bool _returned;
        public override string ReadLine()
        {
            if (_returned) throw new InvalidOperationException("An invalid header must be rejected before any row is read.");
            _returned = true;
            return header;
        }
    }
}
