using System.Text.Json;
using System.Text.Json.Serialization;
using Opti.Workflow.Game;

namespace Opti.Workflow.Stutter;

public enum StuttometerSuggestedFocus { None, UniqueKnownName, AmbiguousOrIncomplete }

/// <summary>Local grouping by an allowlisted safe basename, not PID or a verified process lifetime.</summary>
public sealed record StuttometerLocalProcessRow(int Ordinal, [property: JsonIgnore] string SafeName,
    int FrameLikeCount, int KnownGapCount, double? MaxReportedGapMs,
    IReadOnlyList<StuttometerReportedCategoryCount> Hypotheses, int UnknownHypothesisCount)
{
    public override string ToString() => $"Процесс {Ordinal}"; // local UI explicitly binds SafeName; default logs don't reveal it
}

/// <summary>Fixed reason and first-ranked classifier counts in retained audio-only detail rows; no endpoint or driver identity.</summary>
public sealed record StuttometerAudioDetailEvidence(int BufferUnderrunRows, int OtherOrUnknownReasonRows,
    IReadOnlyList<StuttometerReportedCategoryCount> RankOneHypotheses, int UnknownHypothesisRows);

/// <summary>Bounded detail-row projection. Counts are populations in the exported array, not all game events.
/// No frame rate, causal inference, PID, path or individual timestamps. Never used for actions.</summary>
public sealed record StuttometerLocalDetailBreakdown(int DetailCount, int FrameLikeReports, int AudioReports,
    int OtherOrUnrecognizedReports, int UnattributedFrameReports, int OmittedFrameReports,
    int AudioRowsWithKnownGlitchCount, long? SumReportedGlitchCount,
    int DetailTimestampsKnown, double? ObservedDetailSpanSeconds,
    IReadOnlyList<StuttometerLocalProcessRow> Rows, StuttometerSuggestedFocus SuggestedFocus, int? SuggestedOrdinal)
{
    public int NamedFrameReports => FrameLikeReports - UnattributedFrameReports - OmittedFrameReports;
    public bool IsVerifiedTarget => false;
    // Only fixed counts projected from retained AUDIO_GLITCH rows, never raw modules or endpoint/process attribution.
    public StuttometerAudioDetailEvidence? AudioEvidence { get; init; }
}

public static partial class StuttometerSessionImport
{
    public const int MaximumLocalProcessRows = 32;
    private const int MaximumDetailDiagnosisRows = 128;
    private const double MaximumReportedGapMs = 60_000;

    // Independent schema projection; no report graph, arbitrary text, path, PID or driver strings retained.
    private sealed class DetailProjectionBuilder
    {
        private enum Root { None, Trigger, Diagnoses, Timestamp }
        private enum Trigger { None, Source, Name, Duration, GlitchCount, Reason }
        private enum Diagnosis { None, Rank, Hypothesis }
        private enum EventKind { Other, FrameLike, Audio }
        private sealed class Row(string name)
        {
            public readonly string Name = name;
            public int Frames, Gaps, Unknown;
            public double? MaxGap;
            public readonly Dictionary<StuttometerReportedCategory, long> Counts = [];
        }
        private readonly Dictionary<string, Row> _rows = new(StringComparer.OrdinalIgnoreCase);
        private int _frames, _audio, _other, _unattributed, _omitted, _audioKnown, _timestamps;
        private int _audioUnderrun, _audioUnknownHypothesis;
        private readonly Dictionary<StuttometerReportedCategory,long> _audioHypotheses = [];
        private long _glitchSum;
        private DateTimeOffset? _oldest, _newest;
        private bool _inReport, _inTrigger, _inDiagnoses, _inDiagnosis, _triggerSeen, _diagnosesSeen, _timestampSeen;
        private bool _badSource, _badName, _badDuration, _badGlitch, _badDiagnosis, _badTimestamp;
        private bool _sourceSeen, _nameSeen, _durationSeen, _glitchSeen, _rankSeen, _hypothesisSeen;
        private bool _reasonSeen, _badReason, _underrunReason;
        private Root _rootNext;
        private Trigger _triggerNext;
        private Diagnosis _diagnosisNext;
        private EventKind _kind;
        private string? _name;
        private double? _duration;
        private long? _glitch, _rank;
        private StuttometerReportedCategory? _hypothesis, _top;
        private int _rankOne, _diagnosisRows;
        private DateTimeOffset? _timestamp;

