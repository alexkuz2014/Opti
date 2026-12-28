using System.Buffers;
using System.Text;
using System.Text.Json;

namespace Opti.Workflow.Stutter;

public enum StuttometerEventStreamImportStatus
{
    Success,
    InvalidJson,
    UnsupportedSchema,
    InvalidShape,
    TooLarge,
    LineTooLong,
    TooManyRows,
}

public sealed record StuttometerEventCategoryCount(string Category, int RecordCount);

/// <summary>Redacted counts and clock observations, not a replay, measured frame cadence or diagnosis.</summary>
public sealed record StuttometerEventStreamSummary(
    int MetadataRows,
    int EventRows,
    int UnknownCategoryRows,
    int EventsWithoutUsableClock,
    int EventsWithoutTimestamp,
    int TimestampRegressions,
    int UnusableClockMetadataRows,
    int ClockDiscontinuities,
    int ClockSegments,
    bool MissingFinalLineTerminator,
    ulong? QpcFrequency,
    IReadOnlyList<StuttometerEventCategoryCount> CategoryCounts)
{
    public string Source => "Stuttometer NDJSON v3";
    public int SchemaVersion => 3;
    public int RowCount => MetadataRows + EventRows;
    // The pinned NDJSON writer does not serialize a loss counter or completion receipt.
    public long? ReportedLostEvents => null;
    public bool? CaptureComplete => null;
    public double? FramesPerSecond => null;
    public bool CanAuthorizeActions => false;
}

public sealed record StuttometerEventStreamImportResult(
    StuttometerEventStreamImportStatus Status, StuttometerEventStreamSummary? Summary = null);

