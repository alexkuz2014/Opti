using System.Text.Json;
using Opti.Core.Json;
using Opti.Measure.Capture;
using Opti.Measure.Stats;

namespace Opti.Tests;

public sealed class PresentMonV2CsvTests
{
    private const string Header = "Application,ProcessID,SwapChainAddress,CPUStartTime,FrameTime,CPUBusy,CPUWait";
    private const string DisplayColumns = ",DisplayLatency,DisplayedTime";
    private const string Row = "fixture.exe,42,0x1,1.2345,10.5050,7.1249,3.3800";

    private static PresentMonV2Evidence Parse(string header, params string[] rows) =>
        PresentMonV2Csv.Parse(new StringReader(header + "\n" + string.Join('\n', rows) + "\n"));

    [Fact]
    public void ReadsGoldShapedRowsWithoutRoundingSubstitutionOrIdentifyingExport()
    {
        // Model the header and units of the tagged v2.3.1 Gold fixture, not its trace data.
        const string header = "\uFEFFApplication,ProcessID,SwapChainAddress,PresentRuntime,SyncInterval,PresentFlags,AllowsTearing,"
            + "PresentMode,FrameType,CPUStartQPC,FrameTime,CPUBusy,CPUWait,GPULatency,GPUTime,GPUBusy,GPUWait,VideoBusy,"
            + "DisplayLatency,DisplayedTime,AnimationError,AnimationTime,AllInputToPhotonLatency,ClickToPhotonLatency,InstrumentedLatency,"
            + "privateHeaderNotForExport";
        static string GoldRow(string app, string pid, string chain, string cpu, string display) =>
            $"{app},{pid},{chain},DXGI,1,0,0,Composed: Flip,Application,18446744073709551614,{cpu},0,3.4,1.1,2.3,0,{display},0,2.03,NA,NA,NA,C:\\private\\secret.txt";
        var evidence = Parse(header,
            GoldRow("\"private,game\"\"one.exe\"", "987654323", "0x000F123",
                "10.5050,7.1249,3.3800", "27.0311,16.6807"),
            GoldRow("private-game-two.exe", "987654323", "0xF123", "0.0000,0.0000,0.0000", "NA,NA"),
            GoldRow("\"private,game\"\"one.exe\"", "987654323", "0xF123",
                "11.5050,8.1249,3.3800", "24.0000,14.0000"));

        Assert.Equal(PresentMonV2ClockColumn.CPUStartQPC, evidence.CpuClockColumn);
        Assert.Equal(3, evidence.RowCount);
        Assert.Equal(2, evidence.StreamCount);
        Assert.Equal(1, evidence.ZeroCpuFrameTimeRows);
        Assert.Equal(1, evidence.RowsWithoutDisplayTiming);
        Assert.Equal(0, evidence.ZeroDisplayTimingRows);
        Assert.Equal(new[] { 1, 2, 1 }, evidence.Rows.Select(row => row.Stream));

        var first = evidence.Rows[0];
        Assert.Equal(10.5050m, first.CpuFrameTimeMs);
        Assert.Equal(7.1249m, first.CpuBusyMs);
        Assert.Equal(3.3800m, first.CpuWaitMs);
        Assert.NotEqual(first.CpuFrameTimeMs, first.CpuBusyMs + first.CpuWaitMs);
        Assert.Equal(27.0311m, first.CpuStartToDisplayMs);
        Assert.Equal(16.6807m, first.DisplayedTimeMs);
        Assert.Equal(PresentMonV2DisplayStatus.Measured, first.DisplayStatus);
        Assert.Equal(PresentMonV2DisplayStatus.Missing, evidence.Rows[1].DisplayStatus);

        var json = OptiJson.Serialize(evidence);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("opti-presentmon-v2-evidence", doc.RootElement.GetProperty("kind").GetString());
        Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("CPUStartQPC", doc.RootElement.GetProperty("cpuClockColumn").GetString());
        Assert.DoesNotContain("private", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("987654323", json);
        Assert.DoesNotContain("F123", json);
        Assert.DoesNotContain("18446744073709551614", json);
        Assert.DoesNotContain("frametimesms", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("fps", json, StringComparison.OrdinalIgnoreCase);
        Assert.Throws<JsonException>(() => OptiJson.Deserialize<List<MeasurementRun>>(json));
        Assert.Throws<JsonException>(() => OptiJson.Deserialize<List<MeasurementRun>>(doc.RootElement.GetProperty("rows").GetRawText()));
    }

    [Theory]
    [InlineData("CPUStartTime", "1.2345", PresentMonV2ClockColumn.CPUStartTime)]
    [InlineData("CPUStartQPC", "9223372036854775898", PresentMonV2ClockColumn.CPUStartQPC)]
    [InlineData("CPUStartQPCTime", "123400.8899", PresentMonV2ClockColumn.CPUStartQPCTime)]
    [InlineData("CPUStartDateTime", "2025-01-02 03:04:05.123456789", PresentMonV2ClockColumn.CPUStartDateTime)]
    public void ClockHeaderIsIdentifiedButValuesAreNeverInterpretedOrExported(
        string column, string raw, PresentMonV2ClockColumn expected)
    {
        var evidence = Parse(Header.Replace("CPUStartTime", column), Row.Replace("1.2345", raw));
        var row = Assert.Single(evidence.Rows);
        Assert.Equal(expected, evidence.CpuClockColumn);
        Assert.Equal(10.5050m, row.CpuFrameTimeMs);
        Assert.Equal(PresentMonV2DisplayStatus.NotTracked, row.DisplayStatus);
        Assert.Null(row.CpuStartToDisplayMs);
        Assert.Null(row.DisplayedTimeMs);
        Assert.DoesNotContain(raw, OptiJson.Serialize(evidence));
    }

    [Theory]
    [InlineData("NA,NA", PresentMonV2DisplayStatus.Missing)]
    [InlineData("NA,16.0000", PresentMonV2DisplayStatus.Incomplete)]
    [InlineData("12.0000,NA", PresentMonV2DisplayStatus.Incomplete)]
    [InlineData("0.0000,16.0000", PresentMonV2DisplayStatus.Zero)]
    [InlineData("12.0000,0.0000", PresentMonV2DisplayStatus.Zero)]
    public void PartialOrZeroDisplayPairDoesNotBecomeAProvenDisplaySample(string pair, PresentMonV2DisplayStatus status)
    {
        var evidence = Parse(Header + DisplayColumns, Row + "," + pair);
        var row = Assert.Single(evidence.Rows);
        Assert.Equal(status, row.DisplayStatus);
        Assert.Null(row.CpuStartToDisplayMs);
        Assert.Null(row.DisplayedTimeMs);
        Assert.Equal(1, evidence.RowsWithoutDisplayTiming);
        Assert.Equal(status == PresentMonV2DisplayStatus.Zero ? 1 : 0, evidence.ZeroDisplayTimingRows);
        Assert.Equal(10.5050m, row.CpuFrameTimeMs);
    }

    [Fact]
    public void PresentationAndSwapChainIdentitiesRemainSeparateWithoutBeingExported()
    {
        var evidence = Parse(Header, Row,
            "fixture.exe,42,0x2,1.2345,11,7,4",
            "fixture.exe,43,0x1,1.2345,12,8,4",
            "fixture.exe,42,0x00001,1.2345,13,9,4");
        Assert.Equal(new[] { 1, 2, 3, 1 }, evidence.Rows.Select(row => row.Stream));
        Assert.Equal(new[] { 10.5050m, 11m, 12m, 13m }, evidence.Rows.Select(row => row.CpuFrameTimeMs));
    }

    [Theory]
    [InlineData("MsBetweenPresents")]
    [InlineData("MsUntilDisplayed")]
    [InlineData("MsDisplayLatency")]
    [InlineData("CPUFrameTime")]
    [InlineData("Dropped")]
    [InlineData("CPUStartTimeInMs")]
    public void MixedFormatIsRejectedInsteadOfInferringUnits(string column)
    {
        Assert.Throws<InvalidDataException>(() => Parse(Header + "," + column, Row + ",10"));
    }

    [Fact]
    public void ClassicAndModernEvidenceReadersDoNotAcceptEachOthersFormat()
    {
        Assert.Throws<InvalidDataException>(() => Parse("Application,ProcessID,SwapChainAddress,MsBetweenPresents,MsUntilDisplayed",
            "fixture.exe,42,0x1,11,3"));
        var classicReading = Assert.Throws<InvalidDataException>(() => PresentMonCsv.Parse(new StringReader(Header + "\n" + Row)));
        Assert.Contains("MsBetweenPresents", classicReading.Message);
    }

    [Theory]
    [InlineData(",frametime", ",10")]
    [InlineData(",CPUStartQPC", ",123")]
    [InlineData(",DisplayLatency", ",20")]
    [InlineData(",DisplayedTime", ",16")]
    [InlineData(",", ",")]
    public void AmbiguousOrIncompleteHeaderIsRejected(string fields, string values) =>
        Assert.Throws<InvalidDataException>(() => Parse(Header + fields, Row + values));

    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("1e2")]
    [InlineData("-2")]
    [InlineData("1.00001")]
    [InlineData("1.")]
    [InlineData("NA")]
    [InlineData("\"1,5\"")]
    public void InvalidRequiredDurationCannotBecomeAFrame(string frame)
    {
        var error = Assert.Throws<InvalidDataException>(() =>
            Parse(Header, $"fixture.exe,42,0x1,1.2345,{frame},4,2"));
        Assert.Contains("2", error.Message);
        Assert.Contains("FrameTime", error.Message);
        Assert.DoesNotContain("fixture.exe", error.Message);
    }

    [Theory]
    [InlineData("21.0000,broken")]
    [InlineData("21.0000,")]
    [InlineData("21.0000,-1")]
    public void InvalidDisplayDurationIsNotSilentlyReinterpreted(string display) =>
        Assert.Throws<InvalidDataException>(() => Parse(Header + DisplayColumns, Row + "," + display));

    [Theory]
    [InlineData("fixture.exe,42,0x1,1.2345,10,7")]
    [InlineData("fixture.exe,42,0x1,1.2345,10,7,3,extra")]
    [InlineData("\"unclosed.exe,42,0x1,1.2345,10,7,3")]
    [InlineData("unexpected\"quote.exe,42,0x1,1.2345,10,7,3")]
    [InlineData("\"close\"trail,42,0x1,1.2345,10,7,3")]
    [InlineData("fixture.exe,not-a-pid,0x1,1.2345,10,7,3")]
    [InlineData("fixture.exe,42,not-a-swap-chain,1.2345,10,7,3")]
    public void RaggedRowBrokenQuotesOrUnusableStreamIdentityRejectsTheFile(string row) =>
        Assert.Throws<InvalidDataException>(() => Parse(Header, row));

    [Fact]
    public void FrameLabelsStayTypedPerStreamAndDoNotClaimApplicationRendering()
    {
        var evidence = Parse(Header + ",FrameType" + DisplayColumns,
            Row + ",Application,20,16",
            "fixture.exe,43,0x1,1.2345,10,7,3,Intel XeSS-FG,25,16",
            Row + ",AMD AFMF,NA,NA",
            Row + ",Repeated,NA,NA",
            Row + ",private-unknown-label,20,16",
            "fixture.exe,43,0x1,1.2345,10,7,3,AMD FSR-FG,25,16",
            Row + ",NotSet,NA,NA");

        Assert.Equal(new[] { PresentMonV2FrameLabel.ApplicationOrUnclassified, PresentMonV2FrameLabel.DriverOrSdkGenerated,
            PresentMonV2FrameLabel.DriverOrSdkGenerated, PresentMonV2FrameLabel.Repeated, PresentMonV2FrameLabel.Unknown,
            PresentMonV2FrameLabel.DriverOrSdkGenerated, PresentMonV2FrameLabel.Unknown }, evidence.Rows.Select(row => row.ReportedFrameLabel));
        Assert.Equal(new PresentMonV2StreamCoverage(1, 5, 1, 1, 1, 2, 0, 2), evidence.StreamCoverage[0]);
        Assert.Equal(new PresentMonV2StreamCoverage(2, 2, 0, 2, 0, 0, 0, 2), evidence.StreamCoverage[1]);
        Assert.Equal(evidence.RowCount, evidence.StreamCoverage.Sum(stream => stream.RowCount));
        Assert.Equal(PresentMonV2LossStatus.NotTracked, evidence.ReportedLossCoverage.Status);
        var json = OptiJson.Serialize(evidence);
        Assert.DoesNotContain("private-unknown-label", json);
        Assert.DoesNotContain("fixture.exe", json);
        Assert.DoesNotContain("fps", json, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ApplicationOrUnclassified", json);
    }

    [Theory]
    [InlineData("", "", PresentMonV2LossStatus.NotTracked, 0, 0, 1)]
    [InlineData(",EtwEventsLost", ",0", PresentMonV2LossStatus.Unknown, 0, 0, 1)]
    [InlineData(",EtwEventsLost", ",27", PresentMonV2LossStatus.ReportedPositive, 1, 0, 0)]
    [InlineData(",EtwEventsLost,EtwBuffersLost,OverflowedPresents", ",0,0,0", PresentMonV2LossStatus.SampledZerosOnly, 0, 1, 0)]
    [InlineData(",EtwEventsLost,EtwBuffersLost,OverflowedPresents", ",0,NA,0", PresentMonV2LossStatus.Unknown, 0, 0, 1)]
    [InlineData(",EtwEventsLost,EtwBuffersLost,OverflowedPresents", ",0,-1,0", PresentMonV2LossStatus.Unknown, 0, 0, 1)]
    [InlineData(",EtwEventsLost,EtwBuffersLost,OverflowedPresents", ",0,4294967296,0", PresentMonV2LossStatus.Unknown, 0, 0, 1)]
    [InlineData(",EtwEventsLost,EtwBuffersLost,OverflowedPresents", ",0,broken,1", PresentMonV2LossStatus.ReportedPositive, 1, 0, 0)]
    [InlineData(",EtwEventsLost,EtwBuffersLost,OverflowedPresents", ",4294967295,0,0", PresentMonV2LossStatus.ReportedPositive, 1, 0, 0)]
    public void OptionalLossSamplesNeverInferMissingCountersOrTerminalCompleteness(string columns, string rowSuffix,
        PresentMonV2LossStatus expected, int positive, int zero, int unknown)
    {
        var evidence = Parse(Header + columns, Row + rowSuffix);
        Assert.Equal(new PresentMonV2LossCoverage(expected, positive, zero, unknown), evidence.ReportedLossCoverage);
        Assert.Equal(new PresentMonV2StreamCoverage(1, 1, 0, 0, 0, 0, 1, 0), Assert.Single(evidence.StreamCoverage));
        Assert.Equal(PresentMonV2FrameLabel.NotTracked, Assert.Single(evidence.Rows).ReportedFrameLabel);
    }

    [Fact]
    public void PositiveSessionSnapshotDominatesLaterZeroAndUnknownWithoutSummingRepeatedCounters()
    {
        const string loss = ",EtwEventsLost,EtwBuffersLost,OverflowedPresents";
        var evidence = Parse(Header + loss,
            Row + ",123456789,0,0",
            "fixture.exe,43,0x2,1.2345,10,7,3,123456789,0,0",
            Row + ",0,0,0",
            Row + ",0,private-loss-token,0");
        Assert.Equal(new PresentMonV2LossCoverage(PresentMonV2LossStatus.ReportedPositive, 2, 1, 1), evidence.ReportedLossCoverage);
        Assert.Equal(2, evidence.StreamCoverage.Count);
        var json = OptiJson.Serialize(evidence);
        Assert.DoesNotContain("123456789", json);
        Assert.DoesNotContain("private-loss-token", json);
        Assert.DoesNotContain("fixture.exe", json);
    }

    [Theory]
    [InlineData("FrameType")]
    [InlineData("EtwEventsLost")]
    [InlineData("EtwBuffersLost")]
    [InlineData("OverflowedPresents")]
    public void DuplicateOptionalCoverageHeadersAreRejectedRatherThanSelectingOne(string column) =>
        Assert.Throws<InvalidDataException>(() => Parse(Header + "," + column + "," + column.ToLowerInvariant(), Row + ",0,1"));

    [Fact]
    public void LimitsRejectEntireInputWithoutReturningAPartialCapture()
    {
        Assert.Throws<InvalidDataException>(() => Parse(Header));
        Assert.Throws<InvalidDataException>(() => Parse(Header, new string('x', 16_385)));
        using var tooMany = new StringReader(Header + "\n" + string.Concat(Enumerable.Repeat(Row + "\n", PresentMonV2Csv.MaxRows + 1)));
        Assert.Throws<InvalidDataException>(() => PresentMonV2Csv.Parse(tooMany));
    }
}
