using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Opti.Workflow.Stutter;

public enum StuttometerImportStatus
{
    Success,
    InvalidJson,
    UnsupportedSchema,
    InvalidShape,
    TooLarge,
    TooManyReports,
    TokenTooLarge,
    TooManyTokens,
    SourceChanged,
}

/// <summary>Allowlisted local preview, not a capture, reconstructed event list, or evidence for actions.</summary>
/// <param name="DetailCount">Number of objects in the exported reports array; not necessarily all triggers or distinct events.</param>
public sealed record StuttometerImportSummary(int DetailCount)
{
    public string SchemaVersion => StuttometerSessionImport.SchemaVersion;
    /// <summary>Producer-reported benchmark stutter triggers, not the population of exported detail objects.</summary>
    public long? SummaryCount { get; init; }
    public string? ToolVersion { get; init; }
    public DateTimeOffset? ExportedUtc { get; init; }
    public StuttometerReportedBenchmark? ReportedBenchmark { get; init; }
    // Opt-in local UI only; never included by default JSON/shared/DEV serialization.
    [System.Text.Json.Serialization.JsonIgnore]
    public StuttometerLocalDetailBreakdown? LocalDetails { get; init; }
    // Keep the existing API, but the benchmark's target/context-filtered stutter count and
    // all exported report objects (which may include audio and other events) are different populations.
    // Even equality does not establish completeness, so no partial/full conclusion is available.
    public bool? IsPartial => null;
    // Even a count and duration do not determine the authoritative measured target or cadence.
    public double? FramesPerSecond => null;
}


// Fixed public labels from the documented producer schema. These are reported classifications, not Opti diagnoses.
public enum StuttometerReportScope { Unknown, NoFixedTarget, SingleTargetReported }
public enum StuttometerReportedCategory
{
    DpcIsrSpike, DiskIoStall, ContextSwitchInterference, GpuPipelineStall, DwmCompositorStall, PageFaultStall,
    ThermalThrottle, AntimalwareInterference, D3d12ShaderPsoCompilationStall, VramExhaustionPagingStall,
    VirtualMemoryAllocationStall, LowMemoryWorkingSetTrimStall, PhysicalMemoryAllocationLatency, FramePacingJudder,
    UnprofiledHardwareOrSmiStall, InsufficientEvidence, OtherHypothesis,
    GameEngine, DwmComposition, ExternalContention, UnknownAttribution,
}
public enum StuttometerReportedCountsStatus { Reported, MalformedOrOverLimit }
public sealed record StuttometerReportedCategoryCount(StuttometerReportedCategory Category, long Count);
public sealed record StuttometerReportedCounts(StuttometerReportedCountsStatus Status,
    IReadOnlyList<StuttometerReportedCategoryCount>? Rows, int? OmittedUnknownRows);

/// <summary>Source-reported schema 1.5 aggregates only. A scope marker does not identify a process lifetime;
/// a reported frame count is not timing coverage, and zero recorded frames means FPS is unavailable.</summary>
public sealed record StuttometerReportedBenchmark(StuttometerReportScope TargetScope, long? FrameCount,
    double? FrameSeriesDurationMs, long? AudioGlitchCount, long? JudderEpisodeCount,
    StuttometerReportedCounts? Hypotheses, StuttometerReportedCounts? Attributions);

public sealed record StuttometerImportResult(StuttometerImportStatus Status, StuttometerImportSummary? Summary = null);

/// <summary>Byte progress only. TotalBytes is unknown for non-seekable input; this is not a completion receipt.</summary>
public readonly record struct StuttometerImportProgress(int BytesRead, int? TotalBytes);

