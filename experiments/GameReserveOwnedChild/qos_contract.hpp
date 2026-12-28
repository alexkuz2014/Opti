#pragma once
#include <cstdint>
#include <optional>
#include <type_traits>

namespace opti::owned_qos {
// This is ONLY a fixed owned-child engineering receipt, not a production action API.
constexpr std::uint32_t execution_speed = 1, timer_resolution = 4, known_power_mask = execution_speed | timer_resolution; // documented public Win32 SDK flags; bit 2 is not accepted
constexpr std::uint32_t current_power_version = 1, memory_normal = 5, memory_below_normal = 4;
struct PowerState {
    std::uint32_t version{}, control{}, state{};
    friend bool operator==(const PowerState& a, const PowerState& b) noexcept {
        return a.version == b.version && a.control == b.control && a.state == b.state;
    }
};
struct MemoryState {
    std::uint32_t priority{};
    friend bool operator==(const MemoryState& a, const MemoryState& b) noexcept { return a.priority == b.priority; }
};
enum class CallStatus : unsigned { not_called, ok, unsupported, denied, failed, identity_lost, cancelled };
struct Call {
    CallStatus status{CallStatus::not_called};
    bool attempted{};
    std::uint32_t error{}; // actual native error if attempted and failed; no arbitrary error strings
    bool confirmed() const noexcept { return status == CallStatus::ok && attempted && error == 0; }
};
template<class State> struct Read {
    Call call{};
    std::optional<State> value{};
    bool confirmed() const noexcept { return call.confirmed() && value.has_value(); }
    bool equals(const State& expected) const noexcept { return confirmed() && *value == expected; }
};
enum class Phase { forward, restore }; // restoration must remain possible after cancellation/deadline
enum class Outcome : unsigned {
    not_run, passed, cancelled, original_unavailable, original_unknown, original_ineligible,
    apply_failed, applied_unconfirmed, restore_unconfirmed, lifetime_unconfirmed,
};
template<class State> struct Proposal {
    std::optional<State> value{};
    Outcome refusal{Outcome::original_unknown};
};
inline Proposal<PowerState> propose(PowerState original) noexcept {
    if (original.version != current_power_version || (original.control & ~known_power_mask) ||
        (original.state & ~original.control)) return {};
    if (original.state & execution_speed) return {{}, Outcome::original_ineligible};
    // Preserve all known original fields, including independently controlled timer-resolution policy.
    return {PowerState{original.version, original.control | execution_speed, original.state | execution_speed}, Outcome::not_run};
}
inline Proposal<MemoryState> propose(MemoryState original) noexcept {
    if (original.priority < 1 || original.priority > memory_normal) return {};
    if (original.priority != memory_normal) return {{}, Outcome::original_ineligible};
    return {MemoryState{memory_below_normal}, Outcome::not_run};
}
template<class State> struct TrialReceipt {
    Outcome outcome{Outcome::not_run};
    Read<State> original{}, applied{}, restored{};
    std::optional<State> proposed{};
    Call apply{}, restore{};
    bool restoration_confirmed() const noexcept {
        return apply.attempted && original.confirmed() && restore.confirmed() && restored.equals(*original.value);
    }
    bool safe_to_inspect_next() const noexcept { return !apply.attempted || restoration_confirmed(); }
    bool passed() const noexcept {
        return outcome == Outcome::passed && original.confirmed() && proposed && apply.confirmed() &&
            applied.equals(*proposed) && restoration_confirmed();
    }
};
// Port must be the fixed same-child adapter (or a synthetic test). All methods are
// noexcept; the native adapter checks the held identity before/after each API and
// checks cancellation immediately before forward operations. There is deliberately
// no process/PID parameter in the trial, no retry and no alternative mutation.
template<class State, class Port> TrialReceipt<State> run_trial(Port& port) noexcept {
    static_assert(noexcept(port.read(Phase::forward)) && noexcept(port.write(State{}, Phase::forward)) &&
        noexcept(port.forward_status()), "native receipt path must not throw across restore guard");
    TrialReceipt<State> r;
    r.original = port.read(Phase::forward);
    if (!r.original.confirmed()) {
        r.outcome = r.original.call.status == CallStatus::cancelled ? Outcome::cancelled : Outcome::original_unavailable;
        return r;
    }
    const auto candidate = propose(*r.original.value);
    if (!candidate.value) { r.outcome = candidate.refusal; return r; }
    r.proposed = candidate.value;
    {
        // If a write was attempted, even a failed/ambiguous return may not prove
        // that nothing changed. Immediately restore our inert child's exact known
        // original in the same scope, then verify it. Never transfer authority to
        // another identity. Restoration ignores the forward cancellation gate.
        struct RestoreFinally {
            Port& port; TrialReceipt<State>& r;
            ~RestoreFinally() noexcept {
                if (!r.apply.attempted) return;
                r.restore = port.write(*r.original.value, Phase::restore);
                r.restored = port.read(Phase::restore);
            }
        } restore_finally{port, r};
        r.apply = port.write(*r.proposed, Phase::forward);
        if (r.apply.attempted) r.applied = port.read(Phase::forward);
    }
    if (r.apply.attempted && !r.restoration_confirmed()) r.outcome = Outcome::restore_unconfirmed;
    else if (r.apply.status == CallStatus::cancelled || r.applied.call.status == CallStatus::cancelled ||
        port.forward_status() == CallStatus::cancelled) r.outcome = Outcome::cancelled;
    else if (!r.apply.confirmed()) r.outcome = Outcome::apply_failed;
    else if (!r.applied.equals(*r.proposed)) r.outcome = Outcome::applied_unconfirmed;
    else if (port.forward_status() != CallStatus::ok) r.outcome = Outcome::lifetime_unconfirmed;
    else r.outcome = Outcome::passed;
    return r;
}
} // namespace opti::owned_qos
