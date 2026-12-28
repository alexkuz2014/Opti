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
        Assert.Equal(new[] { "DetailCount", "ExportedUtc", "FramesPerSecond", "IsPartial", "SchemaVersion", "SummaryCount", "ToolVersion" },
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
        Assert.True(summary.IsPartial);
        Assert.Equal("0.16.2", summary.ToolVersion);
        Assert.Equal(new DateTimeOffset(2031, 2, 3, 4, 5, 6, TimeSpan.Zero).AddTicks(1234567), summary.ExportedUtc);
        Assert.Null(summary.FramesPerSecond);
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
    public async Task CountBasedCoveragePreservesZeroAndDistinguishesPartialDetails(int total, int details)
    {
        var result = await Read("{\"session_schema\":1.1,\"benchmark_summary\":{\"schema_version\":\"1.5\",\"total_triggers\":" +
            total.ToString(System.Globalization.CultureInfo.InvariantCulture) + ",\"total_frames\":0,\"target_pid\":0,\"duration_ms\":0},\"reports\":[" +
            string.Join(',', Enumerable.Repeat("{}", details)) + "]}");
        Assert.Equal(StuttometerImportStatus.Success, result.Status);
        Assert.Equal((long)total, result.Summary!.SummaryCount);
        Assert.Equal(details, result.Summary.DetailCount);
        Assert.Equal(total > details, result.Summary.IsPartial);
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

    [Fact]
    public async Task DeclaredKnownTotalCannotBeLessThanRepresentedDetailCount()
    {
        var result = await Read("""{"session_schema":"1.1","benchmark_summary":{"schema_version":"1.5","total_triggers":1},"reports":[{},{}]}""");
        Assert.Equal(new StuttometerImportResult(StuttometerImportStatus.InvalidShape), result);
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
        byte[] bytes = new byte[StuttometerSessionImport.MaximumBytes + 30];
        Array.Fill(bytes, (byte)' ');
        prefix.CopyTo(bytes, 0);
        using var stream = new FragmentedStream(bytes, 5431);
        var result = await StuttometerSessionImport.ReadAsync(stream);

        Assert.Equal(new StuttometerImportResult(StuttometerImportStatus.TooLarge), result);
        Assert.Equal(StuttometerSessionImport.MaximumBytes + 1, stream.BytesRead);
    }

    [Fact]
    public async Task ExactFileLimitAndCurrentPositionAreAcceptedWhenJsonIsComplete()
    {
        using var stream = new MemoryStream(StuttometerSessionImport.MaximumBytes + 7);
        stream.Write("offset:"u8);
        stream.Write("{\"session_schema\":1.1,\"reports\":[]}"u8);
        byte[] tail = new byte[checked(StuttometerSessionImport.MaximumBytes + 7 - (int)stream.Position)];
        Array.Fill(tail, (byte)' ');
        stream.Write(tail);
        stream.Position = 7;
        var result = await StuttometerSessionImport.ReadAsync(stream);
        Assert.Equal(StuttometerImportStatus.Success, result.Status);
        Assert.Equal(stream.Length, stream.Position);
    }

    [Fact]
    public async Task VeryLongSingleTokenCannotExpandStreamingBufferIndefinitely()
    {
        var result = await Read("{\"session_schema\":1.1,\"reports\":[],\"fixture\":\"" +
            new string('x', StuttometerSessionImport.MaximumTokenBufferBytes + 1) + "\"}");
        Assert.Equal(new StuttometerImportResult(StuttometerImportStatus.TooLarge), result);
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
