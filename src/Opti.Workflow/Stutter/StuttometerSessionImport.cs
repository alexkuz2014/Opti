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
}

/// <summary>Allowlisted local preview, not a capture, reconstructed event list, or evidence for actions.</summary>
/// <param name="DetailCount">Number of objects in the exported reports array; not necessarily all triggers or distinct events.</param>
public sealed record StuttometerImportSummary(int DetailCount)
{
    public string SchemaVersion => StuttometerSessionImport.SchemaVersion;
    public long? SummaryCount { get; init; }
    public string? ToolVersion { get; init; }
    public DateTimeOffset? ExportedUtc { get; init; }
    // Count equality only; it is not proof of unique events or a complete trace.
    public bool? IsPartial => SummaryCount is { } total ? total > DetailCount : null;
    // Even a count and duration do not determine the authoritative measured target or cadence.
    public double? FramesPerSecond => null;
}

public sealed record StuttometerImportResult(StuttometerImportStatus Status, StuttometerImportSummary? Summary = null);

/// <summary>Independent read-only structural preview of Stuttometer GUI session JSON, schema 1.1.</summary>
/// <remarks>
/// The format documentation and owner-supplied export schema establish the session marker, reports
/// array and allowlisted metadata. Success is limited to this preview shape; it does not attest who
/// made the file or validate an individual report. Unknown content is not returned, stored or executed.
/// JSONL, per-trigger exports, and other versions are not supported.
/// </remarks>
public static class StuttometerSessionImport
{
    public const string SchemaVersion = "1.1";
    public const int MaximumBytes = 8 * 1024 * 1024;
    public const int MaximumDepth = 32;
    public const int MaximumReports = 4096;
    public const int MaximumTokenBufferBytes = 256 * 1024;
    public const long MaximumEvidenceCount = 1_000_000_000;
    public const double MaximumDurationMs = 30d * 24 * 60 * 60 * 1000;
    private const int InitialBufferBytes = 16 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>Reads one JSON value from the stream's current position and leaves the stream open.</summary>
    /// <remarks>Cancellation and stream failures propagate. TooLarge also covers the token buffer limit.</remarks>
    public static async Task<StuttometerImportResult> ReadAsync(Stream input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!input.CanRead) throw new ArgumentException("Input must be readable.", nameof(input));
        cancellationToken.ThrowIfCancellationRequested();
        if (input.CanSeek && input.Length - input.Position > MaximumBytes) return new(StuttometerImportStatus.TooLarge);

        var readerState = new JsonReaderState(new JsonReaderOptions { MaxDepth = MaximumDepth });
        var shape = new Shape();
        var pool = ArrayPool<byte>.Shared;
        byte[] buffer = pool.Rent(InitialBufferBytes);
        int buffered = 0, total = 0;
        bool atStart = true;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int capacity = Math.Min(buffer.Length, MaximumTokenBufferBytes);
                if (buffered == capacity)
                {
                    if (capacity == MaximumTokenBufferBytes) return new(StuttometerImportStatus.TooLarge);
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

                int offset = 0;
                if (atStart)
                {
                    if (buffered < 3 && read != 0) continue;
                    atStart = false;
                    // A UTF-8 BOM, if present, only belongs at the very beginning of the stream slice.
                    if (buffered >= 3 && buffer[0] == 0xef && buffer[1] == 0xbb && buffer[2] == 0xbf) offset = 3;
                }

                var limited = ProcessChunk(buffer.AsSpan(offset, buffered - offset), read == 0, ref readerState,
                    shape, cancellationToken, out int consumed);
                if (limited is { } stop) return new(stop);
                if (read == 0) return shape.Finish();

                consumed += offset;
                buffered -= consumed;
                buffer.AsSpan(consumed, buffered).CopyTo(buffer);
            }
        }
        catch (Exception ex) when (ex is JsonException or DecoderFallbackException)
        {
            // Parser errors can quote input, including names and paths. Never forward them.
            return new(StuttometerImportStatus.InvalidJson);
        }
        finally { pool.Return(buffer, clearArray: true); }
    }

    private static StuttometerImportStatus? ProcessChunk(ReadOnlySpan<byte> buffer, bool final, ref JsonReaderState state,
        Shape shape, CancellationToken cancellationToken, out int consumed)
    {
        var reader = new Utf8JsonReader(buffer, final, state);
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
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

    private static bool ValidDuration(ref Utf8JsonReader reader) => reader.TokenType == JsonTokenType.Number &&
        reader.TryGetDouble(out double value) && double.IsFinite(value) && value >= 0 && value <= MaximumDurationMs;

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
        private enum BenchmarkSlot { None, Schema, TotalTriggers, TotalFrames, Duration, TargetPid }
        public bool SawValue { get; private set; }
        private readonly HashSet<RootSlot> _rootFields = [];
        private readonly HashSet<BenchmarkSlot> _benchmarkFields = [];
        private bool _rootObject, _schemaMatches, _reportsArray, _insideReports, _insideBenchmark, _badShape, _benchmarkSchemaMatches;
        private int _details;
        private long? _totalTriggers;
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
                        TextEquals(ref reader, "target_pid"u8) ? BenchmarkSlot.TargetPid : BenchmarkSlot.None;
                    if (_benchmarkNext != BenchmarkSlot.None && !_benchmarkFields.Add(_benchmarkNext)) _badShape = true;
                }
                else if (_benchmarkNext != BenchmarkSlot.None)
                {
                    ReadBenchmarkValue(ref reader);
                    _benchmarkNext = BenchmarkSlot.None;
                }
            }
            if (_insideReports && reader.CurrentDepth == 1 && token == JsonTokenType.EndArray) _insideReports = false;
            if (_insideReports && reader.CurrentDepth == 2 &&
                token is not (JsonTokenType.EndObject or JsonTokenType.EndArray or JsonTokenType.PropertyName))
            {
                if (++_details > MaximumReports) return false;
                _badShape |= token != JsonTokenType.StartObject;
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
                    _badShape |= !TryCount(ref reader, MaximumEvidenceCount, out _);
                    break;
                case BenchmarkSlot.Duration:
                    _badShape |= !ValidDuration(ref reader);
                    break;
                case BenchmarkSlot.TargetPid:
                    _badShape |= !TryCount(ref reader, uint.MaxValue, out _);
                    break;
            }
        }

        public StuttometerImportResult Finish()
        {
            if (!SawValue) return new(StuttometerImportStatus.InvalidJson);
            if (!_rootObject || _badShape) return new(StuttometerImportStatus.InvalidShape);
            if (!_rootFields.Contains(RootSlot.Schema) || !_schemaMatches) return new(StuttometerImportStatus.UnsupportedSchema);
            if (!_rootFields.Contains(RootSlot.Reports) || !_reportsArray) return new(StuttometerImportStatus.InvalidShape);
            long? summaryCount = _benchmarkSchemaMatches ? _totalTriggers : null;
            if (summaryCount is { } total && total < _details) return new(StuttometerImportStatus.InvalidShape);
            return new(StuttometerImportStatus.Success, new(_details)
            {
                SummaryCount = summaryCount,
                ToolVersion = _toolVersion,
                ExportedUtc = _exportedUtc,
            });
        }
    }
}
