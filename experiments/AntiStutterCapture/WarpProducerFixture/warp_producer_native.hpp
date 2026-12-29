#pragma once
#include <windows.h>
#include "fixture_contract.hpp"
#include <type_traits>

namespace opti::warp_fixture {
enum class ChildStatus : int { Complete = 0, GateClosed = 77, InvalidSignals = 80, NoUsableWindow = 81,
    NoWarpDevice = 82, PresentRejected = 83, Cancelled = 84, WaitUnconfirmed = 85, ClockInvalid = 86 };
struct ChildSignals { HANDLE ready{}, begin{}, done{}, retire{}, cancel{}; };
ChildStatus run_own_warp_child(const ChildSignals&, ProducerReceipt&);

#if defined(OPTI_FRAME_LAB_RENDER_TEST)
// Only the separate hosted-runner own-render fixture links this entry. It does not
// change native_fixture_approved or the dormant decoder/normal product gates.
// Anonymous fixed-size, same-executable IPC; no file/stream/address in public receipt.
struct CompletedRenderReceipt {
    std::uint32_t version = 0;
    ChildStatus status = ChildStatus::GateClosed;
    ProducerReceipt producer{};
};
static_assert(std::is_trivially_copyable_v<CompletedRenderReceipt>);
ChildStatus run_own_render_child(const ChildSignals&, void* owned_receipt_view);
#endif
} // namespace opti::warp_fixture
