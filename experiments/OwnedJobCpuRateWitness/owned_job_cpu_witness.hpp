#pragma once
#include <cstdint>
#include <optional>

namespace opti::owned_job_cpu {
// This is an experiment over a disposable owned job; no production provider.
// A portable port can only supply observations, never establish native custody.
struct Rate { std::uint32_t flags, basis_points; };
constexpr Rate original{5,10000}, capped{5,500}; // ENABLE | HARD_CAP, before fixed worker / fixture-only cap
constexpr bool operator==(Rate a, Rate b) { return a.flags==b.flags && a.basis_points==b.basis_points; }
constexpr bool operator!=(Rate a, Rate b) { return !(a==b); }
struct Stamp { std::uint64_t job, worker, worker_birth, protected_role, protected_birth; };
constexpr bool operator==(Stamp a, Stamp b) { return a.job==b.job && a.worker==b.worker && a.worker_birth==b.worker_birth && a.protected_role==b.protected_role && a.protected_birth==b.protected_birth; }
struct Snapshot {
    Stamp identity;
    Rate rate;
    bool worker_alive, protected_alive, fixed_image_same, account_session_same;
    bool exact_worker_in_job, protected_excluded;
    std::uint32_t active_job_members;
};
// Absolute held-worker CPU/progress counters, measured wall interval (100 ns),
// and an independent own protected heartbeat, NOT game/audio/application QoS.
struct Window {
    std::uint64_t elapsed, cpu_before, cpu_after, units_before, units_after;
    std::uint64_t heartbeat_p95, heartbeat_max;
    std::uint32_t heartbeat_samples, deadline_misses;
};
struct Measurement {
    std::uint64_t elapsed, cpu, units, heartbeat_p95, heartbeat_max;
    std::uint32_t heartbeat_samples, deadline_misses;
    std::uint64_t cpu_before, cpu_after, units_before, units_after;
};
struct MeasurementRead { std::optional<Window> window; bool custody_failed; };
class Port {
public:
    virtual ~Port() = default;
    virtual std::optional<Snapshot> Read() = 0;
    virtual bool ChangeRate(Rate exact) = 0;
    virtual MeasurementRead Measure() = 0;
    // Retire only pre-owned fixture; never a second rate setter.
    virtual bool Retire() = 0;
};
enum class Outcome { Refused, ApplyUnconfirmed, OwnershipLost, RestoreUnconfirmed, RestoredNoComparableEvidence,
    RestoredNoClearEffect, RestoredProtectedGuardFailed, RestoredMeasuredRelief, CleanupUnconfirmed, AlreadyUsed };
struct Receipt {
    Outcome outcome{Outcome::Refused};
    std::uint32_t apply_attempts{}, restore_attempts{}, read_attempts{}, retirement_attempts{};
    bool applied_readback{}, original_readback{}, cleanup{};
    std::optional<Measurement> before, during, after;
    // Receipt is a supplied-observation contract, not native or production authority.
    static constexpr bool CanAuthorizeProduction = false, CanClaimGameFps = false,
        CanClaimForeignQuality = false, CanClaimNamespaceDurability = false,
        CanClaimAtomicCas = false, CanClaimMembershipReversible = false, CanClaimNativeProof = false;
};
class Witness final {
    bool used_{};
public:
    Witness() = default;
    Witness(const Witness&) = delete; Witness& operator=(const Witness&) = delete;
    Witness(Witness&&) = delete; Witness& operator=(Witness&&) = delete;
    Receipt RunOnce(Port& port);
};
}
