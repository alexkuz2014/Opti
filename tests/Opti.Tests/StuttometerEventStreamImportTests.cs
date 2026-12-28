using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Opti.Workflow.Stutter;
using Status = Opti.Workflow.Stutter.StuttometerEventStreamImportStatus;

namespace Opti.Tests;

public sealed class StuttometerEventStreamImportTests
{
    // Synthetic protocol records, not an upstream recording or test vector.
    private static readonly ulong FixtureUtc = (ulong)new DateTime(2040, 5, 6, 7, 8, 9, DateTimeKind.Utc).ToFileTimeUtc();
    private static string Meta(ulong qpc = 17_000, ulong frequency = 12_345, ulong? utc = null) => JsonSerializer.Serialize(new
    {
        v = 3, type = "meta", time_domain = "qpc", qpc_freq = frequency, sync_qpc = qpc, sync_utc = utc ?? FixtureUtc,
    });
    private static string Event(ulong tick = 17_001, string category = "AUDIO") => JsonSerializer.Serialize(new
    {
        v = 3, ts_qpc = tick, cat = category, id = 9, op = 1, pid = 24680, tid = 13579,
        cpu = 7, dur_us = 321, aux = 975318642UL, flags = 4, p = 864209753UL,
    });
    private static Task<StuttometerEventStreamImportResult> Read(params string[] rows) => ReadText(string.Join('\n', rows) + "\n");
    private static Task<StuttometerEventStreamImportResult> ReadText(string json) =>
        StuttometerEventStreamImport.ReadAsync(new MemoryStream(Encoding.UTF8.GetBytes(json)));

