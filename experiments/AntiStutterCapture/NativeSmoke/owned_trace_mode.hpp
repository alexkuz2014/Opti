#pragma once
#include <cstdint>

namespace opti::owned_marker_fixture {
// This is an exact receipt predicate, not a StartTrace configuration or ownership grant.
// SDK-defined REAL_TIME | NO_PER_PROCESSOR_BUFFERING are the original requested mode.
// Windows can choose STOP_ON_HYBRID_SHUTDOWN when neither shutdown policy was requested.
// The only admitted returned-only addition is that observed, non-persisting shutdown bit.
inline constexpr std::uint32_t requested_trace_mode = 0x10000100u;
inline constexpr std::uint32_t returned_shutdown_stop = 0x00400000u;
constexpr bool exact_returned_trace_mode(std::uint32_t mode) noexcept {
    return mode == requested_trace_mode || mode == (requested_trace_mode | returned_shutdown_stop);
}
static_assert(exact_returned_trace_mode(requested_trace_mode));
static_assert(exact_returned_trace_mode(0x10400100u)); // hosted Windows positive StartTrace/query observation
static_assert(!exact_returned_trace_mode(0u));
static_assert(!exact_returned_trace_mode(0x00000100u)); // missing requested buffering mode
static_assert(!exact_returned_trace_mode(0x10000000u)); // missing real-time mode
static_assert(!exact_returned_trace_mode(0x00400100u)); // stop bit is not sufficient
// No other additions, including hybrid persistence, file/private/system/logger flags or
// unknown bits, may pass even if the remaining identity predicates match.
constexpr bool rejects_every_other_added_bit() noexcept {
    for (unsigned bit = 0; bit < 32; ++bit) {
        const auto mask = std::uint32_t{1} << bit;
        if ((mask & (requested_trace_mode | returned_shutdown_stop)) == 0 &&
            (exact_returned_trace_mode(requested_trace_mode | mask) ||
             exact_returned_trace_mode(requested_trace_mode | returned_shutdown_stop | mask))) return false;
    }
    return true;
}
static_assert(rejects_every_other_added_bit());
} // namespace opti::owned_marker_fixture