/// <summary>Read-only independent parser for the documented Stuttometer NDJSON v3 shape.</summary>
/// <remarks>
/// Format reference: official v0.16.2 at b444fed119aa7ae00eedf9f37aba31c9369cca70,
/// README's NDJSON contract, event record field widths and the serialized writer shape.
/// No upstream implementation or binary is incorporated. A syntactically valid file is not proof
/// of producer, capture completeness, event identity, causal diagnosis, or permission to act.
/// UTC anchor, ticks, process/thread IDs, addresses, payload, and duration are never returned.
/// Clock discontinuities count observed frequency changes or backwards anchor times only; a
/// lack of those observations does not prove wall-clock synchronization or an unbroken capture.
/// </remarks>
public static class StuttometerEventStreamImport
{
    public const int MaximumBytes = 128 * 1024 * 1024;
    public const int MaximumRows = 1_000_000;
    public const int MaximumLineBytes = 4096;
    public const int MaximumDepth = 8;
    private const int ReadBufferBytes = 16 * 1024;
    // FILETIME is Windows' count of 100ns ticks since 1601. This bound is the last representable UTC instant.
    private static readonly ulong MaximumFileTime = (ulong)DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc).ToFileTimeUtc();
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    // These are protocol identifiers, not interpretations of their associated event data.
    private static readonly HashSet<string> KnownCategories = new(StringComparer.Ordinal)
    {
        "ANTIMALWARE_SCAN", "AUDIO", "CSWITCH", "D3D12_PSO_CREATE", "DISK", "DPC", "DWM_GLITCH",
        "DXGI", "DXGKRNL_MMIOFLIP", "DXGKRNL_PRESENT", "DXGKRNL_VRAM_PAGING", "DXGKRNL_VSYNCDPC",
        "ISR", "MEM_PHYSICAL_ALLOC", "MEM_VIRTUAL_ALLOC", "MEM_WORKING_SET_TRIM", "PAGE_FAULT",
        "PROCESS", "PROFILE", "THERMAL_THROTTLE", "TRIGGER_FILTERED",
    };
    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        MaxDepth = MaximumDepth,
        AllowDuplicateProperties = false,
    };

    /// <summary>Reads from the current stream position and leaves the stream open. No native capture.</summary>
    /// <remarks>Cancellation and I/O errors propagate to the caller. No partially parsed result is returned on errors.</remarks>
    public static Task<StuttometerEventStreamImportResult> ReadAsync(Stream input, CancellationToken cancellationToken = default) =>
        ReadAsync(input, MaximumBytes, MaximumRows, MaximumLineBytes, cancellationToken);

    // Smaller limits exercise the identical admission gates in offline synthetic tests.
    internal static async Task<StuttometerEventStreamImportResult> ReadAsync(Stream input, int maxBytes,
        int maxRows, int maxLineBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!input.CanRead) throw new ArgumentException("Input must be readable.", nameof(input));
        if (maxBytes is <= 0 or > MaximumBytes || maxRows is <= 0 or > MaximumRows ||
            maxLineBytes is <= 0 or > MaximumLineBytes) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        cancellationToken.ThrowIfCancellationRequested();
        if (input.CanSeek && input.Length - input.Position > maxBytes) return new(StuttometerEventStreamImportStatus.TooLarge);

        var pool = ArrayPool<byte>.Shared;
        byte[] chunk = pool.Rent(ReadBufferBytes);
        byte[] line = pool.Rent(maxLineBytes);
        var counts = new Observation();
        int total = 0, lineLength = 0;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int read = await input.ReadAsync(chunk.AsMemory(0, Math.Min(ReadBufferBytes, maxBytes + 1 - total)),
                    cancellationToken).ConfigureAwait(false);
                total += read;
                if (total > maxBytes) return new(StuttometerEventStreamImportStatus.TooLarge);
                if (read == 0) break;

                int offset = 0;
                while (offset < read)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int newline = Array.IndexOf(chunk, (byte)'\n', offset, read - offset);
                    int end = newline < 0 ? read : newline;
                    int added = end - offset;
                    if (added > maxLineBytes - lineLength) return new(StuttometerEventStreamImportStatus.LineTooLong);
                    chunk.AsSpan(offset, added).CopyTo(line.AsSpan(lineLength));
                    lineLength += added;
                    if (newline < 0) break;

                    if (ReadLine(line.AsMemory(0, lineLength), counts, maxRows) is { } problem) return new(problem);
                    offset = newline + 1;
                    lineLength = 0;
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            bool unterminated = lineLength > 0;
            if (unterminated && ReadLine(line.AsMemory(0, lineLength), counts, maxRows) is { } finalProblem)
                return new(finalProblem);
            if (counts.Rows == 0) return new(StuttometerEventStreamImportStatus.InvalidJson);
            return new(StuttometerEventStreamImportStatus.Success, counts.Summarize(unterminated));
        }
        finally
        {
            pool.Return(line, clearArray: true);
            pool.Return(chunk, clearArray: true);
        }
    }

    private static StuttometerEventStreamImportStatus? ReadLine(ReadOnlyMemory<byte> line, Observation counts, int maxRows)
    {
        if (counts.Rows >= maxRows) return StuttometerEventStreamImportStatus.TooManyRows;
        if (counts.Rows == 0 && line.Span.StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) line = line[3..];
        ParsedRow row;
        try
        {
            _ = StrictUtf8.GetCharCount(line.Span);
            using var document = JsonDocument.Parse(line, DocumentOptions);
            if (ReadRow(document.RootElement, out row) is { } status) return status;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or DecoderFallbackException)
        {
            // JSON decoding can include untrusted text in errors. Do not return or log those messages.
            return StuttometerEventStreamImportStatus.InvalidJson;
        }
        counts.Add(row);
        return null;
    }

    private readonly record struct Anchor(ulong Frequency, ulong Utc, ulong Qpc)
    {
        public bool Usable => Frequency is > 0 and <= long.MaxValue && Utc > 0 && Utc <= MaximumFileTime && Qpc > 0;
    }
    private readonly record struct ParsedRow(Anchor? Clock, ulong Timestamp, string? Category);

    private static StuttometerEventStreamImportStatus? ReadRow(JsonElement root, out ParsedRow row)
    {
        row = default;
        if (root.ValueKind != JsonValueKind.Object || !UInt(root, "v", uint.MaxValue, out ulong version))
            return StuttometerEventStreamImportStatus.InvalidShape;
        if (version != 3) return StuttometerEventStreamImportStatus.UnsupportedSchema;

        // The reference writer stores flat records with exact fields. Additional shapes are not guessed.
        int fields = root.EnumerateObject().Count();
        if (root.TryGetProperty("type", out var type))
        {
            if (type.ValueKind != JsonValueKind.String || type.GetString() != "meta")
                return StuttometerEventStreamImportStatus.InvalidShape;
            if (fields != 6 || !root.TryGetProperty("time_domain", out var timeDomain) ||
                timeDomain.ValueKind != JsonValueKind.String || timeDomain.GetString() != "qpc" ||
                !UInt(root, "qpc_freq", ulong.MaxValue, out ulong frequency) ||
                !UInt(root, "sync_utc", ulong.MaxValue, out ulong utc) ||
                !UInt(root, "sync_qpc", ulong.MaxValue, out ulong qpc))
                return StuttometerEventStreamImportStatus.InvalidShape;
            row = new(new Anchor(frequency, utc, qpc), 0, null);
            return null;
        }

        if (fields != 12 || !UInt(root, "ts_qpc", ulong.MaxValue, out ulong tick) ||
            !root.TryGetProperty("cat", out var category) || category.ValueKind != JsonValueKind.String ||
            !UInt(root, "id", ushort.MaxValue, out _) || !UInt(root, "op", byte.MaxValue, out _) ||
            !UInt(root, "pid", uint.MaxValue, out _) || !UInt(root, "tid", uint.MaxValue, out _) ||
            !UInt(root, "cpu", byte.MaxValue, out _) || !UInt(root, "dur_us", uint.MaxValue, out _) ||
            !UInt(root, "aux", ulong.MaxValue, out _) || !UInt(root, "flags", ushort.MaxValue, out _) ||
            !UInt(root, "p", ulong.MaxValue, out _))
            return StuttometerEventStreamImportStatus.InvalidShape;
        string? text = category.GetString();
        if (string.IsNullOrWhiteSpace(text)) return StuttometerEventStreamImportStatus.InvalidShape;
        KnownCategories.TryGetValue(text, out string? canonical);
        row = new(null, tick, canonical);
        return null;
    }

    private static bool UInt(JsonElement root, string name, ulong maximum, out ulong value)
    {
        value = 0;
        return root.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.Number &&
            item.TryGetUInt64(out value) && value <= maximum;
    }

    private sealed class Observation
    {
        private Anchor? _anchor;
        private ulong? _lastTimestamp;
        private ulong? _frequency;
        private int _metadata, _events, _unknown, _missingClock, _missingTimestamp, _regressions,
            _unusableMetadata, _clockBreaks, _clockSegments;
        private readonly Dictionary<string, int> _categories = new(StringComparer.Ordinal);
        public int Rows => _metadata + _events;

        public void Add(ParsedRow row)
        {
            if (row.Clock is Anchor anchor)
            {
                _metadata++;
                if (!anchor.Usable)
                {
                    _unusableMetadata++;
                    _anchor = null;
                    _lastTimestamp = null;
                    return;
                }
                bool broken = _anchor is { } previous && (previous.Frequency != anchor.Frequency ||
                    previous.Qpc > anchor.Qpc || previous.Utc > anchor.Utc);
                if (broken)
                {
                    _clockBreaks++;
                    _lastTimestamp = null;
                }
                if (_anchor is null || broken) _clockSegments++;
                _anchor = anchor;
                _frequency ??= anchor.Frequency;
                return;
            }

            _events++;
            if (row.Category is string category) _categories[category] = _categories.GetValueOrDefault(category) + 1;
            else _unknown++;
            if (_anchor is null) _missingClock++;
            if (row.Timestamp == 0) _missingTimestamp++;
            if (_anchor is null || row.Timestamp == 0)
            {
                _lastTimestamp = null;
                return;
            }
            if (_lastTimestamp is ulong prior && row.Timestamp < prior) _regressions++;
            _lastTimestamp = row.Timestamp;
        }

        public StuttometerEventStreamSummary Summarize(bool unterminated) => new(
            _metadata, _events, _unknown, _missingClock, _missingTimestamp, _regressions,
            _unusableMetadata, _clockBreaks, _clockSegments, unterminated,
            _missingClock == 0 && _unusableMetadata == 0 && _clockBreaks == 0 ? _frequency : null,
            Array.AsReadOnly(_categories.OrderBy(x => x.Key, StringComparer.Ordinal)
                .Select(x => new StuttometerEventCategoryCount(x.Key, x.Value)).ToArray()));
    }
}
