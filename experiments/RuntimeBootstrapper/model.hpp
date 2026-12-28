#pragma once

// Pure, disconnected decision model. It has no Windows, process, network or filesystem API.
// A positive hypothetical state is never permission to execute a real action.
#include <cstdint>
#include <optional>
#include <string_view>

namespace opti::runtime_bootstrapper {

inline constexpr bool native_activation_available = false;
inline constexpr std::uint64_t max_installer_bytes = 256ULL * 1024 * 1024;

struct InstallerPin {
    std::string_view version, url, sha512, publisher;
};
// Reviewed 2026-12-28: official .NET download and release checksum text, not installer bytes.
inline constexpr InstallerPin desktop_x64_pin{
    "10.0.16",
    "https://builds.dotnet.microsoft.com/dotnet/WindowsDesktop/10.0.16/windowsdesktop-runtime-10.0.16-win-x64.exe",
    "1e4789b5cae57483bf4f2f1e8fe7580e0fec466fb440eefd39230765b2eed77f32bcbe661ca3bc68450446ffb082798c3e628a0388f53096a738a464bf13d58d",
    "Microsoft Corporation"
};
constexpr bool same_pin(InstallerPin a, InstallerPin b) noexcept {
    return a.version == b.version && a.url == b.url && a.sha512 == b.sha512 && a.publisher == b.publisher;
}
static_assert(desktop_x64_pin.sha512.size() == 128);

enum class Variant { Unknown, Ordinary, Dev };
constexpr std::string_view payload_name(Variant variant) noexcept {
    switch (variant) {
        case Variant::Ordinary: return "Opti.exe";
        case Variant::Dev: return "Opti.Dev.exe";
        default: return {};
    }
}

enum class Platform { Unknown, Unsupported, SupportedNativeX64 };
enum class HostResolution { Unknown, Missing, Compatible };
struct FrameworkVersion {
    unsigned major, minor, patch;
    bool stable;
};
struct RuntimeObservation {
    Platform platform = Platform::Unknown;
    // These are attestations only from a yet-unimplemented trusted native adapter.
    bool trusted_architecture_root = false;
    bool exact_runtimeconfig = false;
    bool lookup_complete = false;
    HostResolution resolution = HostResolution::Unknown;
    std::optional<FrameworkVersion> selected_core, selected_desktop;
};
enum class Assessment { Unknown, Unsupported, Missing, CompatibleOlderPatch, CurrentPatch };
constexpr bool is_family(const std::optional<FrameworkVersion>& version) noexcept {
    return version && version->stable && version->major == 10 && version->minor == 0;
}
constexpr Assessment assess(const RuntimeObservation& observation) noexcept {
    if (observation.platform == Platform::Unsupported) return Assessment::Unsupported;
    if (observation.platform != Platform::SupportedNativeX64 || !observation.trusted_architecture_root ||
        !observation.exact_runtimeconfig || !observation.lookup_complete) return Assessment::Unknown;
    const bool paired = is_family(observation.selected_core) && is_family(observation.selected_desktop);
    // A genuinely missing runtime may have no hostfxr to invoke. The adapter must have
    // established completeness by trusted architecture-specific lookup, not just PATH.
    if (observation.resolution == HostResolution::Missing)
        return paired ? Assessment::Unknown : Assessment::Missing;
    if (observation.resolution != HostResolution::Compatible || !paired) return Assessment::Unknown;
    return observation.selected_core->patch >= 16 && observation.selected_desktop->patch >= 16
        ? Assessment::CurrentPatch : Assessment::CompatibleOlderPatch;
}

enum class State {
    Checking, Unsupported, RuntimeUnknown, RuntimeMissing, CompatibleOlderPatch, Ready,
    AwaitDownloadConsent, Downloading, Offline, DownloadFailed, VerificationFailed,
    AwaitInstallConsent, Installing, ElevationDeclined, InstallFailed, InstallUncertain,
    RestartRequired, RecheckPending, RecheckNotReady, Cancelled,
    ReadyOlderPatchAccepted, PayloadRejected, WouldLaunch
};
enum class DownloadOutcome { Completed, Offline, Failed, Cancelled };
struct InstallerEvidence {
    // lease_token stands for one fake protected file identity, not a native HANDLE.
    std::uint64_t lease_token = 0, bytes = 0;
    InstallerPin observed{};
    bool https_certificate_valid = false;
    bool no_redirect = false;
    bool authenticode_verified_by_windows = false;
    bool verified_leaf_is_microsoft = false;
    bool protected_same_file_lease = false;
    bool attachment_policy_not_bypassed = false;
};
constexpr bool verified(const InstallerEvidence& evidence) noexcept {
    return evidence.lease_token != 0 && evidence.bytes > 0 && evidence.bytes <= max_installer_bytes &&
        same_pin(evidence.observed, desktop_x64_pin) && evidence.https_certificate_valid && evidence.no_redirect &&
        evidence.authenticode_verified_by_windows && evidence.verified_leaf_is_microsoft &&
        evidence.protected_same_file_lease && evidence.attachment_policy_not_bypassed;
}
struct InstallConsent {
    bool accepted = false;
    bool interactive_microsoft_ui = false;
    bool normal_windows_elevation_only = false;
    bool prevent_automatic_restart = false;
};
enum class InstallOutcome { Exited, ElevationDeclined, FailedToStart, Uncertain, StillRunning };
struct PayloadEvidence {
    Variant variant = Variant::Unknown;
    std::string_view filename;
    bool authenticated_embedded_manifest_matched = false;
    bool exact_payload_sha_matched = false;
    bool exact_source_and_variant_matched = false;
    bool protected_same_file_lease = false;
    bool attachment_policy_not_bypassed = false;
    bool fresh_runtime_resolution = false;
    bool existing_windows_elevation_policy_preserved = false;
};

// Each session represents at most one explicitly chosen attempt. Terminal failures
// do not silently retry. Only a wholly new user-started session could try again.
class Model {
public:
    explicit constexpr Model(Variant from_build_manifest) noexcept : variant_(from_build_manifest) {
        if (payload_name(variant_).empty()) state_ = State::Unsupported;
    }
    Model(const Model&) = delete;
    Model& operator=(const Model&) = delete;
    constexpr State state() const noexcept { return state_; }
    constexpr Variant variant() const noexcept { return variant_; }
    constexpr std::uint64_t received_bytes() const noexcept { return received_; }
    constexpr std::optional<std::uint64_t> total_bytes() const noexcept { return total_; }
    constexpr bool has_verified_installer_lease() const noexcept { return lease_ != 0; }
    constexpr bool can_cancel() const noexcept {
        switch (state_) {
            case State::Checking: case State::RuntimeMissing: case State::CompatibleOlderPatch: case State::Ready:
            case State::AwaitDownloadConsent: case State::Downloading: case State::AwaitInstallConsent:
            case State::ReadyOlderPatchAccepted: case State::RecheckPending: return true;
            default: return false;
        }
    }
    constexpr bool observe_runtime(const RuntimeObservation& observation) noexcept {
        if (state_ != State::Checking && state_ != State::RecheckPending) return false;
        const bool after_install = state_ == State::RecheckPending;
        const auto result = assess(observation);
        if (after_install) {
            state_ = result == Assessment::CurrentPatch ? State::Ready : State::RecheckNotReady;
            return true;
        }
        switch (result) {
            case Assessment::Unsupported: state_ = State::Unsupported; break;
            case Assessment::Missing: state_ = State::RuntimeMissing; break;
            case Assessment::CompatibleOlderPatch: state_ = State::CompatibleOlderPatch; break;
            case Assessment::CurrentPatch: state_ = State::Ready; break;
            default: state_ = State::RuntimeUnknown; break;
        }
        return true;
    }
    constexpr bool accept_older_compatible_runtime(bool acknowledged) noexcept {
        if (state_ != State::CompatibleOlderPatch || !acknowledged) return false;
        state_ = State::ReadyOlderPatchAccepted;
        return true;
    }
    constexpr bool offer_download() noexcept {
        if (state_ != State::RuntimeMissing && state_ != State::CompatibleOlderPatch) return false;
        state_ = State::AwaitDownloadConsent;
        return true;
    }
    constexpr bool confirm_download(bool accepted, InstallerPin shown_to_user) noexcept {
        if (state_ != State::AwaitDownloadConsent) return false;
        if (!accepted) return cancel();
        if (!same_pin(shown_to_user, desktop_x64_pin)) { state_ = State::VerificationFailed; return false; }
        state_ = State::Downloading;
        return true;
    }
    // No percentages are fabricated if Content-Length is absent. Never accept a
    // changing determinate total, regression, or unbounded size from the adapter.
    constexpr bool record_progress(std::uint64_t received, std::optional<std::uint64_t> total) noexcept {
        if (state_ != State::Downloading || received < received_ || received > max_installer_bytes) return false;
        if (total && (*total == 0 || *total > max_installer_bytes || received > *total)) return false;
        if (total_ && (!total || *total != *total_)) return false;
        received_ = received;
        total_ = total;
        return true;
    }
    constexpr bool complete_download(DownloadOutcome result, const InstallerEvidence& evidence = {}) noexcept {
        if (state_ != State::Downloading) return false;
        switch (result) {
            case DownloadOutcome::Offline: state_ = State::Offline; return true;
            case DownloadOutcome::Failed: state_ = State::DownloadFailed; return true;
            case DownloadOutcome::Cancelled: return cancel();
            case DownloadOutcome::Completed: break;
            default: state_ = State::DownloadFailed; return false;
        }
        if (!verified(evidence) || evidence.bytes < received_ || (total_ && evidence.bytes != *total_)) {
            state_ = State::VerificationFailed;
            return false;
        }
        received_ = evidence.bytes;
        total_ = evidence.bytes;
        lease_ = evidence.lease_token;
        state_ = State::AwaitInstallConsent;
        return true;
    }
    // Fresh evidence must refer to the SAME verified lease at the installation boundary.
    // These fake attestations are not a trust implementation and never activate Windows.
    constexpr bool confirm_install(InstallConsent consent, const InstallerEvidence& fresh_evidence) noexcept {
        if (state_ != State::AwaitInstallConsent) return false;
        if (!consent.accepted) return cancel();
        if (!consent.interactive_microsoft_ui || !consent.normal_windows_elevation_only ||
            !consent.prevent_automatic_restart || !verified(fresh_evidence) || fresh_evidence.lease_token != lease_ ||
            fresh_evidence.bytes != received_) {
            clear_installer();
            state_ = State::VerificationFailed;
            return false;
        }
        state_ = State::Installing;
        return true;
    }
    // Never terminate an already-running installer from this model. A failed or
    // uncertain nonzero exit is not success. 3010 is not a request to reboot.
    constexpr bool complete_install(InstallOutcome outcome, std::optional<unsigned> exit_code = {}) noexcept {
        if (state_ != State::Installing) return false;
        if (outcome == InstallOutcome::StillRunning && !exit_code) return true;
        clear_installer();
        if ((outcome == InstallOutcome::Exited) != exit_code.has_value()) {
            state_ = State::InstallUncertain;
            return false;
        }
        switch (outcome) {
            case InstallOutcome::ElevationDeclined: state_ = State::ElevationDeclined; break;
            case InstallOutcome::FailedToStart: state_ = State::InstallFailed; break;
            case InstallOutcome::Uncertain: state_ = State::InstallUncertain; break;
            case InstallOutcome::Exited:
                if (*exit_code == 0) state_ = State::RecheckPending;
                else if (*exit_code == 3010) state_ = State::RestartRequired;
                else if (*exit_code == 1641) state_ = State::InstallUncertain; // unexpected reboot initiated
                else state_ = State::InstallFailed;
                break;
            case InstallOutcome::StillRunning: default: state_ = State::InstallUncertain; return false;
        }
        return true;
    }
    constexpr bool cancel() noexcept {
        if (!can_cancel()) return false;
        clear_installer();
        state_ = State::Cancelled;
        return true;
    }
    // No filenames supplied by an outside launcher determine DEV. This method
    // merely tests a hypothetical launch boundary; no process can be started.
    constexpr bool confirm_launch(bool accepted, const PayloadEvidence& proof) noexcept {
        if (state_ != State::Ready && state_ != State::ReadyOlderPatchAccepted) return false;
        if (!accepted) return cancel();
        if (proof.variant != variant_ || proof.filename != payload_name(variant_) ||
            !proof.authenticated_embedded_manifest_matched || !proof.exact_payload_sha_matched ||
            !proof.exact_source_and_variant_matched || !proof.protected_same_file_lease ||
            !proof.attachment_policy_not_bypassed || !proof.fresh_runtime_resolution ||
            !proof.existing_windows_elevation_policy_preserved) {
            state_ = State::PayloadRejected;
            return false;
        }
        state_ = State::WouldLaunch;
        return true;
    }
private:
    constexpr void clear_installer() noexcept { lease_ = 0; }
    Variant variant_;
    State state_ = State::Checking;
    std::uint64_t received_ = 0, lease_ = 0;
    std::optional<std::uint64_t> total_;
};

} // namespace opti::runtime_bootstrapper