    [Fact]
    public async Task ValidLinesAreCountedButNoRawIdentityOrCaptureClaimIsReturned()
    {
        string unknown = "fixture-private-category";
        string text = string.Join("\r\n", Meta(), Event(category: "DISK"), Event(17_002, "DISK"),
            Event(17_003, "AUDIO"), Event(17_004, "UNKNOWN"), Event(17_005, unknown)) + "\r\n";
        using var stream = new FragmentedStream([0xef, 0xbb, 0xbf, .. Encoding.UTF8.GetBytes(text)], 1);
        var result = await StuttometerEventStreamImport.ReadAsync(stream);

        Assert.Equal(Status.Success, result.Status);
        var summary = Assert.IsType<StuttometerEventStreamSummary>(result.Summary);
        Assert.Equal(6, summary.RowCount);
        Assert.Equal(1, summary.MetadataRows);
        Assert.Equal(5, summary.EventRows);
        Assert.Equal(2, summary.UnknownCategoryRows);
        Assert.Equal(new[] { new StuttometerEventCategoryCount("AUDIO", 1), new StuttometerEventCategoryCount("DISK", 2) }, summary.CategoryCounts);
        Assert.Equal(12345UL, summary.QpcFrequency);
        Assert.Equal(0, summary.EventsWithoutUsableClock);
        Assert.Equal(0, summary.EventsWithoutTimestamp);
        Assert.Equal(1, summary.ClockSegments);
        Assert.Equal(0, summary.TimestampRegressions);
        Assert.False(summary.MissingFinalLineTerminator);
        Assert.False(summary.CanAuthorizeActions);
        Assert.Null(summary.CaptureComplete);
        Assert.Null(summary.ReportedLostEvents);
        Assert.Null(summary.FramesPerSecond);
        Assert.True(stream.CanRead);
        string serialized = JsonSerializer.Serialize(summary);
        foreach (string forbidden in new[] { unknown, "24680", "13579", "975318642", "864209753", FixtureUtc.ToString() })
            Assert.DoesNotContain(forbidden, serialized);
        using var projected = JsonDocument.Parse(serialized);
        Assert.Equal(new[] { "CanAuthorizeActions", "CaptureComplete", "CategoryCounts", "ClockDiscontinuities", "ClockSegments", "EventRows",
                "EventsWithoutTimestamp", "EventsWithoutUsableClock", "FramesPerSecond", "MetadataRows", "MissingFinalLineTerminator", "QpcFrequency",
                "ReportedLostEvents", "RowCount", "SchemaVersion", "Source", "TimestampRegressions", "UnknownCategoryRows", "UnusableClockMetadataRows" },
            projected.RootElement.EnumerateObject().Select(x => x.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task MissingAndUnusableAnchorsAreNotFilledInFromLaterRows()
    {
        var result = await Read(Event(123), Meta(0), Event(0), Meta(), Event(17002), Meta(frequency: 0), Event(17003));
        Assert.Equal(Status.Success, result.Status);
        var report = result.Summary!;
        Assert.Equal(4, report.EventRows);
        Assert.Equal(3, report.MetadataRows);
        Assert.Equal(2, report.UnusableClockMetadataRows);
        Assert.Equal(3, report.EventsWithoutUsableClock);
        Assert.Equal(1, report.EventsWithoutTimestamp);
        Assert.Equal(1, report.ClockSegments);
        Assert.Null(report.QpcFrequency);
        Assert.Null(report.ReportedLostEvents);
    }

    [Fact]
    public async Task ResyncRecordsDoNotInventLossOrConcealObservedClockDiscontinuities()
    {
        var result = await Read(Meta(), Event(17010), Event(17005), Meta(), Event(17020),
            Meta(18000, utc: FixtureUtc + 100), Event(18001), Meta(17000, utc: FixtureUtc + 50), Event(17001),
            Meta(19000, 54321, FixtureUtc + 200), Event(19001));
        Assert.Equal(Status.Success, result.Status);
        var report = result.Summary!;
        Assert.Equal(5, report.MetadataRows);
        Assert.Equal(6, report.EventRows);
        Assert.Equal(2, report.ClockDiscontinuities);
        Assert.Equal(3, report.ClockSegments);
        Assert.Equal(1, report.TimestampRegressions);
        Assert.Equal(0, report.EventsWithoutUsableClock);
        Assert.Null(report.QpcFrequency);
        Assert.Null(report.CaptureComplete);
        Assert.Null(report.ReportedLostEvents);
    }

    [Fact]
    public async Task OutOfRangeAnchorIsUnavailableRatherThanATimeConversion()
    {
        var result = await Read(Meta(ulong.MaxValue, ulong.MaxValue, ulong.MaxValue), Event());
        Assert.Equal(Status.Success, result.Status);
        Assert.Equal(1, result.Summary!.UnusableClockMetadataRows);
        Assert.Equal(1, result.Summary.EventsWithoutUsableClock);
        Assert.Null(result.Summary.QpcFrequency);
    }

    [Fact]
    public async Task NoClockAtAllAndMetaOnlyStreamBothDistinguishUnknownFromZero()
    {
        var without = await Read(Event());
        Assert.Equal(Status.Success, without.Status);
        Assert.Equal(1, without.Summary!.EventsWithoutUsableClock);
        Assert.Null(without.Summary.QpcFrequency);
        var metadata = await Read(Meta());
        Assert.Equal(Status.Success, metadata.Status);
        Assert.Equal(0, metadata.Summary!.EventRows);
        Assert.Equal(1, metadata.Summary.MetadataRows);
        Assert.Equal(12345UL, metadata.Summary.QpcFrequency);
        Assert.Null(metadata.Summary.ReportedLostEvents);
    }

    [Theory]
    [InlineData("id", "65536")]
    [InlineData("op", "256")]
    [InlineData("cpu", "256")]
    [InlineData("flags", "65536")]
    [InlineData("pid", "4294967296")]
    [InlineData("tid", "4294967296")]
    [InlineData("dur_us", "4294967296")]
    [InlineData("aux", "18446744073709551616")]
    [InlineData("p", "-1")]
    [InlineData("ts_qpc", "1.5")]
    [InlineData("ts_qpc", "1e80")]
    [InlineData("pid", "null")]
    [InlineData("cat", "false")]
    [InlineData("cat", "\"\"")]
    public async Task EventRequiresExactScalarFieldWidthsAndTypes(string key, string value)
    {
        var item = JsonNode.Parse(Event())!.AsObject();
        item[key] = JsonNode.Parse(value);
        Assert.Equal(new StuttometerEventStreamImportResult(Status.InvalidShape), await Read(item.ToJsonString()));
    }

    [Fact]
    public async Task ExactUnsignedWidthsAreAcceptedWithoutExposingOpaquePayload()
    {
        var item = JsonNode.Parse(Event(ulong.MaxValue))!.AsObject();
        foreach (var key in new[] { "pid", "tid", "dur_us" }) item[key] = JsonValue.Create(uint.MaxValue);
        foreach (var key in new[] { "id", "flags" }) item[key] = JsonValue.Create(ushort.MaxValue);
        foreach (var key in new[] { "cpu", "op" }) item[key] = JsonValue.Create(byte.MaxValue);
        foreach (var key in new[] { "p", "aux" }) item[key] = JsonValue.Create(ulong.MaxValue);
        var result = await Read(item.ToJsonString());
        Assert.Equal(Status.Success, result.Status);
        Assert.Equal(1, result.Summary!.EventRows);
        Assert.DoesNotContain("18446744073709551615", JsonSerializer.Serialize(result));
    }

    [Theory]
    [InlineData("qpc_freq", "-1")]
    [InlineData("sync_utc", "1.1")]
    [InlineData("sync_qpc", "null")]
    [InlineData("time_domain", "\"other\"")]
    [InlineData("type", "\"summary\"")]
    public async Task NoncontractMetadataCannotBecomeATrustedClock(string field, string value)
    {
        var item = JsonNode.Parse(Meta())!.AsObject();
        item[field] = JsonNode.Parse(value);
        Assert.Equal(new StuttometerEventStreamImportResult(Status.InvalidShape), await Read(item.ToJsonString()));
    }

    [Fact]
    public async Task UnsupportedVersionsAndEnvelopeVariationsDoNotProjectAnyRows()
    {
        var later = JsonNode.Parse(Event())!.AsObject(); later["v"] = 4;
        Assert.Equal(new StuttometerEventStreamImportResult(Status.UnsupportedSchema), await Read(Meta(), later.ToJsonString()));
        var missing = JsonNode.Parse(Event())!.AsObject(); missing.Remove("p");
        Assert.Equal(new StuttometerEventStreamImportResult(Status.InvalidShape), await Read(Meta(), missing.ToJsonString()));
        var extended = JsonNode.Parse(Event())!.AsObject(); extended["fixtureExtra"] = "ignored-private-marker";
        Assert.Equal(new StuttometerEventStreamImportResult(Status.InvalidShape), await Read(extended.ToJsonString()));
        Assert.Equal(new StuttometerEventStreamImportResult(Status.InvalidShape), await Read("""{"session_schema":"1.1","reports":[]}"""));
    }

    [Fact]
    public async Task DuplicateAndMalformedLinesNeverReturnAValidPrefix()
    {
        string duplicate = Event().TrimEnd('}') + ",\"pid\":22}";
        Assert.Equal(new StuttometerEventStreamImportResult(Status.InvalidJson), await Read(Meta(), duplicate));
        Assert.Equal(new StuttometerEventStreamImportResult(Status.InvalidJson), await Read(Meta(), Event().TrimEnd('}')));
        Assert.Equal(new StuttometerEventStreamImportResult(Status.InvalidJson), await Read(Meta(), ""));
        Assert.Equal(new StuttometerEventStreamImportResult(Status.InvalidJson), await ReadText(""));
        string deep = Event().TrimEnd('}') + ",\"fixture\":" + new string('[', StuttometerEventStreamImport.MaximumDepth + 1) +
            "0" + new string(']', StuttometerEventStreamImport.MaximumDepth + 1) + "}";
        Assert.Equal(new StuttometerEventStreamImportResult(Status.InvalidJson), await Read(deep));
    }

    [Fact]
    public async Task MalformedUtf8IsRejectedAndNeverExposed()
    {
        using var stream = new MemoryStream([.. Encoding.UTF8.GetBytes(Meta() + "\n"), 0xff, 0x0a]);
        Assert.Equal(new StuttometerEventStreamImportResult(Status.InvalidJson), await StuttometerEventStreamImport.ReadAsync(stream));
    }

    [Fact]
    public async Task FinalCompleteRowWithoutTerminatorIsNotASuccessfulCaptureReceipt()
    {
        var result = await ReadText(Meta() + "\n" + Event());
        Assert.Equal(Status.Success, result.Status);
        Assert.True(result.Summary!.MissingFinalLineTerminator);
        Assert.Null(result.Summary.CaptureComplete);
        Assert.Null(result.Summary.ReportedLostEvents);
    }

    [Fact]
    public async Task ByteLimitsApplyToNonseekableStreamsAtTheActualBoundary()
    {
        byte[] full = Encoding.UTF8.GetBytes(Meta() + "\n" + Event() + "\n");
        using var exact = new FragmentedStream(full, 17);
        Assert.Equal(Status.Success, (await StuttometerEventStreamImport.ReadAsync(exact, full.Length, 3, 512, default)).Status);
        using var oversized = new FragmentedStream([.. full, (byte)' ', (byte)' '], 23);
        var result = await StuttometerEventStreamImport.ReadAsync(oversized, full.Length, 3, 512, default);
        Assert.Equal(new StuttometerEventStreamImportResult(Status.TooLarge), result);
        Assert.Equal(full.Length + 1, oversized.BytesRead);
    }

    [Fact]
    public async Task LineAndRowLimitsAreStrictAndNeverSilentlyTruncate()
    {
        string eventLine = Event();
        int bytes = Encoding.UTF8.GetByteCount(eventLine);
        using var exact = new FragmentedStream(Encoding.UTF8.GetBytes(eventLine + "\n"), 2);
        Assert.Equal(Status.Success, (await StuttometerEventStreamImport.ReadAsync(exact, 4096, 1, bytes, default)).Status);
        using var longLine = new FragmentedStream(Encoding.UTF8.GetBytes(eventLine + " \n"), 5);
        Assert.Equal(new StuttometerEventStreamImportResult(Status.LineTooLong),
            await StuttometerEventStreamImport.ReadAsync(longLine, 4096, 3, bytes, default));
        using var excess = new FragmentedStream(Encoding.UTF8.GetBytes(Meta() + "\n" + Event() + "\n" + Event() + "\n"), 11);
        Assert.Equal(new StuttometerEventStreamImportResult(Status.TooManyRows),
            await StuttometerEventStreamImport.ReadAsync(excess, 4096, 2, 512, default));
    }

    [Fact]
    public async Task CancellationAndStreamFailuresStayWithTheCallerAndDoNotCloseTheStream()
    {
        using var stop = new CancellationTokenSource();
        using var stream = new FragmentedStream(Encoding.UTF8.GetBytes(Meta() + "\n"), 4, stop.Cancel);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => StuttometerEventStreamImport.ReadAsync(stream, stop.Token));
        Assert.True(stream.CanRead);
        Assert.Equal(4, stream.BytesRead);
        using var failed = new FragmentedStream([], 4, () => throw new IOException("fixture stream"));
        await Assert.ThrowsAsync<IOException>(() => StuttometerEventStreamImport.ReadAsync(failed));
        Assert.True(failed.CanRead);
    }

    private sealed class FragmentedStream(byte[] data, int maxChunk, Action? afterRead = null) : Stream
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
            int take = Math.Min(Math.Min(buffer.Length, maxChunk), data.Length - BytesRead);
            data.AsSpan(BytesRead, take).CopyTo(buffer.Span);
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
