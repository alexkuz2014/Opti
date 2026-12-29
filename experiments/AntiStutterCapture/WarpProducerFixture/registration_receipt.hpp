#pragma once
#include <cstdint>
#include <cstddef>

namespace opti::warp_fixture {
// No PID, session/logger ID, name, handle, payload or foreign instance contents.
// A diagnostic class never grants provider control. Only the original exact
// live-own-instance predicate can yield ModernUnused, and even that is not custody.
enum class Registration : unsigned { Unknown, ModernUnused, MissingOwnRegistration, AlreadyEnabled,
    LegacyOrPreEnabled, Ambiguous, StaleChild };
enum class RegistrationPhase { NotQueried, HeldBefore, SizeCall, SizeBounds, Allocation, HeldAfterSize,
    ReadCall, ReadBounds, HeldAfterRead, Header, InstanceBounds, EnableBounds, NextOffset,
    LastExtent, OwnLedger, HeldTerminal, Classified };
enum class RegistrationClass { NotQueried, Stale, ApiNotFound, ApiEmptyStatus, ApiUnsupported, ApiDenied,
    ApiBufferChanged, ApiUnexpected, OverBudget, Malformed, AllocationUnavailable, EmptyLedger,
    MissingOwn, ModernUnused, AlreadyEnabled, LegacyOrPreEnabled, UnknownOwnFlags, DuplicateOwn, OtherUncertain };
inline constexpr std::uint32_t registration_not_called=0xffffffffu;
// The documented final NextOffset must be zero. After all listed records fit in
// the exact returned buffer, only a small all-zero terminal tail is tolerated for
// read-only classification. This is a conservative fixture bound, not an asserted
// Windows padding format. Never interpret extra bytes as records or other data.
inline constexpr std::size_t maximum_zero_terminal_tail=64;
enum class TerminalExtent { NotExamined, Exact, ZeroTail, NonzeroNext, Malformed, OverBudget, NonzeroTail };
struct TerminalExtentReceipt {
    TerminalExtent kind=TerminalExtent::NotExamined;
    std::uint32_t next=registration_not_called,tail_bytes=0;
    unsigned tail_zero=2; // 0 nonzero, 1 all zero (including empty), 2 not examined
};
constexpr TerminalExtentReceipt inspect_terminal_extent(std::uint32_t next,const unsigned char* last_block,
    std::size_t remaining,std::size_t complete_block) noexcept {
    TerminalExtentReceipt out{};out.next=next;
    if(!last_block||remaining>65536||!complete_block||complete_block>remaining) {out.kind=TerminalExtent::Malformed;return out;}
    const auto tail=remaining-complete_block;
    out.tail_bytes=static_cast<std::uint32_t>(tail);
    if(next!=0) {out.kind=TerminalExtent::NonzeroNext;return out;}
    if(tail>maximum_zero_terminal_tail) {out.kind=TerminalExtent::OverBudget;return out;}
    for(std::size_t i=complete_block;i<remaining;++i) {
        if(last_block[i]!=0) {out.kind=TerminalExtent::NonzeroTail;out.tail_zero=0;return out;}
    }
    out.tail_zero=1;out.kind=tail?TerminalExtent::ZeroTail:TerminalExtent::Exact;return out;
}
constexpr bool terminal_extent_accepted(const TerminalExtentReceipt& r) noexcept {
    return r.next==0&&r.tail_zero==1&&((r.kind==TerminalExtent::Exact&&r.tail_bytes==0)||
        (r.kind==TerminalExtent::ZeroTail&&r.tail_bytes>0&&r.tail_bytes<=maximum_zero_terminal_tail));
}
constexpr const char* terminal_extent_name(TerminalExtent kind) noexcept {
    switch(kind) {
        case TerminalExtent::NotExamined:return "not-examined";
        case TerminalExtent::Exact:return "exact";
        case TerminalExtent::ZeroTail:return "zero-tail";
        case TerminalExtent::NonzeroNext:return "nonzero-next";
        case TerminalExtent::Malformed:return "malformed";
        case TerminalExtent::OverBudget:return "over-budget";
        case TerminalExtent::NonzeroTail:return "nonzero-tail";
    }
    return "invalid";
}
struct RegistrationReceipt {
    Registration outcome=Registration::Unknown;
    RegistrationPhase phase=RegistrationPhase::NotQueried;
    RegistrationClass ledger=RegistrationClass::NotQueried;
    std::uint32_t size_status=registration_not_called,read_status=registration_not_called,required=0,returned=0;
    bool live_before=false,live_after=false;
    TerminalExtentReceipt terminal{};
};
// Win32 status names only. EnumerateTraceGuidsEx documents system error codes,
// not that these not-found/empty statuses prove absence of our registered instance.
// Only a successfully parsed complete returned ledger can prove missing own instance.
constexpr RegistrationClass registration_api_class(std::uint32_t code) noexcept {
    switch(code) {
        case 2: case 1168: return RegistrationClass::ApiNotFound;
        case 4306: return RegistrationClass::ApiEmptyStatus;
        case 50: case 120: return RegistrationClass::ApiUnsupported;
        case 5: case 1314: return RegistrationClass::ApiDenied;
        case 122: return RegistrationClass::ApiBufferChanged;
        default: return RegistrationClass::ApiUnexpected;
    }
}
constexpr const char* registration_phase_name(RegistrationPhase phase) noexcept {
    switch(phase) {
        case RegistrationPhase::NotQueried:return "not-queried";
        case RegistrationPhase::HeldBefore:return "held-before";
        case RegistrationPhase::SizeCall:return "size-call";
        case RegistrationPhase::SizeBounds:return "size-bounds";
        case RegistrationPhase::Allocation:return "allocation";
        case RegistrationPhase::HeldAfterSize:return "held-after-size";
        case RegistrationPhase::ReadCall:return "read-call";
        case RegistrationPhase::ReadBounds:return "read-bounds";
        case RegistrationPhase::HeldAfterRead:return "held-after-read";
        case RegistrationPhase::Header:return "header";
        case RegistrationPhase::InstanceBounds:return "instance-bounds";
        case RegistrationPhase::EnableBounds:return "enable-bounds";
        case RegistrationPhase::NextOffset:return "next-offset";
        case RegistrationPhase::LastExtent:return "last-extent";
        case RegistrationPhase::OwnLedger:return "own-ledger";
        case RegistrationPhase::HeldTerminal:return "held-terminal";
        case RegistrationPhase::Classified:return "classified";
    }
    return "invalid";
}
constexpr const char* registration_class_name(RegistrationClass ledger) noexcept {
    switch(ledger) {
        case RegistrationClass::NotQueried:return "not-queried";
        case RegistrationClass::Stale:return "stale";
        case RegistrationClass::ApiNotFound:return "api-not-found";
        case RegistrationClass::ApiEmptyStatus:return "api-empty-status";
        case RegistrationClass::ApiUnsupported:return "api-unsupported";
        case RegistrationClass::ApiDenied:return "api-denied";
        case RegistrationClass::ApiBufferChanged:return "api-buffer-changed";
        case RegistrationClass::ApiUnexpected:return "api-unexpected";
        case RegistrationClass::OverBudget:return "over-budget";
        case RegistrationClass::Malformed:return "malformed";
        case RegistrationClass::AllocationUnavailable:return "allocation-unavailable";
        case RegistrationClass::EmptyLedger:return "empty-ledger";
        case RegistrationClass::MissingOwn:return "missing-own";
        case RegistrationClass::ModernUnused:return "modern-unused";
        case RegistrationClass::AlreadyEnabled:return "already-enabled";
        case RegistrationClass::LegacyOrPreEnabled:return "legacy-or-preenabled";
        case RegistrationClass::UnknownOwnFlags:return "unknown-own-flags";
        case RegistrationClass::DuplicateOwn:return "duplicate-own";
        case RegistrationClass::OtherUncertain:return "other-uncertain";
    }
    return "invalid";
}
static_assert(registration_api_class(2)==RegistrationClass::ApiNotFound);
static_assert(registration_api_class(1168)==RegistrationClass::ApiNotFound);
static_assert(registration_api_class(4306)==RegistrationClass::ApiEmptyStatus);
static_assert(registration_api_class(50)==RegistrationClass::ApiUnsupported);
static_assert(registration_api_class(120)==RegistrationClass::ApiUnsupported);
static_assert(registration_api_class(5)==RegistrationClass::ApiDenied);
static_assert(registration_api_class(1314)==RegistrationClass::ApiDenied);
static_assert(registration_api_class(122)==RegistrationClass::ApiBufferChanged);
static_assert(registration_api_class(0)==RegistrationClass::ApiUnexpected);
static_assert(registration_api_class(87)==RegistrationClass::ApiUnexpected);
static_assert(registration_api_class(registration_not_called)==RegistrationClass::ApiUnexpected);
} // namespace opti::warp_fixture