/// <summary>Independent read-only structural preview of Stuttometer GUI session JSON, schema 1.1.</summary>
/// <remarks>
/// The format documentation and owner-supplied export schema establish the session marker, reports
/// array and allowlisted metadata. Success is limited to this preview shape; it does not attest who
/// made the file or validate an individual report. Unknown content is not returned, stored or executed.
/// JSONL, per-trigger exports, and other versions are not supported.
/// </remarks>
public static partial class StuttometerSessionImport
{
    public const string SchemaVersion = "1.1";
    public const int MaximumBytes = 64 * 1024 * 1024;
    public const int MaximumDepth = 32;
    public const int MaximumReports = 4096;
    public const int MaximumTokenBufferBytes = 256 * 1024;
    public const int MaximumTokens = 8_000_000;
    public const int MaximumClassificationRows = 64;
    public const long MaximumEvidenceCount = 1_000_000_000;
    public const double MaximumDurationMs = 30d * 24 * 60 * 60 * 1000;
    private const int InitialBufferBytes = 16 * 1024;
    private const int ProgressStepBytes = 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>Reads one JSON value from the stream's current position and leaves the stream open.</summary>
    /// <remarks>Cancellation and stream failures propagate. No partial result is returned on a limit or changed source.</remarks>
    public static Task<StuttometerImportResult> ReadAsync(Stream input, CancellationToken cancellationToken = default) =>
        ReadAsync(input, null, cancellationToken);

    /// <summary>Incremental structural preview; the optional progress sink receives bounded byte counts only.</summary>
    public static async Task<StuttometerImportResult> ReadAsync(Stream input, IProgress<StuttometerImportProgress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!input.CanRead) throw new ArgumentException("Input must be readable.", nameof(input));
        cancellationToken.ThrowIfCancellationRequested();
        long? startingPosition = input.CanSeek ? input.Position : null;
        long? startingLength = input.CanSeek ? input.Length : null;
        long? available = startingLength - startingPosition;
        if (available > MaximumBytes) return new(StuttometerImportStatus.TooLarge);
        int? expectedBytes = available.HasValue ? (int)Math.Max(0, available.Value) : null;