        private void Begin()
        {
            _inReport = true; _inTrigger = _inDiagnoses = _inDiagnosis = false;
            _reasonSeen = _badReason = _underrunReason = false;
            _triggerSeen = _diagnosesSeen = _timestampSeen = false;
            _badSource = _badName = _badDuration = _badGlitch = _badDiagnosis = _badTimestamp = false;
            _sourceSeen = _nameSeen = _durationSeen = _glitchSeen = false;
            _rootNext = Root.None; _triggerNext = Trigger.None; _diagnosisNext = Diagnosis.None;
            _kind = EventKind.Other; _name = null; _duration = null; _glitch = null; _timestamp = null;
            _rankOne = _diagnosisRows = 0; _top = null;
        }

        public void Accept(ref Utf8JsonReader r)
        {
            var token = r.TokenType;
            if (r.CurrentDepth == 2)
            {
                if (token == JsonTokenType.StartObject) Begin();
                else if (token == JsonTokenType.EndObject && _inReport) { FinishReport(); _inReport = false; }
                return;
            }
            if (!_inReport) return;
            if (r.CurrentDepth == 3)
            {
                if (token == JsonTokenType.PropertyName)
                {
                    _rootNext = TextEquals(ref r, "trigger"u8) ? Root.Trigger :
                        TextEquals(ref r, "diagnoses"u8) ? Root.Diagnoses :
                        TextEquals(ref r, "timestamp_utc"u8) ? Root.Timestamp : Root.None;
                    if (_rootNext == Root.Trigger) { if (_triggerSeen) _badSource = true; _triggerSeen = true; }
                    else if (_rootNext == Root.Diagnoses) { if (_diagnosesSeen) _badDiagnosis = true; _diagnosesSeen = true; }
                    else if (_rootNext == Root.Timestamp) { if (_timestampSeen) _badTimestamp = true; _timestampSeen = true; }
                }
                else if (_rootNext != Root.None)
                {
                    if (_rootNext == Root.Trigger) { _inTrigger = token == JsonTokenType.StartObject; _badSource |= !_inTrigger; }
                    else if (_rootNext == Root.Diagnoses) { _inDiagnoses = token == JsonTokenType.StartArray; _badDiagnosis |= !_inDiagnoses; }
                    else if (TryExportedUtc(ref r, out var time)) _timestamp = time;
                    else _badTimestamp = true;
                    _rootNext = Root.None;
                }
                else if (token == JsonTokenType.EndObject) _inTrigger = false;
                else if (token == JsonTokenType.EndArray) _inDiagnoses = false;
                return;
            }
            if (_inTrigger && r.CurrentDepth == 4)
            {
                if (token == JsonTokenType.PropertyName)
                {
                    _triggerNext = TextEquals(ref r, "source"u8) ? Trigger.Source :
                        TextEquals(ref r, "target_process"u8) ? Trigger.Name :
                        TextEquals(ref r, "duration_ms"u8) ? Trigger.Duration :
                        TextEquals(ref r, "glitch_count"u8) ? Trigger.GlitchCount :
                        TextEquals(ref r, "reason"u8) ? Trigger.Reason : Trigger.None;
                    if (_triggerNext == Trigger.Source) { _badSource |= _sourceSeen; _sourceSeen = true; }
                    else if (_triggerNext == Trigger.Name) { _badName |= _nameSeen; _nameSeen = true; }
                    else if (_triggerNext == Trigger.Duration) { _badDuration |= _durationSeen; _durationSeen = true; }
                    else if (_triggerNext == Trigger.GlitchCount) { _badGlitch |= _glitchSeen; _glitchSeen = true; }
                    else if (_triggerNext == Trigger.Reason) { _badReason |= _reasonSeen; _reasonSeen = true; }
                }
                else if (_triggerNext != Trigger.None)
                {
                    switch (_triggerNext)
                    {
                        case Trigger.Source:
                            _kind = token == JsonTokenType.String && TextEquals(ref r, "DXGI_PRESENT_STUTTER"u8) ? EventKind.FrameLike :
                                token == JsonTokenType.String && TextEquals(ref r, "AUDIO_GLITCH"u8) ? EventKind.Audio : EventKind.Other;
                            break;
                        case Trigger.Name:
                            _name = TrySafeBasename(ref r); _badName |= _name is null; break;
                        case Trigger.Duration:
                            if (TryDuration(ref r, out double ms) && ms <= MaximumReportedGapMs) _duration = ms;
                            else _badDuration = true;
                            break;
                        case Trigger.Reason:
                            _underrunReason = token == JsonTokenType.String && TextEquals(ref r, "AUDIO_BUFFER_UNDERRUN"u8);
                            break;
                        case Trigger.GlitchCount:
                            if (TryCount(ref r, MaximumEvidenceCount, out long n)) _glitch = n;
                            else _badGlitch = true;
                            break;
                    }
                    _triggerNext = Trigger.None;
                }
                return;
            }
            if (!_inDiagnoses) return;
            if (r.CurrentDepth == 4)
            {
                if (token == JsonTokenType.StartObject)
                {
                    _inDiagnosis = true; _badDiagnosis |= ++_diagnosisRows > MaximumDetailDiagnosisRows;
                    _rankSeen = _hypothesisSeen = false; _rank = null; _hypothesis = null; _diagnosisNext = Diagnosis.None;
                }
                else if (token == JsonTokenType.EndObject && _inDiagnosis)
                {
                    _inDiagnosis = false;
                    if (_rank is 1) { _rankOne++; _top = _hypothesis; }
                    if (!_rankSeen || _rank is null) _badDiagnosis = true;
                }
                else if (token is not JsonTokenType.EndArray) _badDiagnosis = true;
                return;
            }
            if (!_inDiagnosis || r.CurrentDepth != 5 || _badDiagnosis) return;
            if (token == JsonTokenType.PropertyName)
            {
                _diagnosisNext = TextEquals(ref r, "rank"u8) ? Diagnosis.Rank :
                    TextEquals(ref r, "hypothesis"u8) ? Diagnosis.Hypothesis : Diagnosis.None;
                if (_diagnosisNext == Diagnosis.Rank) { _badDiagnosis |= _rankSeen; _rankSeen = true; }
                else if (_diagnosisNext == Diagnosis.Hypothesis) { _badDiagnosis |= _hypothesisSeen; _hypothesisSeen = true; }
            }
            else if (_diagnosisNext != Diagnosis.None)
            {
                if (_diagnosisNext == Diagnosis.Rank)
                {
                    if (TryCount(ref r, MaximumDetailDiagnosisRows, out long rank) && rank >= 1) _rank = rank;
                    else _badDiagnosis = true;
                }
                else if (token == JsonTokenType.String) _hypothesis = Shape.Category(ref r, false);
                else _badDiagnosis = true;
                _diagnosisNext = Diagnosis.None;
            }
        }

