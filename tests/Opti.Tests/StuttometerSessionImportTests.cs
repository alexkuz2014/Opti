using System.Text;
using System.Text.Json;
using Opti.Workflow.Stutter;

namespace Opti.Tests;

public sealed class StuttometerSessionImportTests
{
    private static Task<StuttometerImportResult> Read(string json) =>
        StuttometerSessionImport.ReadAsync(new MemoryStream(Encoding.UTF8.GetBytes(json)));

    [Theory]
    [InlineData("\"1.1\"")]
    [InlineData("1.1")]
    public async Task SupportedMarkerShapesCountOnlyRepresentedReports(string marker)
    {
        string details = string.Join(',', Enumerable.Repeat("{}", 498));
        var result = await Read("{\"unmapped_fixture\":{\"count\":1119,\"total_frames\":0,\"duration\":0}," +
            "\"reports\":[{\"nested\":{\"reports\":[{},{}]}},{\"other\":[]}," + details + "],\"session_schema\":" + marker + "}");

        Assert.Equal(StuttometerImportStatus.Success, result.Status);
        var summary = Assert.IsType<StuttometerImportSummary>(result.Summary);
        Assert.Equal("1.1", summary.SchemaVersion);
        Assert.Equal(500, summary.DetailCount);
        Assert.Null(summary.SummaryCount);
        Assert.Null(summary.FramesPerSecond);
    }