        var readerState = new JsonReaderState(new JsonReaderOptions { MaxDepth = MaximumDepth });
        var shape = new Shape();
        var pool = ArrayPool<byte>.Shared;
        byte[] buffer = pool.Rent(InitialBufferBytes);
        int buffered = 0, total = 0, tokens = 0, lastReported = 0;
        bool atStart = true;
        bool Changed() => startingLength.HasValue &&
            (input.Length != startingLength.Value || input.Position != startingPosition!.Value + total);
        try
        {
            progress?.Report(new(0, expectedBytes));
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int capacity = Math.Min(buffer.Length, MaximumTokenBufferBytes);
                if (buffered == capacity)
                {
                    if (capacity == MaximumTokenBufferBytes) return new(StuttometerImportStatus.TokenTooLarge);
                    var expanded = pool.Rent(Math.Min(capacity * 2, MaximumTokenBufferBytes));
                    buffer.AsSpan(0, buffered).CopyTo(expanded);
                    pool.Return(buffer, clearArray: true);
                    buffer = expanded;
                    capacity = Math.Min(buffer.Length, MaximumTokenBufferBytes);
                }

                int read = await input.ReadAsync(buffer.AsMemory(buffered,
                    Math.Min(capacity - buffered, MaximumBytes + 1 - total)), cancellationToken).ConfigureAwait(false);
                buffered += read;
                total += read;
                if (total > MaximumBytes) return new(StuttometerImportStatus.TooLarge);
                cancellationToken.ThrowIfCancellationRequested();

                int offset = 0;
                if (atStart)
                {
                    if (buffered < 3 && read != 0) continue;
                    atStart = false;
                    // A UTF-8 BOM, if present, only belongs at the very beginning of the stream slice.
                    if (buffered >= 3 && buffer[0] == 0xef && buffer[1] == 0xbb && buffer[2] == 0xbf) offset = 3;
                }

                var limited = ProcessChunk(buffer.AsSpan(offset, buffered - offset), read == 0, ref readerState,
                    shape, cancellationToken, ref tokens, out int consumed);
                if (limited is { } stop) return new(stop);
                if (progress is not null && (total - lastReported >= ProgressStepBytes || read == 0 && total != lastReported))
                {
                    progress.Report(new(total, expectedBytes));
                    lastReported = total;
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (read == 0)
                    return Changed() || expectedBytes is int expected && total != expected
                        ? new(StuttometerImportStatus.SourceChanged) : shape.Finish();

                consumed += offset;
                buffered -= consumed;
                buffer.AsSpan(consumed, buffered).CopyTo(buffer);
            }
        }
        catch (Exception ex) when (ex is JsonException or DecoderFallbackException)
        {
            // Parser errors can quote input, including names and paths. Never forward them.
            return new(Changed() ? StuttometerImportStatus.SourceChanged : StuttometerImportStatus.InvalidJson);
        }
        finally { pool.Return(buffer, clearArray: true); }
    }

    private static StuttometerImportStatus? ProcessChunk(ReadOnlySpan<byte> buffer, bool final, ref JsonReaderState state,
        Shape shape, CancellationToken cancellationToken, ref int tokens, out int consumed)
    {
        var reader = new Utf8JsonReader(buffer, final, state);
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++tokens > MaximumTokens)
            {
                consumed = 0;
                return StuttometerImportStatus.TooManyTokens;
            }
            // Utf8JsonReader need not materialize strings. Validate raw UTF-8 without retaining decoded text.
            if (reader.TokenType is JsonTokenType.PropertyName or JsonTokenType.String)
                _ = StrictUtf8.GetCharCount(reader.ValueSpan);
            if (!shape.Accept(ref reader))
            {
                consumed = 0;
                return StuttometerImportStatus.TooManyReports;
            }
        }
        consumed = checked((int)reader.BytesConsumed);
        state = reader.CurrentState;
        return null;
    }

    private static bool TextEquals(ref Utf8JsonReader reader, ReadOnlySpan<byte> expected)
    {
        if (!reader.ValueIsEscaped) return reader.ValueSpan.SequenceEqual(expected);

        // Validate the entire escaped token even when its decoded text cannot match the known key.
        // CopyString can report invalid Unicode as InvalidOperationException rather than JsonException.
        byte[] decoded = ArrayPool<byte>.Shared.Rent(reader.ValueSpan.Length);
        try
        {
            int length;
            try { length = reader.CopyString(decoded.AsSpan()); }
            catch (InvalidOperationException) { throw new JsonException("Invalid JSON text."); }
            return decoded.AsSpan(0, length).SequenceEqual(expected);
        }
        finally { ArrayPool<byte>.Shared.Return(decoded, clearArray: true); }
    }

    private static bool TryCount(ref Utf8JsonReader reader, long maximum, out long value)
    {
        value = 0;
        return reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out value) && value >= 0 && value <= maximum;
    }

    private static bool TryDuration(ref Utf8JsonReader reader, out double value)
    {
        value = 0;
        return reader.TokenType == JsonTokenType.Number && reader.TryGetDouble(out value) &&
            double.IsFinite(value) && value >= 0 && value <= MaximumDurationMs;
    }

    private static bool TryExportedUtc(ref Utf8JsonReader reader, out DateTimeOffset exported)
    {
        exported = default;
        // The accepted UTC timestamp has at most 28 decoded ASCII characters, each at most
        // six bytes when escaped. Do not retain or return the original string.
        if (reader.TokenType != JsonTokenType.String || reader.ValueSpan.Length > 6 * 28) return false;
        string? value;
        try { value = reader.GetString(); }
        catch (InvalidOperationException) { throw new JsonException("Invalid JSON text."); }
        if (value is null || (value.Length != 20 && (value.Length < 22 || value.Length > 28)) || value[^1] != 'Z') return false;
        if (value.Length > 20)
        {
            if (value[19] != '.') return false;
            for (int i = 20; i < value.Length - 1; i++)
                if (value[i] is < '0' or > '9') return false;
        }
        return DateTimeOffset.TryParseExact(value, value.Length == 20 ? "yyyy-MM-dd'T'HH:mm:ss'Z'" : "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'",
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out exported);
    }

    private sealed class Shape
    {
        private enum RootSlot { None, Schema, Reports, ToolVersion, ExportedUtc, BenchmarkSummary }
        private enum BenchmarkSlot { None, Schema, TotalTriggers, TotalFrames, Duration, TargetPid, AudioGlitches, JudderEpisodes, Culprits, Tags }
        private enum ClassificationField { None, Label, Count }
        public bool SawValue { get; private set; }
        private readonly HashSet<RootSlot> _rootFields = [];
        private readonly HashSet<BenchmarkSlot> _benchmarkFields = [];
        private bool _rootObject, _schemaMatches, _reportsArray, _insideReports, _insideBenchmark, _badShape, _benchmarkSchemaMatches;
        private int _details;
        private readonly DetailProjectionBuilder _localDetails = new();
        private long? _totalTriggers, _totalFrames, _audioGlitches, _judderEpisodes;
        private double? _frameSeriesDuration;
        private StuttometerReportScope _targetScope;
        private readonly CountTable _hypotheses = new(false), _attributions = new(true);
        private CountTable? _activeTable;
        private DateTimeOffset? _exportedUtc;
        private string? _toolVersion;
        private RootSlot _next;
        private BenchmarkSlot _benchmarkNext;

        public bool Accept(ref Utf8JsonReader reader)
        {
            var token = reader.TokenType;
            if (!SawValue)
            {
                SawValue = true;
                _rootObject = token == JsonTokenType.StartObject;
                return true;
            }
            if (!_rootObject) return true;

            if (reader.CurrentDepth == 1 && token == JsonTokenType.PropertyName)
            {
                _next = TextEquals(ref reader, "session_schema"u8) ? RootSlot.Schema :
                    TextEquals(ref reader, "reports"u8) ? RootSlot.Reports :
                    TextEquals(ref reader, "tool_version"u8) ? RootSlot.ToolVersion :
                    TextEquals(ref reader, "exported_utc"u8) ? RootSlot.ExportedUtc :
                    TextEquals(ref reader, "benchmark_summary"u8) ? RootSlot.BenchmarkSummary : RootSlot.None;
                if (_next != RootSlot.None && !_rootFields.Add(_next)) _badShape = true;
                return true;
            }
            if (reader.CurrentDepth == 1 && _next != RootSlot.None)
            {
                ReadRootValue(ref reader);
                _next = RootSlot.None;
                return true;
            }

            if (_insideBenchmark && reader.CurrentDepth == 1 && token == JsonTokenType.EndObject) _insideBenchmark = false;
            if (_insideBenchmark && reader.CurrentDepth == 2)
            {
                if (token == JsonTokenType.PropertyName)
                {
                    _benchmarkNext = TextEquals(ref reader, "schema_version"u8) ? BenchmarkSlot.Schema :
                        TextEquals(ref reader, "total_triggers"u8) ? BenchmarkSlot.TotalTriggers :
                        TextEquals(ref reader, "total_frames"u8) ? BenchmarkSlot.TotalFrames :
                        TextEquals(ref reader, "duration_ms"u8) ? BenchmarkSlot.Duration :
                        TextEquals(ref reader, "target_pid"u8) ? BenchmarkSlot.TargetPid :
                        TextEquals(ref reader, "audio_glitches_detected"u8) ? BenchmarkSlot.AudioGlitches :
                        TextEquals(ref reader, "judder_episodes"u8) ? BenchmarkSlot.JudderEpisodes :
                        TextEquals(ref reader, "culprits"u8) ? BenchmarkSlot.Culprits :
                        TextEquals(ref reader, "tag_stats"u8) ? BenchmarkSlot.Tags : BenchmarkSlot.None;
                    if (_benchmarkNext != BenchmarkSlot.None && !_benchmarkFields.Add(_benchmarkNext)) _badShape = true;
                }
                else if (_benchmarkNext != BenchmarkSlot.None)
                {
                    ReadBenchmarkValue(ref reader);
                    _benchmarkNext = BenchmarkSlot.None;
                }
            }
            if (_activeTable is not null)
            {
                if (reader.CurrentDepth == 2 && token == JsonTokenType.EndArray) _activeTable = null;
                else _activeTable.Accept(ref reader);
            }
            if (_insideReports && reader.CurrentDepth == 1 && token == JsonTokenType.EndArray) _insideReports = false;
            if (_insideReports)
            {
                if (reader.CurrentDepth == 2 && token is not (JsonTokenType.EndObject or JsonTokenType.EndArray or JsonTokenType.PropertyName))
                {
                    if (++_details > MaximumReports) return false;
                    _badShape |= token != JsonTokenType.StartObject;
                }
                _localDetails.Accept(ref reader);
            }
            return true;
        }

        private void ReadRootValue(ref Utf8JsonReader reader)
        {
            var token = reader.TokenType;
            switch (_next)
            {
                case RootSlot.Schema:
                    // Two explicitly supported JSON spellings; never coerce numbers or recognize aliases.
                    _schemaMatches = token == JsonTokenType.String && TextEquals(ref reader, "1.1"u8) ||
                        token == JsonTokenType.Number && reader.ValueSpan.SequenceEqual("1.1"u8);
                    break;
                case RootSlot.Reports:
                    _reportsArray = _insideReports = token == JsonTokenType.StartArray;
                    break;
                case RootSlot.ToolVersion:
                    _badShape |= token != JsonTokenType.String;
                    _toolVersion = token == JsonTokenType.String && TextEquals(ref reader, "0.16.2"u8) ? "0.16.2" : null;
                    break;
                case RootSlot.ExportedUtc:
                    if (TryExportedUtc(ref reader, out var exported)) _exportedUtc = exported;
                    else _badShape = true;
                    break;
                case RootSlot.BenchmarkSummary:
                    _insideBenchmark = token == JsonTokenType.StartObject;
                    _badShape |= !_insideBenchmark;
                    break;
            }
        }

        private void ReadBenchmarkValue(ref Utf8JsonReader reader)
        {
            switch (_benchmarkNext)
            {
                case BenchmarkSlot.Schema:
                    _badShape |= reader.TokenType != JsonTokenType.String;
                    _benchmarkSchemaMatches = reader.TokenType == JsonTokenType.String && TextEquals(ref reader, "1.5"u8);
                    break;
                case BenchmarkSlot.TotalTriggers:
                    if (TryCount(ref reader, MaximumEvidenceCount, out long total)) _totalTriggers = total;
                    else _badShape = true;
                    break;
                case BenchmarkSlot.TotalFrames:
                    if (TryCount(ref reader, MaximumEvidenceCount, out long frames)) _totalFrames = frames;
                    else _badShape = true;
                    break;
                case BenchmarkSlot.Duration:
                    if (TryDuration(ref reader, out var duration)) _frameSeriesDuration = duration;
                    else _badShape = true;
                    break;
                case BenchmarkSlot.TargetPid:
                    // The producer uses zero for no fixed target (including waiting for a target).
                    // Never retain an arbitrary PID or target name, and never identify a process lifetime.
                    if (TryCount(ref reader, uint.MaxValue, out long pid))
                        _targetScope = pid == 0 ? StuttometerReportScope.NoFixedTarget : StuttometerReportScope.SingleTargetReported;
                    else _badShape = true;
                    break;
                case BenchmarkSlot.AudioGlitches:
                    if (TryCount(ref reader, MaximumEvidenceCount, out long audio)) _audioGlitches = audio;
                    break;
                case BenchmarkSlot.JudderEpisodes:
                    if (TryCount(ref reader, MaximumEvidenceCount, out long judder)) _judderEpisodes = judder;
                    break;
                case BenchmarkSlot.Culprits:
                case BenchmarkSlot.Tags:
                    var table = _benchmarkNext == BenchmarkSlot.Tags ? _attributions : _hypotheses;
                    table.Seen = true;
                    if (reader.TokenType == JsonTokenType.StartArray) _activeTable = table;
                    else table.Invalid = true;
                    break;
            }
        }

        // At most a fixed set of enum/count pairs; no report graph, identifiers, dynamic labels or driver strings.
        // Each table describes separately reported attributions, not a reconstruction of omitted trigger details.
        private sealed class CountTable(bool tags)
        {
            public bool Seen { get; set; }
            public bool Invalid { get; set; }
            private readonly Dictionary<StuttometerReportedCategory, long> _counts = [];
            private int _rows, _omitted;
            private long _allRowCounts;
            private bool _inRow, _sawLabel, _sawCount;
            private StuttometerReportedCategory? _category;
            private long? _count;
            private ClassificationField _next;

            public void Accept(ref Utf8JsonReader reader)
            {
                if (Invalid) return;
                var token = reader.TokenType;
                if (reader.CurrentDepth == 3)
                {
                    if (token == JsonTokenType.StartObject)
                    {
                        if (_inRow || ++_rows > MaximumClassificationRows) { Invalid = true; return; }
                        _inRow = true; _sawLabel = _sawCount = false;
                        _category = null; _count = null; _next = ClassificationField.None;
                    }
                    else if (token == JsonTokenType.EndObject && _inRow)
                    {
                        _inRow = false;
                        if (!_sawLabel || !_sawCount || _count is not long count) { Invalid = true; return; }
                        _allRowCounts += count;
                        if (_category is { } category)
                        {
                            if (!_counts.TryAdd(category, count)) Invalid = true;
                        }
                        else _omitted++;
                    }
                    else if (token is not JsonTokenType.EndArray) Invalid = true;
                    return;
                }
                if (!_inRow || reader.CurrentDepth != 4) return;
                if (token == JsonTokenType.PropertyName)
                {
                    _next = TextEquals(ref reader, tags ? "tag"u8 : "hypothesis"u8) ? ClassificationField.Label :
                        TextEquals(ref reader, "count"u8) ? ClassificationField.Count : ClassificationField.None;
                    if (_next == ClassificationField.Label)
                    {
                        if (_sawLabel) Invalid = true;
                        _sawLabel = true;
                    }
                    else if (_next == ClassificationField.Count)
                    {
                        if (_sawCount) Invalid = true;
                        _sawCount = true;
                    }
                    return;
                }
                if (_next == ClassificationField.Label)
                {
                    if (token != JsonTokenType.String) Invalid = true;
                    else _category = Category(ref reader, tags);
                }
                else if (_next == ClassificationField.Count)
                {
                    if (TryCount(ref reader, MaximumEvidenceCount, out long count)) _count = count;
                    else Invalid = true;
                }
                _next = ClassificationField.None;
            }

            public StuttometerReportedCounts? Finish(long? triggerCount)
            {
                if (!Seen) return null;
                // The producer counts attribution rows, not independent samples. Do not silently normalize,
                // merge duplicate rows, or display a category sum contradicting the same reported total.
                if (Invalid || _inRow || triggerCount is long total && _allRowCounts > total)
                    return new(StuttometerReportedCountsStatus.MalformedOrOverLimit, null, null);
                var rows = _counts.OrderByDescending(row => row.Value).ThenBy(row => row.Key)
                    .Select(row => new StuttometerReportedCategoryCount(row.Key, row.Value)).ToArray();
                return new(StuttometerReportedCountsStatus.Reported, Array.AsReadOnly(rows), _omitted);
            }
        }

        internal static StuttometerReportedCategory? Category(ref Utf8JsonReader reader, bool tags)
        {
            // Fixed schema vocabulary only. Long or unrecognized strings are omitted without retaining them.
            if (reader.ValueSpan.Length > 6 * 64) return null;
            if (tags)
            {
                return TextEquals(ref reader, "GAME_ENGINE"u8) ? StuttometerReportedCategory.GameEngine :
                    TextEquals(ref reader, "DWM_COMPOSITION"u8) ? StuttometerReportedCategory.DwmComposition :
                    TextEquals(ref reader, "EXTERNAL_CONTENTION"u8) ? StuttometerReportedCategory.ExternalContention :
                    TextEquals(ref reader, "UNKNOWN"u8) ? StuttometerReportedCategory.UnknownAttribution : null;
            }
            return TextEquals(ref reader, "dpc_isr_spike"u8) ? StuttometerReportedCategory.DpcIsrSpike :
                TextEquals(ref reader, "disk_io_stall"u8) ? StuttometerReportedCategory.DiskIoStall :
                TextEquals(ref reader, "context_switch_interference"u8) ? StuttometerReportedCategory.ContextSwitchInterference :
                TextEquals(ref reader, "gpu_pipeline_stall"u8) ? StuttometerReportedCategory.GpuPipelineStall :
                TextEquals(ref reader, "dwm_compositor_stall"u8) ? StuttometerReportedCategory.DwmCompositorStall :
                TextEquals(ref reader, "page_fault_stall"u8) ? StuttometerReportedCategory.PageFaultStall :
                TextEquals(ref reader, "thermal_throttle"u8) ? StuttometerReportedCategory.ThermalThrottle :
                TextEquals(ref reader, "antimalware_interference"u8) ? StuttometerReportedCategory.AntimalwareInterference :
                TextEquals(ref reader, "d3d12_shader_pso_compilation_stall"u8) ? StuttometerReportedCategory.D3d12ShaderPsoCompilationStall :
                TextEquals(ref reader, "vram_exhaustion_paging_stall"u8) ? StuttometerReportedCategory.VramExhaustionPagingStall :
                TextEquals(ref reader, "virtual_memory_allocation_stall"u8) ? StuttometerReportedCategory.VirtualMemoryAllocationStall :
                TextEquals(ref reader, "low_memory_working_set_trim_stall"u8) ? StuttometerReportedCategory.LowMemoryWorkingSetTrimStall :
                TextEquals(ref reader, "physical_memory_allocation_latency"u8) ? StuttometerReportedCategory.PhysicalMemoryAllocationLatency :
                TextEquals(ref reader, "frame_pacing_judder"u8) ? StuttometerReportedCategory.FramePacingJudder :
                TextEquals(ref reader, "unprofiled_hardware_or_smi_stall"u8) ? StuttometerReportedCategory.UnprofiledHardwareOrSmiStall :
                TextEquals(ref reader, "insufficient_evidence"u8) ? StuttometerReportedCategory.InsufficientEvidence :
                TextEquals(ref reader, "Other"u8) ? StuttometerReportedCategory.OtherHypothesis : null;
        }

        public StuttometerImportResult Finish()
        {
            if (!SawValue) return new(StuttometerImportStatus.InvalidJson);
            if (!_rootObject || _badShape) return new(StuttometerImportStatus.InvalidShape);
            if (!_rootFields.Contains(RootSlot.Schema) || !_schemaMatches) return new(StuttometerImportStatus.UnsupportedSchema);
            if (!_rootFields.Contains(RootSlot.Reports) || !_reportsArray) return new(StuttometerImportStatus.InvalidShape);
            // Benchmark total_triggers covers stutters and minor stutters, excludes audio and may
            // omit filtered reports. The exported reports array is a separate population. Do not
            // reject its structure or infer coverage by comparing or adding these aggregate counts.
            long? summaryCount = _benchmarkSchemaMatches ? _totalTriggers : null;
            return new(StuttometerImportStatus.Success, new(_details)
            {
                SummaryCount = summaryCount,
                ToolVersion = _toolVersion,
                ExportedUtc = _exportedUtc,
                LocalDetails = _toolVersion == "0.16.2" ? _localDetails.Finish(_details) : null,
                ReportedBenchmark = _benchmarkSchemaMatches ? new(_targetScope, _totalFrames,
                    _totalFrames is > 0 && _frameSeriesDuration > 0 ? _frameSeriesDuration : null,
                    _audioGlitches, _judderEpisodes, _hypotheses.Finish(summaryCount), _attributions.Finish(summaryCount)) : null,
            });
        }
    }
}
