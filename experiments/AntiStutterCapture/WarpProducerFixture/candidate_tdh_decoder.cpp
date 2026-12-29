// Dormant SDK decoder for the fixed, future own-child DXGI fixture only.
// This TU cannot enable a provider, open a trace/session/process, or publish measurements.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <evntrace.h>
#include <evntcons.h>
#include <tdh.h>
#include "fixture_contract.hpp"
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <new>
#include <vector>

#pragma comment(lib, "tdh.lib")

namespace opti::warp_fixture {
static_assert(sizeof(void*) == 8, "Fixture is intentionally x64 only");
static_assert(sizeof(wchar_t) == 2);
static_assert(TEMPLATE_EVENT_DATA == 1);
static_assert(TDH_INTYPE_POINTER==16 && TDH_OUTTYPE_HEXINT64==19 && TDH_INTYPE_UINT32==8 && TDH_OUTTYPE_UNSIGNEDINT==8);

namespace {
constexpr GUID native_provider() noexcept {
    const auto& g = candidate_dxgi;
    return GUID{g.data1, g.data2, g.data3, {g.data4[0],g.data4[1],g.data4[2],g.data4[3],g.data4[4],g.data4[5],g.data4[6],g.data4[7]}};
}
constexpr EVENT_DESCRIPTOR native_descriptor() noexcept {
    const auto& e = candidate_start;
    return EVENT_DESCRIPTOR{e.id,e.version,e.channel,e.level,e.opcode,e.task,e.keyword};
}
ProviderGuid portable_provider(const GUID& g) noexcept {
    return {g.Data1,g.Data2,g.Data3,{g.Data4[0],g.Data4[1],g.Data4[2],g.Data4[3],g.Data4[4],g.Data4[5],g.Data4[6],g.Data4[7]}};
}
Descriptor portable_descriptor(const EVENT_DESCRIPTOR& e) noexcept {
    return {e.Id,e.Version,e.Channel,e.Level,e.Opcode,e.Task,e.Keyword};
}

constexpr std::size_t metadata_header = offsetof(TRACE_EVENT_INFO, EventPropertyInfoArray);
constexpr std::size_t metadata_minimum = metadata_header + candidate_property_count * sizeof(EVENT_PROPERTY_INFO);

Field bounded_field_name(const std::uint8_t* data, std::size_t bytes, ULONG offset) noexcept {
    // Whitelist only; do not retain or print names from an unverified metadata buffer.
    if (offset < metadata_minimum || offset >= bytes || offset % sizeof(wchar_t) != 0) return Field::Unknown;
    char name[32]{};
    for (std::size_t i = 0; i < sizeof(name); ++i) {
        const auto start = static_cast<std::size_t>(offset) + i * sizeof(wchar_t);
        if (start > bytes || bytes - start < sizeof(wchar_t)) return Field::Unknown;
        wchar_t character{};
        std::memcpy(&character, data + start, sizeof(character));
        if (character == 0) return named_field(std::string_view{name,i});
        if (character < 0x20 || character > 0x7e) return Field::Unknown;
        name[i] = static_cast<char>(character);
    }
    return Field::Unknown;
}
bool bounded_map_identifier(const std::uint8_t* data,std::size_t bytes,ULONG offset,MapIdentifier& out) noexcept {
    out={};
    if(offset<metadata_minimum||offset>=bytes||offset%sizeof(wchar_t)!=0)return false;
    for(std::size_t i=0;i<out.size();++i) {
        const auto start=static_cast<std::size_t>(offset)+i*sizeof(wchar_t);
        if(start>bytes||bytes-start<sizeof(wchar_t))return false;
        wchar_t c{};std::memcpy(&c,data+start,sizeof(c));
        if(!c)return valid_map_identifier(out);
        if(c>0x7f||!map_identifier_character(static_cast<char>(c)))return false;
        out[i]=static_cast<char>(c);
    }
    return false;
}
ScalarEncoding input_encoding(USHORT type) noexcept {
    switch (type) {
        case TDH_INTYPE_POINTER: return ScalarEncoding::Pointer64; // only x64 EVENT_HEADER, verified separately
        case TDH_INTYPE_UINT64: return ScalarEncoding::Unsigned64;
        case TDH_INTYPE_HEXINT64: return ScalarEncoding::Hex64;
        case TDH_INTYPE_UINT32: return ScalarEncoding::Unsigned32;
        case TDH_INTYPE_INT32: return ScalarEncoding::Signed32;
        case TDH_INTYPE_HEXINT32: return ScalarEncoding::Hex32;
        default: return ScalarEncoding::Unsupported;
    }
}
OutputEncoding output_encoding(USHORT type) noexcept {
    switch (type) {
        case TDH_OUTTYPE_NULL: return OutputEncoding::DefaultNumeric;
        case TDH_OUTTYPE_HEXINT32: case TDH_OUTTYPE_HEXINT64: return OutputEncoding::HexNumeric;
        case TDH_OUTTYPE_INT: case TDH_OUTTYPE_LONG: return OutputEncoding::SignedNumeric;
        case TDH_OUTTYPE_UNSIGNEDINT: case TDH_OUTTYPE_UNSIGNEDLONG: return OutputEncoding::UnsignedNumeric;
        default: return OutputEncoding::Unsupported;
    }
}
bool read_metadata_receipt(const TRACE_EVENT_INFO* info, std::size_t bytes, ManifestReceipt& out) noexcept {
    out = {};
    if (!info || bytes < metadata_minimum || bytes > maximum_metadata_bytes ||
        info->PropertyCount != candidate_property_count || info->TopLevelPropertyCount != candidate_property_count) return false;
    ManifestReceipt receipt{};
    receipt.provider = portable_provider(info->ProviderGuid);
    receipt.descriptor = portable_descriptor(info->EventDescriptor);
    receipt.manifest_xml = info->DecodingSource == DecodingSourceXMLFile;
    receipt.raw_template_flags = static_cast<std::uint32_t>(info->Flags);
    receipt.regular_event_template = info->Flags == TEMPLATE_EVENT_DATA;
    receipt.property_count = info->PropertyCount;
    receipt.top_level_count = info->TopLevelPropertyCount;
    if (!receipt.manifest_xml || !receipt.regular_event_template ||
        !same_provider(receipt.provider,candidate_dxgi) || !same_descriptor(receipt.descriptor,candidate_start)) return false;
    const auto* raw = reinterpret_cast<const std::uint8_t*>(info);
    for (std::size_t i = 0; i < receipt.fields.size(); ++i) {
        const auto& property = info->EventPropertyInfoArray[i];
        // Do not interpret the nonStructType union for custom or variable-length data.
        if (property.Flags != 0 || property.count != 1) return false;
        auto& f = receipt.fields[i];
        f.name = bounded_field_name(raw,bytes,property.NameOffset);
        f.raw_in_type = property.nonStructType.InType;
        f.raw_out_type = property.nonStructType.OutType;
        f.encoding = input_encoding(f.raw_in_type);
        f.output = output_encoding(f.raw_out_type);
        f.flags = static_cast<std::uint32_t>(property.Flags);
        f.count = property.count;
        f.length = property.length;
        f.has_map = property.nonStructType.MapNameOffset != 0;
        if(f.has_map && (f.name!=Field::Flags || !bounded_map_identifier(raw,bytes,property.nonStructType.MapNameOffset,f.map_name)))return false;
    }
    if (!candidate_shape(receipt)) return false;
    out = receipt;
    return true;
}

template <typename ReadMetadata>
NativeDecodeStatus query_metadata(ReadMetadata read, ManifestReceipt& out) {
    out = {};
    ULONG needed = 0;
    if (read(nullptr,&needed) != ERROR_INSUFFICIENT_BUFFER) return NativeDecodeStatus::Unavailable;
    if (needed < metadata_minimum || needed > maximum_metadata_bytes) return NativeDecodeStatus::Invalid;
    // Aligned bounded storage; one query for size, one read, no reallocation/retry if metadata changed.
    try {
        std::vector<std::uint64_t> storage((needed + sizeof(std::uint64_t)-1) / sizeof(std::uint64_t),0);
        ULONG returned = needed;
        auto* result = reinterpret_cast<PTRACE_EVENT_INFO>(storage.data());
        if (read(result,&returned) != ERROR_SUCCESS) return NativeDecodeStatus::Unavailable;
        return returned <= needed && read_metadata_receipt(result,returned,out)
            ? NativeDecodeStatus::CandidateOnly : NativeDecodeStatus::Invalid;
    } catch (const std::bad_alloc&) {
        return NativeDecodeStatus::Unavailable;
    }
}

bool fixed_scalar_size(EVENT_RECORD& record,const wchar_t* name,ULONG width) {
    PROPERTY_DATA_DESCRIPTOR property{};
    property.PropertyName=reinterpret_cast<ULONGLONG>(name);property.ArrayIndex=static_cast<ULONG>(-1);
    ULONG actual{};
    return (width==4||width==8)&&TdhGetPropertySize(&record,0,nullptr,1,&property,&actual)==ERROR_SUCCESS&&actual==width;
}
bool read_fixed_scalar(EVENT_RECORD& record, const wchar_t* name, ULONG width, std::uint64_t& value) {
    value = 0;
    PROPERTY_DATA_DESCRIPTOR property{};
    property.PropertyName = reinterpret_cast<ULONGLONG>(name);
    property.ArrayIndex = static_cast<ULONG>(-1); // non-array property
    ULONG returned = 0;
    if ((width != 4 && width != 8) ||
        TdhGetPropertySize(&record,0,nullptr,1,&property,&returned) != ERROR_SUCCESS || returned != width) return false;
    std::uint8_t bytes[8]{};
    if (TdhGetProperty(&record,0,nullptr,1,&property,width,bytes) != ERROR_SUCCESS) return false;
    // Raw scalar only, never dereference pIDXGISwapChain, never examine arbitrary payload offsets.
    for (ULONG i = 0; i < width; ++i) value |= static_cast<std::uint64_t>(bytes[i]) << (8*i);
    return true;
}

bool exact_record_header(const EVENT_RECORD& record, std::uint32_t pid, std::int64_t first_qpc, std::int64_t last_qpc) noexcept {
    const auto& h = record.EventHeader;
    constexpr USHORT reject = EVENT_HEADER_FLAG_32_BIT_HEADER | EVENT_HEADER_FLAG_STRING_ONLY |
        EVENT_HEADER_FLAG_TRACE_MESSAGE | EVENT_HEADER_FLAG_CLASSIC_HEADER;
    return pid != 0 && h.ProcessId == pid && first_qpc > 0 && last_qpc >= first_qpc &&
        h.TimeStamp.QuadPart >= first_qpc && h.TimeStamp.QuadPart <= last_qpc &&
        same_provider(portable_provider(h.ProviderId),candidate_dxgi) &&
        same_descriptor(portable_descriptor(h.EventDescriptor),candidate_start) &&
        (h.Flags & EVENT_HEADER_FLAG_64_BIT_HEADER) != 0 && (h.Flags & reject) == 0 &&
        // The five observed fixed metadata widths suggest a 24-byte x64 payload;
        // actual event length is still unverified. Any other length is no proof.
        record.UserData != nullptr && record.UserDataLength == 24;
}
} // namespace

// Both exports are hard-closed before allocation/syscalls. These are isolated source only, not a plan to activate ETW.
NativeDecodeStatus read_candidate_manifest(ManifestReceipt& out) {
    out = {};
    if (!native_fixture_approved) return NativeDecodeStatus::GateClosed;
    auto guid = native_provider();
    auto descriptor = native_descriptor();
    return query_metadata([&](PTRACE_EVENT_INFO info,PULONG bytes) {
        return TdhGetManifestEventInformation(&guid,&descriptor,info,bytes);
    },out);
}

// Future callback must independently prove exact owned session/filter, exact held own child identity,
// x64 producer, lifetime through terminal drain and raw QPC clock. Caller-supplied PID/range is merely
// a supplemental consistency check, not that proof. No EVENT_RECORD pointer or raw address retained externally.
NativeDecodeStatus decode_candidate_event(EVENT_RECORD& record, const ManifestReceipt& reviewed,
    std::uint32_t expected_own_child_pid, std::int64_t first_qpc, std::int64_t last_qpc, CandidateEvent& out) {
    out = {};
    if (!native_fixture_approved) return NativeDecodeStatus::GateClosed;
    if (!candidate_shape(reviewed) || !exact_record_header(record,expected_own_child_pid,first_qpc,last_qpc))
        return NativeDecodeStatus::Invalid;
    ManifestReceipt actual{};
    const auto status = query_metadata([&](PTRACE_EVENT_INFO info,PULONG bytes) {
        return TdhGetEventInformation(&record,0,nullptr,info,bytes);
    },actual);
    if (status != NativeDecodeStatus::CandidateOnly) return status;
    if (!exact_schema(reviewed,actual) || !fixed_scalar_size(record,L"DirtyRects",4) ||
        !fixed_scalar_size(record,L"ScrollRects",4)) return NativeDecodeStatus::Invalid;
    // Do not fetch or interpret the two extra scalar values or Flags map values.
    std::uint64_t stream = 0, flags = 0, sync = 0;
    if (!read_fixed_scalar(record,L"pIDXGISwapChain",8,stream) ||
        !read_fixed_scalar(record,L"Flags",4,flags) || !read_fixed_scalar(record,L"SyncInterval",4,sync) ||
        stream == 0 || flags != present_flags || sync != sync_interval) return NativeDecodeStatus::Invalid;
    out = {candidate_dxgi,candidate_start,expected_own_child_pid,record.EventHeader.TimeStamp.QuadPart,stream,
        static_cast<std::uint32_t>(flags),static_cast<std::uint32_t>(sync)};
    return NativeDecodeStatus::CandidateOnly;
}
} // namespace opti::warp_fixture
