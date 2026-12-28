#pragma once

// Disconnected, fixed own-child fixture contract, not production capture or FPS.
#include <array>
#include <cstddef>
#include <cstdint>
#include <string_view>

namespace opti::warp_fixture {

// There is deliberately no command-line, environment, compiler macro or other activation override.
inline constexpr bool native_fixture_approved = false;
inline constexpr std::size_t present_count = 16;
inline constexpr std::uint32_t present_flags = 8; // DXGI_PRESENT_DO_NOT_WAIT, never DXGI_PRESENT_TEST
inline constexpr std::uint32_t sync_interval = 0;
inline constexpr std::uint64_t maximum_qpc_frequency = 10'000'000'000ULL;
inline constexpr std::size_t maximum_metadata_bytes = 64 * 1024;

struct ProviderGuid {
    std::uint32_t data1;
    std::uint16_t data2, data3;
    std::array<std::uint8_t, 8> data4;
};
constexpr bool same_provider(const ProviderGuid& a, const ProviderGuid& b) noexcept {
    if (a.data1 != b.data1 || a.data2 != b.data2 || a.data3 != b.data3) return false;
    for (std::size_t i = 0; i < a.data4.size(); ++i) if (a.data4[i] != b.data4[i]) return false;
    return true;
}
inline constexpr ProviderGuid candidate_dxgi{0xca11c036, 0x0102, 0x4a2d, {0xa6,0xad,0xf0,0x3c,0xfe,0xd5,0xd3,0xc9}};
struct Descriptor { std::uint16_t id; std::uint8_t version, channel, level, opcode; std::uint16_t task; std::uint64_t keyword; };
// Exact installed descriptor observed on the hosted Windows SDK runner (CI 293dc964).
// Runtime event decoding/payload and map identity remain separate, unverified gates.
inline constexpr Descriptor candidate_start{42, 0, 0x10, 0, 1, 9, 0x8000000000000002ULL};
constexpr bool same_descriptor(const Descriptor& a, const Descriptor& b) noexcept {
    return a.id == b.id && a.version == b.version && a.channel == b.channel && a.level == b.level &&
        a.opcode == b.opcode && a.task == b.task && a.keyword == b.keyword;
}

enum class Field { Unknown, SwapChainOpaque, Flags, SyncInterval, DirtyRects, ScrollRects };
enum class ScalarEncoding { Unsupported, Pointer64, Unsigned64, Hex64, Unsigned32, Signed32, Hex32 };
enum class OutputEncoding { Unsupported, DefaultNumeric, HexNumeric, SignedNumeric, UnsignedNumeric };
using MapIdentifier = std::array<char,81>;
constexpr bool map_identifier_letter(char c) noexcept {
    return (c>='a'&&c<='z')||(c>='A'&&c<='Z')||(c>='0'&&c<='9')||c=='_';
}
constexpr bool map_identifier_character(char c) noexcept {
    return map_identifier_letter(c)||c=='.'||c=='-'||c==':';
}
constexpr bool valid_map_identifier(const MapIdentifier& id) noexcept {
    if(!map_identifier_letter(id[0]))return false;
    bool ended=false;
    for(char c:id) {
        if(!c)ended=true;
        else if(ended||!map_identifier_character(c))return false;
    }
    return ended;
}
constexpr bool same_map_identifier(const MapIdentifier& a,const MapIdentifier& b) noexcept {
    for(std::size_t i=0;i<a.size();++i)if(a[i]!=b[i])return false;
    return true;
}
struct ManifestField {
    Field name = Field::Unknown;
    ScalarEncoding encoding = ScalarEncoding::Unsupported;
    OutputEncoding output = OutputEncoding::Unsupported;
    std::uint16_t raw_in_type = 0, raw_out_type = 0;
    std::uint32_t flags = 0;
    std::uint16_t count = 0, length = 0;
    bool has_map = false;
    MapIdentifier map_name{}; // actual bounded schema identity, never map values or an address
};
inline constexpr std::size_t candidate_property_count = 5;
struct ManifestReceipt {
    ProviderGuid provider{};
    Descriptor descriptor{};
    bool manifest_xml = false, regular_event_template = false;
    std::uint32_t raw_template_flags = 0;
    std::size_t property_count = 0, top_level_count = 0;
    std::array<ManifestField, candidate_property_count> fields{};
};
constexpr Field named_field(std::string_view name) noexcept {
    return name == "pIDXGISwapChain" ? Field::SwapChainOpaque : name == "Flags" ? Field::Flags :
        name == "SyncInterval" ? Field::SyncInterval : name == "DirtyRects" ? Field::DirtyRects :
        name == "ScrollRects" ? Field::ScrollRects : Field::Unknown;
}
constexpr bool candidate_property(const ManifestField& f) noexcept {
    // Exact five ordered scalars observed by installed TDH in Windows CI 293dc964.
    // Map presence was observed only for Flags; the actual map identifier must be read
    // and matched across installed/event metadata, not guessed or interpreted.
    if(f.flags!=0||f.count!=1)return false;
    if(f.name==Field::SwapChainOpaque)return f.encoding==ScalarEncoding::Pointer64&&f.output==OutputEncoding::HexNumeric&&
        f.raw_in_type==16&&f.raw_out_type==19&&f.length==8&&!f.has_map&&same_map_identifier(f.map_name,{});
    if(f.name!=Field::Flags&&f.name!=Field::SyncInterval&&f.name!=Field::DirtyRects&&f.name!=Field::ScrollRects)return false;
    if(f.encoding!=ScalarEncoding::Unsigned32||f.output!=OutputEncoding::UnsignedNumeric||f.raw_in_type!=8||f.raw_out_type!=8||f.length!=4)return false;
    return f.name==Field::Flags ? f.has_map&&valid_map_identifier(f.map_name)
        : !f.has_map&&same_map_identifier(f.map_name,{});
}
constexpr bool candidate_shape(const ManifestReceipt& s) noexcept {
    if (!same_provider(s.provider, candidate_dxgi) || !same_descriptor(s.descriptor, candidate_start) || !s.manifest_xml ||
        !s.regular_event_template || s.raw_template_flags != 1 || s.property_count != candidate_property_count ||
        s.top_level_count != candidate_property_count) return false;
    constexpr std::array<Field,candidate_property_count> observed{Field::SwapChainOpaque,Field::Flags,Field::SyncInterval,Field::DirtyRects,Field::ScrollRects};
    for(std::size_t i=0;i<observed.size();++i)if(s.fields[i].name!=observed[i]||!candidate_property(s.fields[i]))return false;
    return true;
}
constexpr bool exact_schema(const ManifestReceipt& a, const ManifestReceipt& b) noexcept {
    if (!candidate_shape(a) || !candidate_shape(b)) return false;
    for (std::size_t i = 0; i < a.fields.size(); ++i) {
        const auto& x = a.fields[i]; const auto& y = b.fields[i];
        if (x.name != y.name || x.encoding != y.encoding || x.output != y.output || x.raw_in_type != y.raw_in_type || x.raw_out_type != y.raw_out_type ||
            x.flags != y.flags || x.count != y.count || x.length != y.length || x.has_map != y.has_map || !same_map_identifier(x.map_name,y.map_name))
            return false;
    }
    return true;
}

// Producer measures actual local call brackets, not hypothetical frame times. No identities or payload addresses in this receipt.
struct CallBracket { std::int64_t before_qpc = 0, after_qpc = 0; std::int32_t result = -1; };
struct ProducerReceipt {
    std::uint64_t qpc_frequency = 0;
    std::size_t calls = 0;
    std::array<CallBracket, present_count> attempts{};
};
// Candidate TDH-decoded fields only, transient within own fixture. Never emit pid/raw qpc/opaque pointer to report/log.
struct CandidateEvent {
    ProviderGuid provider{};
    Descriptor descriptor{};
    std::uint32_t pid = 0;
    std::int64_t raw_qpc = 0;
    std::uint64_t opaque_stream = 0;
    std::uint32_t flags = 0, sync = 0;
};
enum class NativeDecodeStatus { GateClosed, Unavailable, Invalid, CandidateOnly };
enum class FixtureResult { GateClosed, InvalidSchema, InvalidEvidence, CountMismatch, LossNotConfirmedZero, UnexpectedEvent,
    AmbiguousStream, NonMonotone, IncompleteCall, FixtureCadenceOnly };
enum class LossReceipt { Unknown, ReportedNonzero, ReportedZero };
struct CadenceReceipt {
    FixtureResult result = FixtureResult::InvalidEvidence;
    std::size_t calls = 0, intervals = 0;
    double minimum_ms = 0, average_ms = 0, maximum_ms = 0;
    // This module cannot authorize native capture or display/FPS. No raw fields in the outward aggregate.
    constexpr bool native_capture() const noexcept { return false; }
};

// Pure fixture cross-check of one-to-one call brackets; actual logger ownership, PID lifetime, modern provider,
// QPC clock and callback/drain receipts remain independent prerequisites. No sorting, gap fill or FPS conversion.
inline CadenceReceipt normalize_candidate_fixture(const ManifestReceipt& installed_candidate, const ProducerReceipt& producer,
    const std::array<CandidateEvent, present_count>& records, std::size_t received_count, std::uint32_t expected_own_child_pid,
    std::uint64_t trace_qpc_frequency, LossReceipt loss) noexcept {
    if (!candidate_shape(installed_candidate)) return {FixtureResult::InvalidSchema};
    if (loss != LossReceipt::ReportedZero) return {FixtureResult::LossNotConfirmedZero};
    if (producer.calls != present_count || received_count != present_count) return {FixtureResult::CountMismatch};
    if (expected_own_child_pid == 0 || producer.qpc_frequency == 0 || producer.qpc_frequency > maximum_qpc_frequency ||
        producer.qpc_frequency != trace_qpc_frequency) return {FixtureResult::InvalidEvidence};
    std::int64_t previous_event = 0, previous_call_end = 0;
    std::uint64_t stream = 0;
    double sum = 0, min = 0, max = 0;
    for (std::size_t i = 0; i < present_count; ++i) {
        const auto& call = producer.attempts[i]; const auto& e = records[i];
        // S_OK only. An API test, occluded status, still-drawing or other failure cannot assert accepted call cadence.
        if (call.result != 0 || call.before_qpc <= 0 || call.after_qpc < call.before_qpc ||
            (i && call.before_qpc <= previous_call_end)) return {FixtureResult::IncompleteCall};
        if (!same_provider(e.provider, candidate_dxgi) || !same_descriptor(e.descriptor, candidate_start) ||
            e.pid != expected_own_child_pid || e.flags != present_flags || e.sync != sync_interval ||
            e.raw_qpc < call.before_qpc || e.raw_qpc > call.after_qpc) return {FixtureResult::UnexpectedEvent};
        if (!e.opaque_stream || (i && e.opaque_stream != stream)) return {FixtureResult::AmbiguousStream};
        if (i) {
            if (e.raw_qpc <= previous_event) return {FixtureResult::NonMonotone};
            const double ms = static_cast<double>(e.raw_qpc - previous_event) * 1000.0 / static_cast<double>(trace_qpc_frequency);
            // Fixed fixture duration is small; a clock/lifecycle anomaly should not synthesize plausible timing.
            if (!(ms > 0) || ms > 5000) return {FixtureResult::InvalidEvidence};
            if (i == 1 || ms < min) min = ms;
            if (i == 1 || ms > max) max = ms;
            sum += ms;
        }
        stream = e.opaque_stream; previous_event = e.raw_qpc; previous_call_end = call.after_qpc;
    }
    return {FixtureResult::FixtureCadenceOnly, present_count, present_count - 1, min, sum / (present_count - 1), max};
}

} // namespace opti::warp_fixture