    [Theory]
    [InlineData("{\"reports\":[]}")]
    [InlineData("{\"schema\":\"1.1\",\"reports\":[]}")]
    [InlineData("{\"session_schema\":\"v1.1\",\"reports\":[]}")]
    [InlineData("{\"session_schema\":\"1.10\",\"reports\":[]}")]
    [InlineData("{\"session_schema\":1.10,\"reports\":[]}")]
    [InlineData("{\"session_schema\":11e-1,\"reports\":[]}")]
    [InlineData("{\"session_schema\":\"2.1\",\"reports\":[]}")]
    [InlineData("{\"session_schema\":null,\"reports\":[]}")]
    [InlineData("{\"session_schema\":{\"session_schema\":1.1},\"reports\":[]}")]
    public async Task UnknownOrInexactSchemaNeverProducesASummary(string json)
    {
        var result = await Read(json);
        Assert.Equal(StuttometerImportStatus.UnsupportedSchema, result.Status);
        Assert.Null(result.Summary);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{\"session_schema\":\"1.1\"}")]
    [InlineData("{\"session_schema\":\"1.1\",\"reports\":null}")]
    [InlineData("{\"session_schema\":\"1.1\",\"reports\":{}}")]
    [InlineData("{\"session_schema\":\"1.1\",\"reports\":[null]}")]
    [InlineData("{\"session_schema\":\"1.1\",\"reports\":[[{}]]}")]
    [InlineData("{\"session_schema\":1.1,\"session_schema\":1.1,\"reports\":[]}")]
    [InlineData("{\"session_schema\":1.1,\"reports\":[],\"reports\":[]}")]
    [InlineData("{\"session_schema\":1.1,\"data\":{\"reports\":[]}}")]
    public async Task OnlyUnambiguousGuiEnvelopeAndObjectDetailItemsAreAccepted(string json)
    {
        var result = await Read(json);
        Assert.Equal(StuttometerImportStatus.InvalidShape, result.Status);
        Assert.Null(result.Summary);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  \r\n")]
    [InlineData("{\"session_schema\":1.1,\"reports\":[{}]")]
    [InlineData("{\"session_schema\":1.1,\"reports\":[],}")]
    [InlineData("{\"session_schema\":1.1,\"reports\":[]}\n{\"summary\":{}}")]
    [InlineData("{\"session_schema\":1.1,\"reports\":[],\"fixture\":NaN}")]
    public async Task MalformedJsonAndMultiDocumentInputNeverProducesASummary(string json)
    {
        var result = await Read(json);
        Assert.Equal(StuttometerImportStatus.InvalidJson, result.Status);
        Assert.Null(result.Summary);
    }

    [Theory]
    [InlineData("""{"session_schema":"1.\ud800","reports":[]}""")]
    [InlineData("""{"\ud800":"fixture","session_schema":1.1,"reports":[]}""")]
    public async Task InvalidUnicodeTextIsAJsonErrorWithoutAProjectedSummary(string json)
    {
        var result = await Read(json);
        Assert.Equal(new StuttometerImportResult(StuttometerImportStatus.InvalidJson), result);
    }

    [Fact]
    public async Task ValidEscapedSchemaAndPropertyNamesStillUseDecodedEquality()
    {
        var result = await Read("""{"session_schem\u0061":"1\u002e1","report\u0073":[{}]}""");
        Assert.Equal(StuttometerImportStatus.Success, result.Status);
        Assert.Equal(1, result.Summary!.DetailCount);
    }

    [Fact]
    public async Task UnrelatedStreamStateFailureIsNotClassifiedAsInvalidJson()
    {
        using var stream = new FragmentedStream([], 4, () => throw new InvalidOperationException("fixture stream"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => StuttometerSessionImport.ReadAsync(stream));
    }

    [Fact]
    public async Task FragmentedNonseekableUtf8WithBomAndNestedContentDoesNotLeakInput()
    {
        const string privateMarker = "private-fixture-marker";
        byte[] bom = [0xef, 0xbb, 0xbf];
        var json = "{\"session_schema\":\"1.1\",\"reports\":[{" +
            "\"fixture\":[{\"path\":\"C:\\\\fixture\\\\" + privateMarker + "\",\"hostname\":\"fixture-host\", " +
            "\"cmd\":\"fixture-only\",\"sid\":\"fixture-sid\",\"name\":\"проверка 🧪\"}]}],\"fps\":120}";
        using var stream = new FragmentedStream([.. bom, .. Encoding.UTF8.GetBytes(json)], 1);
        var result = await StuttometerSessionImport.ReadAsync(stream);

        Assert.Equal(StuttometerImportStatus.Success, result.Status);
        Assert.Equal(1, result.Summary!.DetailCount);
        Assert.Null(result.Summary.FramesPerSecond);
        Assert.True(stream.CanRead);
        using var output = JsonDocument.Parse(JsonSerializer.Serialize(result));
        var summary = output.RootElement.GetProperty("Summary");
        Assert.Equal(new[] { "DetailCount", "ExportedUtc", "FramesPerSecond", "IsPartial", "ReportedBenchmark", "SchemaVersion", "SummaryCount", "ToolVersion" },
            summary.EnumerateObject().Select(x => x.Name).Order(StringComparer.Ordinal));
        string returned = output.RootElement.GetRawText();
        foreach (var forbidden in new[] { privateMarker, "fixture-host", "fixture-only", "fixture-sid", "проверка" })
            Assert.DoesNotContain(forbidden, returned);
    }

    [Fact]
    public async Task NonUtf8InputIsRejectedWithoutExposingTheToken()
    {
        byte[] invalid = [.. "{\"session_schema\":1.1,\"reports\":[{\"fixture\":\""u8, 0xff, .. "\"}]}"u8];
        using var stream = new MemoryStream(invalid);
        Assert.Equal(new StuttometerImportResult(StuttometerImportStatus.InvalidJson),
            await StuttometerSessionImport.ReadAsync(stream));
    }

    [Fact]
    public async Task EmptyReportsAreARealZeroNotMissingSummaryOrFrames()
    {
        var result = await Read("{\"session_schema\":1.1,\"reports\":[]}");
        Assert.Equal(StuttometerImportStatus.Success, result.Status);
        Assert.Equal(0, result.Summary!.DetailCount);
        Assert.Null(result.Summary.SummaryCount);
        Assert.Null(result.Summary.FramesPerSecond);
    }

    [Fact]
    public async Task VersionedMetadataProjectsOnlyConfirmedFieldsAcrossFragmentsAndArbitraryOrder()
    {
        const string json = """
            {"benchmark_summary": {"total_frames": 240, "total_triggers": 7, "duration_ms": 4000.5,
                "ignored": {"total_triggers": 9999, "schema_version": "other"}, "target_pid": 42,
                "schema_version": "1.5"}, "reports": [{"total_triggers": 5},{},{}], "exported_utc": "2031-02-03T04:05:06.1234567Z",
                "tool_version": "0.16.2", "session_schema": "1.1"}
            """;
        using var stream = new FragmentedStream(Encoding.UTF8.GetBytes(json), 3);
        var result = await StuttometerSessionImport.ReadAsync(stream);
        Assert.Equal(StuttometerImportStatus.Success, result.Status);
        var summary = Assert.IsType<StuttometerImportSummary>(result.Summary);
        Assert.Equal(3, summary.DetailCount);
        Assert.Equal(7, summary.SummaryCount);
        Assert.Null(summary.IsPartial);
        Assert.Equal("0.16.2", summary.ToolVersion);
        Assert.Equal(new DateTimeOffset(2031, 2, 3, 4, 5, 6, TimeSpan.Zero).AddTicks(1234567), summary.ExportedUtc);
        Assert.Null(summary.FramesPerSecond);
        var benchmark = Assert.IsType<StuttometerReportedBenchmark>(summary.ReportedBenchmark);
        Assert.Equal(StuttometerReportScope.SingleTargetReported, benchmark.TargetScope);
        Assert.Equal(240L, benchmark.FrameCount);
        Assert.Equal(4000.5, benchmark.FrameSeriesDurationMs);
        Assert.Null(benchmark.Hypotheses);
        Assert.Null(benchmark.Attributions);
    }

    [Theory]
    [InlineData("2031-02-03T04:05:06Z", 0)]
    [InlineData("2031-02-03T04:05:06.1Z", 1000000)]
    [InlineData("2031-02-03T04:05:06.00001Z", 100)]
    public async Task ExportTimestampIsAValidatedUtcInstant(string timestamp, long ticks)
    {
        var result = await Read("{\"session_schema\":1.1,\"reports\":[],\"exported_utc\":" + JsonSerializer.Serialize(timestamp) + "}");
        Assert.Equal(StuttometerImportStatus.Success, result.Status);
        Assert.Equal(new DateTimeOffset(2031, 2, 3, 4, 5, 6, TimeSpan.Zero).AddTicks(ticks), result.Summary!.ExportedUtc);
        Assert.Equal(TimeSpan.Zero, result.Summary.ExportedUtc!.Value.Offset);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(2, 2)]
    [InlineData(1_000_000_000, 3)]
    public async Task IndependentCountsPreserveZeroAndNeverClaimCoverage(int total, int details)
    {
        var result = await Read("{\"session_schema\":1.1,\"benchmark_summary\":{\"schema_version\":\"1.5\",\"total_triggers\":" +
            total.ToString(System.Globalization.CultureInfo.InvariantCulture) + ",\"total_frames\":0,\"target_pid\":0,\"duration_ms\":0},\"reports\":[" +
            string.Join(',', Enumerable.Repeat("{}", details)) + "]}");
        Assert.Equal(StuttometerImportStatus.Success, result.Status);
        Assert.Equal((long)total, result.Summary!.SummaryCount);
        Assert.Equal(details, result.Summary.DetailCount);
        Assert.Null(result.Summary.IsPartial);
        Assert.Null(result.Summary.FramesPerSecond);
    }

    [Theory]
    [InlineData("""{"schema_version":"2.0","total_triggers":0}""")]
    [InlineData("""{"total_triggers":0}""")]
    [InlineData("""{"schema_version":"1.5"}""")]
    public async Task UnconfirmedSummaryVersionOrAbsentCountNeverBecomesACoverageClaim(string benchmark)
    {
        var result = await Read("{\"session_schema\":\"1.1\",\"tool_version\":\"fixture-private-unknown-tool\",\"benchmark_summary\":" + benchmark + ",\"reports\":[{}]}");
        Assert.Equal(StuttometerImportStatus.Success, result.Status);
        Assert.Equal(1, result.Summary!.DetailCount);
        Assert.Null(result.Summary.SummaryCount);
        Assert.Null(result.Summary.IsPartial);
        Assert.Null(result.Summary.ToolVersion);
        Assert.Null(result.Summary.ExportedUtc);
        Assert.DoesNotContain("fixture-private-unknown-tool", JsonSerializer.Serialize(result));
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("1e200")]
    [InlineData("1000000001")]
    [InlineData("null")]
    [InlineData("\"5\"")]
    public async Task MalformedOrOutOfRangeTriggerCountsNeverProduceMetadata(string count)
    {
        var result = await Read("{\"session_schema\":1.1,\"reports\":[],\"benchmark_summary\":{\"schema_version\":\"1.5\",\"total_triggers\":" + count + "}}");
        Assert.Equal(new StuttometerImportResult(StuttometerImportStatus.InvalidShape), result);
    }

    [Theory]
    [InlineData("total_frames", "-1")]
    [InlineData("total_frames", "1000000001")]
    [InlineData("total_frames", "1.2")]
    [InlineData("duration_ms", "-0.1")]
    [InlineData("duration_ms", "2592000001")]
    [InlineData("duration_ms", "1e400")]
    [InlineData("duration_ms", "null")]
    [InlineData("target_pid", "-1")]
    [InlineData("target_pid", "4294967296")]
    [InlineData("schema_version", "1.5")]
    public async Task OtherRecognizedBenchmarkFieldsMustBeValidEvenThoughNotExposed(string key, string value)
    {
        var result = await Read("{\"session_schema\":1.1,\"reports\":[],\"benchmark_summary\":{\"" + key + "\":" + value + "}}");
        Assert.Equal(new StuttometerImportResult(StuttometerImportStatus.InvalidShape), result);
    }

    [Theory]
    [InlineData("2031-02-29T04:05:06Z")]
    [InlineData("2031-02-03T04:05:06")]
    [InlineData("2031-02-03T04:05:06+00:00")]
    [InlineData("2031-02-03T04:05:06.12345678Z")]
    [InlineData("2031-02-03T04:05:06.Z")]
    [InlineData("2031-02-03T04:05:06Z ")]
    public async Task InvalidOrNonUtcTimestampIsNeverRecastAsALocalTime(string timestamp)
    {
        var result = await Read("{\"session_schema\":1.1,\"reports\":[],\"exported_utc\":" + JsonSerializer.Serialize(timestamp) + "}");
        Assert.Equal(new StuttometerImportResult(StuttometerImportStatus.InvalidShape), result);
    }

    [Theory]
    [InlineData("\"benchmark_summary\":null")]
    [InlineData("\"tool_version\":1")]
    [InlineData("\"exported_utc\":null")]
    [InlineData("\"tool_version\":\"0.16.2\",\"tool_version\":\"0.16.2\"")]
    [InlineData("\"benchmark_summary\":{},\"benchmark_summary\":{}")]
    [InlineData("\"benchmark_summary\":{\"schema_version\":\"1.5\",\"schema_version\":\"1.5\"}")]
    [InlineData("\"benchmark_summary\":{\"total_triggers\":0,\"total_triggers\":0}")]
    [InlineData("\"benchmark_summary\":{\"total_frames\":0,\"total_frames\":0}")]
    [InlineData("\"benchmark_summary\":{\"duration_ms\":0,\"duration_ms\":0}")]
    [InlineData("\"benchmark_summary\":{\"target_pid\":0,\"target_pid\":0}")]
    [InlineData("\"exported_utc\":\"2031-02-03T04:05:06Z\",\"exported_utc\":\"2031-02-03T04:05:06Z\"")]
    public async Task ConflictingOrWrongTypedVerifiedMetadataIsNotSilentlyAccepted(string fields)
    {
        var result = await Read("{\"session_schema\":1.1,\"reports\":[]," + fields + "}");
        Assert.Equal(new StuttometerImportResult(StuttometerImportStatus.InvalidShape), result);
    }

    [Theory]
    // Independent synthetic populations: audio accounts for the numerical difference in one case;
    // target/context filtering can make the populations differ even when audio is absent or not equal.
    [InlineData(12, 9, 3)]
    [InlineData(14, 9, 2)]
    [InlineData(4, 0, 0)]
    [InlineData(9, 9, 2)]
    public async Task MoreOrEqualExportedObjectsThanBenchmarkTriggersIsNotInvalidOrComplete(int details, int triggers, int audio)
    {
        var result = await Read("{\"session_schema\":\"1.1\",\"benchmark_summary\":{\"schema_version\":\"1.5\",\"total_triggers\":" +
            triggers + ",\"audio_glitches_detected\":" + audio + ",\"total_frames\":0,\"duration_ms\":0,\"target_pid\":0},\"reports\":[" +
            string.Join(',', Enumerable.Repeat("{}", details)) + "]}");
        Assert.Equal(StuttometerImportStatus.Success, result.Status);
        Assert.Equal(details, result.Summary!.DetailCount);
        Assert.Equal((long)triggers, result.Summary.SummaryCount);
        Assert.Equal((long)audio, result.Summary.ReportedBenchmark!.AudioGlitchCount);
        Assert.Null(result.Summary.IsPartial);
        Assert.Null(result.Summary.FramesPerSecond);
        Assert.Null(result.Summary.ReportedBenchmark.FrameSeriesDurationMs);
    }

    [Fact]
    public async Task ReportedCategoriesAndScopeRemainSeparateFromEvidenceAndPrivateFields()
    {
        const string input = """
            {"session_schema":"1.1","reports":[{"diagnoses":[{"hypothesis":"gpu_pipeline_stall","count":9999}]}],
             "benchmark_summary":{"culprits":[
               {"hypothesis":"gpu_pipeline_stall","count":8,"top_driver":"private-driver-name","avg_confidence_pct":99,
                 "nested":{"hypothesis":"disk_io_stall","count":9999}},
               {"hypothesis":"virtual_memory_allocation_stall","count":2},
               {"hypothesis":"private-unknown-label","count":1},
               {"hypothesis":"Other","count":1}],
               "tag_stats":[{"tag":"GAME_ENGINE","count":9},{"tag":"EXTERNAL_CONTENTION","count":2}],
               "target_process":"private-process-name","target_pid":0,"total_frames":0,"duration_ms":0,
               "audio_glitches_detected":3,"judder_episodes":1,"total_triggers":12,"schema_version":"1.5"}}
            """;
        using var stream = new FragmentedStream(Encoding.UTF8.GetBytes(input), 5);
        var result = await StuttometerSessionImport.ReadAsync(stream);
        Assert.Equal(StuttometerImportStatus.Success, result.Status);
        Assert.Equal(1, result.Summary!.DetailCount);
        Assert.Equal(12L, result.Summary.SummaryCount);
        Assert.Null(result.Summary.FramesPerSecond);
        var b = Assert.IsType<StuttometerReportedBenchmark>(result.Summary.ReportedBenchmark);
        Assert.Equal(StuttometerReportScope.NoFixedTarget, b.TargetScope);
        Assert.Equal(0L, b.FrameCount);
        Assert.Null(b.FrameSeriesDurationMs);
        Assert.Equal(3L, b.AudioGlitchCount);
        Assert.Equal(1L, b.JudderEpisodeCount);
        Assert.Equal(StuttometerReportedCountsStatus.Reported, b.Hypotheses!.Status);
        Assert.Equal(1, b.Hypotheses.OmittedUnknownRows);
        Assert.Equal(new[] {
            new StuttometerReportedCategoryCount(StuttometerReportedCategory.GpuPipelineStall, 8),
            new StuttometerReportedCategoryCount(StuttometerReportedCategory.VirtualMemoryAllocationStall, 2),
            new StuttometerReportedCategoryCount(StuttometerReportedCategory.OtherHypothesis, 1),
        }, b.Hypotheses.Rows);
        Assert.Equal(new[] {
            new StuttometerReportedCategoryCount(StuttometerReportedCategory.GameEngine, 9),
            new StuttometerReportedCategoryCount(StuttometerReportedCategory.ExternalContention, 2),
        }, b.Attributions!.Rows);
        string published = JsonSerializer.Serialize(result);
        foreach (string forbidden in new[] { "private-", "target_pid", "target_process", "driver", "confidence", "9999" })
            Assert.DoesNotContain(forbidden, published, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("""[{"hypothesis":"gpu_pipeline_stall","count":1},{"hypothesis":"gpu_pipeline_stall","count":1}]""")]
    [InlineData("""[{"hypothesis":"gpu_pipeline_stall","count":11}]""")]
    [InlineData("""[{"hypothesis":"gpu_pipeline_stall","count":1,"count":2}]""")]
    [InlineData("""[{"hypothesis":"gpu_pipeline_stall"}]""")]
    [InlineData("""[{"hypothesis":"gpu_pipeline_stall","count":-1}]""")]
    [InlineData("""[{"hypothesis":"gpu_pipeline_stall","count":"1"}]""")]
    [InlineData("""[{"hypothesis":3,"count":1}]""")]
    [InlineData("""[{"hypothesis":"gpu_pipeline_stall","count":5},{"hypothesis":"private-unknown","count":7}]""")]
    [InlineData("""[[]]""")]
    [InlineData("""{}""")]
    public async Task InvalidOrContradictoryReportedCategoryTableDoesNotPublishPrefix(string table)
    {
        var result = await Read("{\"session_schema\":1.1,\"reports\":[],\"benchmark_summary\":{\"schema_version\":\"1.5\",\"total_triggers\":10,\"culprits\":" + table + "}}");
        Assert.Equal(StuttometerImportStatus.Success, result.Status);
        var counts = result.Summary!.ReportedBenchmark!.Hypotheses!;
        Assert.Equal(StuttometerReportedCountsStatus.MalformedOrOverLimit, counts.Status);
        Assert.Null(counts.Rows);
        Assert.Null(counts.OmittedUnknownRows);
        Assert.Null(result.Summary.FramesPerSecond);
    }

    [Fact]
    public async Task CategoryRowBoundIncludesUnknownLabelsWithoutRetainingThem()
    {
        var row = """{"hypothesis":"private-unmapped","count":0}""";
        string table = "[" + string.Join(',', Enumerable.Repeat(row, StuttometerSessionImport.MaximumClassificationRows + 1)) + "]";
        var result = await Read("{\"session_schema\":1.1,\"reports\":[],\"benchmark_summary\":{\"schema_version\":\"1.5\",\"total_triggers\":0,\"culprits\":" + table + "}}");
        Assert.Equal(StuttometerImportStatus.Success, result.Status);
        Assert.Equal(StuttometerReportedCountsStatus.MalformedOrOverLimit, result.Summary!.ReportedBenchmark!.Hypotheses!.Status);
        Assert.DoesNotContain("private-unmapped", JsonSerializer.Serialize(result));
    }

    [Fact]
    public async Task UnconfirmedBenchmarkVersionDoesNotPromoteScopeOrCategoryRows()
    {
        var result = await Read("""
            {"session_schema":"1.1","reports":[{}],"benchmark_summary":{"schema_version":"1.6",
              "target_pid":42,"total_frames":20,"duration_ms":50,"total_triggers":3,
              "culprits":[{"hypothesis":"gpu_pipeline_stall","count":3}]}}
            """);
        Assert.Equal(StuttometerImportStatus.Success, result.Status);
        Assert.Null(result.Summary!.ReportedBenchmark);
        Assert.Null(result.Summary.FramesPerSecond);
        Assert.Null(result.Summary.SummaryCount);
    }

    [Fact]
    public async Task DepthLimitAppliesEvenInsideIgnoredMetadata()
    {
        int depth = StuttometerSessionImport.MaximumDepth + 1;
        var result = await Read("{\"session_schema\":1.1,\"reports\":[{\"fixture\":" +
            new string('[', depth) + "0" + new string(']', depth) + "}]}");
        Assert.Equal(new StuttometerImportResult(StuttometerImportStatus.InvalidJson), result);
    }

    [Theory]
    [InlineData(0, StuttometerImportStatus.Success)]
    [InlineData(1, StuttometerImportStatus.TooManyReports)]
    public async Task DetailCountLimitNeverSilentlyTruncates(int extra, StuttometerImportStatus expected)
    {
        var reports = string.Join(',', Enumerable.Repeat("{}", StuttometerSessionImport.MaximumReports + extra));
        var result = await Read("{\"session_schema\":1.1,\"reports\":[" + reports + "]}");
        Assert.Equal(expected, result.Status);
        Assert.Equal(extra == 0 ? StuttometerSessionImport.MaximumReports : (int?)null, result.Summary?.DetailCount);
    }

    [Fact]
    public async Task ByteLimitAppliesToStreamingInputWithoutLengthAfterValidPrefix()
    {
        byte[] prefix = "{\"session_schema\":1.1,\"reports\":[]}"u8.ToArray();
        using var stream = new GeneratedStream(prefix, " "u8.ToArray(),
            StuttometerSessionImport.MaximumBytes + 30L - prefix.Length, [], false, 5431);
        var result = await StuttometerSessionImport.ReadAsync(stream);

        Assert.Equal(new StuttometerImportResult(StuttometerImportStatus.TooLarge), result);
        Assert.Equal(StuttometerSessionImport.MaximumBytes + 1L, stream.BytesRead);
    }

    [Fact]
    public async Task ExactFileLimitAndCurrentPositionAreAcceptedWhenJsonIsComplete()
    {
        byte[] prefix = "offset:{\"session_schema\":1.1,\"reports\":[]}"u8.ToArray();
        using var stream = new GeneratedStream(prefix, " "u8.ToArray(),
            StuttometerSessionImport.MaximumBytes + 7L - prefix.Length, [], true, 16 * 1024);
        stream.Position = 7;
        var progress = new List<StuttometerImportProgress>();
        var result = await StuttometerSessionImport.ReadAsync(stream, new InlineProgress(progress.Add), CancellationToken.None);
        Assert.Equal(StuttometerImportStatus.Success, result.Status);
        Assert.Equal(stream.Length, stream.Position);
        Assert.Equal(new StuttometerImportProgress(0, StuttometerSessionImport.MaximumBytes), progress[0]);
        Assert.Equal(new StuttometerImportProgress(StuttometerSessionImport.MaximumBytes, StuttometerSessionImport.MaximumBytes), progress[^1]);
        Assert.InRange(progress.Count, 2, 65);
        Assert.All(progress.Zip(progress.Skip(1)), pair => Assert.True(pair.First.BytesRead < pair.Second.BytesRead));
    }

    [Fact]
    public async Task SeekableFileOverLimitIsRejectedBeforeReadingAnyBytes()
    {
        byte[] prefix = "{\"session_schema\":1.1,\"reports\":[]}"u8.ToArray();
        using var input = new GeneratedStream(prefix, " "u8.ToArray(),
            StuttometerSessionImport.MaximumBytes + 1L - prefix.Length, [], true, 4096);
        Assert.Equal(new StuttometerImportResult(StuttometerImportStatus.TooLarge), await StuttometerSessionImport.ReadAsync(input));
        Assert.Equal(0L, input.BytesRead);
    }

    [Fact]
    public async Task VeryLongSingleTokenCannotExpandStreamingBufferIndefinitely()
    {
        var result = await Read("{\"session_schema\":1.1,\"reports\":[],\"fixture\":\"" +
            new string('x', StuttometerSessionImport.MaximumTokenBufferBytes + 1) + "\"}");
        Assert.Equal(new StuttometerImportResult(StuttometerImportStatus.TokenTooLarge), result);
    }

    [Fact]
    public async Task GlobalTokenBudgetAppliesToIgnoredJsonWithoutPublishingPartialSummary()
    {
        using var input = new GeneratedStream("{\"session_schema\":1.1,\"reports\":[],\"fixture\":["u8.ToArray(),
            "0,"u8.ToArray(), StuttometerSessionImport.MaximumTokens, "0]}"u8.ToArray(), false, 16384);
        var result = await StuttometerSessionImport.ReadAsync(input);
        Assert.Equal(new StuttometerImportResult(StuttometerImportStatus.TooManyTokens), result);
        Assert.True(input.BytesRead < StuttometerSessionImport.MaximumBytes);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public async Task ChangedSeekableSourceRejectsEvenOtherwiseCompleteJson(int delta)
    {
        byte[] prefix = "{\"session_schema\":1.1,\"reports\":[]}"u8.ToArray();
        using var input = new GeneratedStream(prefix, " "u8.ToArray(), 1024, [], true, 4096);
        input.AfterRead = (source, bytes) =>
        {
            if (bytes == 0) source.ReportedLength += delta;
        };
        var result = await StuttometerSessionImport.ReadAsync(input);
        Assert.Equal(new StuttometerImportResult(StuttometerImportStatus.SourceChanged), result);
    }

    [Fact]
    public async Task BoundedProgressCanCancelAStreamingReadWithoutPublishingPrefix()
    {
        byte[] prefix = "{\"session_schema\":1.1,\"reports\":[]}"u8.ToArray();
        using var input = new GeneratedStream(prefix, " "u8.ToArray(), 12 * 1024 * 1024, [], false, 4096);
        using var cancel = new CancellationTokenSource();
        var reports = new List<StuttometerImportProgress>();
        var progress = new InlineProgress(p =>
        {
            reports.Add(p);
            if (p.BytesRead >= 1024 * 1024) cancel.Cancel();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => StuttometerSessionImport.ReadAsync(input, progress, cancel.Token));
        Assert.All(reports, p => Assert.Null(p.TotalBytes));
        Assert.InRange(input.BytesRead, 1024 * 1024L, 1024 * 1024L + 4096);
        Assert.True(input.CanRead);
    }

    // Repeat an explicitly synthetic byte pattern on demand. The 64 MiB boundary tests
    // do not allocate another 64 MiB array/MemoryStream or depend on the input filesystem.
    private sealed class InlineProgress(Action<StuttometerImportProgress> report) : IProgress<StuttometerImportProgress>
    {
        public void Report(StuttometerImportProgress value) => report(value);
    }

    private sealed class GeneratedStream(byte[] prefix, byte[] pattern, long repeats, byte[] suffix, bool seekable, int maximumChunk) : Stream
    {
        private readonly long _dataLength = prefix.Length + pattern.Length * repeats + suffix.Length;
        private long _position;
        public long ReportedLength { get; set; } = prefix.Length + pattern.Length * repeats + suffix.Length;
        public long BytesRead { get; private set; }
        public Action<GeneratedStream, int>? AfterRead { get; set; }
        public override bool CanRead => true;
        public override bool CanSeek => seekable;
        public override bool CanWrite => false;
        public override long Length => seekable ? ReportedLength : throw new NotSupportedException();
        public override long Position
        {
            get => seekable ? _position : throw new NotSupportedException();
            set { if (!seekable || value < 0 || value > _dataLength) throw new NotSupportedException(); _position = value; }
        }
        public override int Read(byte[] buffer, int offset, int count) => Fill(buffer.AsSpan(offset, count));
        private int Fill(Span<byte> buffer)
        {
            int take = (int)Math.Min(Math.Min(buffer.Length, maximumChunk), _dataLength - _position);
            int i = 0;
            while (i < take)
            {
                if (_position < prefix.Length)
                {
                    int n = (int)Math.Min(take - i, prefix.Length - _position);
                    prefix.AsSpan((int)_position, n).CopyTo(buffer[i..]); i += n; _position += n; continue;
                }
                long relative = _position - prefix.Length, patternSize = pattern.Length * repeats;
                if (relative < patternSize)
                {
                    int n = (int)Math.Min(take - i, patternSize - relative);
                    if (pattern.Length == 1) buffer.Slice(i, n).Fill(pattern[0]);
                    else for (int j = 0; j < n; j++) buffer[i + j] = pattern[(int)((relative + j) % pattern.Length)];
                    i += n; _position += n; continue;
                }
                int tail = (int)Math.Min(take - i, _dataLength - _position);
                suffix.AsSpan((int)(relative - patternSize), tail).CopyTo(buffer[i..]);
                i += tail; _position += tail;
            }
            BytesRead += take;
            AfterRead?.Invoke(this, take);
            return take;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Fill(buffer.Span));
        }
        public override long Seek(long offset, SeekOrigin origin)
        {
            Position = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => _position + offset, SeekOrigin.End => _dataLength + offset, _ => throw new ArgumentOutOfRangeException(nameof(origin)) };
            return _position;
        }
        public override void Flush() => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task CancellationPropagatesWithoutTakingOwnershipOfInput()
    {
        using var stop = new CancellationTokenSource();
        using var stream = new FragmentedStream("{\"session_schema\":1.1,\"reports\":[]}"u8.ToArray(), 4, stop.Cancel);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => StuttometerSessionImport.ReadAsync(stream, stop.Token));
        Assert.True(stream.CanRead);
        Assert.Equal(4, stream.BytesRead);
    }

    private sealed class FragmentedStream(byte[] content, int maximumChunk, Action? afterRead = null) : Stream
    {
        private bool _disposed;
        public int BytesRead { get; private set; }
        public override bool CanRead => !_disposed;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int take = Math.Min(Math.Min(buffer.Length, maximumChunk), content.Length - BytesRead);
            content.AsSpan(BytesRead, take).CopyTo(buffer.Span);
            BytesRead += take;
            afterRead?.Invoke();
            return ValueTask.FromResult(take);
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { _disposed = true; base.Dispose(disposing); }
    }
}