        private static string? TrySafeBasename(ref Utf8JsonReader r)
        {
            // Do not extract from paths, normalize Unicode, or surface arbitrary text.
            if (r.TokenType != JsonTokenType.String || r.ValueSpan.Length > 6 * 64) return null;
            string? name;
            try { name = r.GetString(); } catch (InvalidOperationException) { throw new JsonException("Invalid JSON text."); }
            if (name is not { Length: >= 5 and <= 64 } || !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                !char.IsAsciiLetterOrDigit(name[0]) || name.Contains("..", StringComparison.Ordinal) ||
                name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_'))) return null;
            return name;
        }

        private void FinishReport()
        {
            if (!_badTimestamp && _timestamp is { } time)
            {
                _timestamps++;
                if (_oldest is null || time < _oldest) _oldest = time;
                if (_newest is null || time > _newest) _newest = time;
            }
            if (_badSource || !_sourceSeen || _kind == EventKind.Other) { _other++; return; }
            if (_kind == EventKind.Audio)
            {
                _audio++;
                if (!_badGlitch && _glitch is long count) { _audioKnown++; _glitchSum += count; }
                if (_reasonSeen && !_badReason && _underrunReason) _audioUnderrun++;
                if (!_badDiagnosis && _rankOne == 1 && _top is { } audioCategory)
                    _audioHypotheses[audioCategory] = _audioHypotheses.GetValueOrDefault(audioCategory) + 1;
                else _audioUnknownHypothesis++;
                return; // independent audio rows, never joined to a process name or frame denominator
            }
            _frames++;
            if (_badName || _name is null) { _unattributed++; return; }
            if (!_rows.TryGetValue(_name, out Row? row))
            {
                if (_rows.Count >= MaximumLocalProcessRows) { _omitted++; return; }
                row = new(_name); _rows.Add(_name, row);
            }
            row.Frames++;
            if (!_badDuration && _duration is double ms) { row.Gaps++; row.MaxGap = Math.Max(row.MaxGap ?? 0, ms); }
            if (!_badDiagnosis && _rankOne == 1 && _top is { } category)
                row.Counts[category] = row.Counts.GetValueOrDefault(category) + 1;
            else row.Unknown++;
        }

        public StuttometerLocalDetailBreakdown Finish(int details)
        {
            // Ordinals apply only to this imported local view, never actual process identity.
            var rows = _rows.Values.OrderByDescending(row => row.Frames).ThenBy(row => row.Name, StringComparer.OrdinalIgnoreCase)
                .Select((row, i) => new StuttometerLocalProcessRow(i + 1, row.Name, row.Frames, row.Gaps, row.MaxGap,
                    Array.AsReadOnly(row.Counts.OrderByDescending(x => x.Value).ThenBy(x => x.Key).Select(x => new StuttometerReportedCategoryCount(x.Key, x.Value)).ToArray()), row.Unknown)).ToArray();
            var matches = rows.Where(row => BackgroundThrottler.KnownGames.Contains(row.SafeName[..^4], StringComparer.OrdinalIgnoreCase)).ToArray();
            var suggestion = _omitted > 0 || _unattributed > 0 || _other > 0 || matches.Length > 1 ? StuttometerSuggestedFocus.AmbiguousOrIncomplete :
                matches.Length == 1 ? StuttometerSuggestedFocus.UniqueKnownName : StuttometerSuggestedFocus.None;
            double? span = _oldest.HasValue && _newest.HasValue && _timestamps >= 2 ? (_newest.Value - _oldest.Value).TotalSeconds : null;
            if (span is > MaximumDurationMs / 1000) span = null;
            return new(details, _frames, _audio, _other, _unattributed, _omitted, _audioKnown,
                _audioKnown > 0 ? _glitchSum : null, _timestamps, span, Array.AsReadOnly(rows), suggestion,
                suggestion == StuttometerSuggestedFocus.UniqueKnownName ? matches[0].Ordinal : null)
            {
                AudioEvidence = _audio == 0 ? null : new(_audioUnderrun, _audio - _audioUnderrun,
                    Array.AsReadOnly(_audioHypotheses.OrderByDescending(x => x.Value).ThenBy(x => x.Key)
                        .Select(x => new StuttometerReportedCategoryCount(x.Key, x.Value)).ToArray()), _audioUnknownHypothesis)
            };
        }
    }
}
