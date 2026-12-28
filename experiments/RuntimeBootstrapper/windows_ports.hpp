#pragma once
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include "probe_contract.hpp"
#include <atomic>
#include <vector>

namespace opti::runtime_bootstrapper {
enum class RootObservation { Unknown, Conflicting, DefaultNotFound, RegisteredDefault };
struct LocalProbeReceipt {
    Platform platform=Platform::Unknown;
    RootObservation registration=RootObservation::Unknown;
    bool no_relevant_environment_overrides=false;
};
// No load, network, registry writes, process start, or application identity. Counts/categories only.
LocalProbeReceipt inspect_standard_x64_registration();

enum class TransferOutcome { GateClosed, NoConsent, Offline, Failed, Cancelled, HashMismatch, HashMatchedOnly };
TransferOutcome download_to_memory(const Model& consent, WorkerProgress& progress, std::vector<std::uint8_t>& bytes);
enum class VerificationOutcome { GateClosed, InvalidFile, HashMismatch, Untrusted, CandidateHashAndPublisherOnly };
// Future staging port must independently protect all ancestors and the held file, apply attachment policy,
// and revalidate the exact same lease after consent. This function cannot attest that absent contract.
VerificationOutcome verify_candidate_held_installer(HANDLE held_read_file, const wchar_t* full_local_path);

// UI adapters are not connected to a worker or launcher in this source-only stage.
UiAction show_status_dialog(HWND owner, State state);
// Receives a single already-owned worker snapshot. On cancel, keeps the window open until the worker terminal.
// Owning controller still must join before discarding progress/bytes. No threads created here.
bool show_transfer_progress(HWND owner, WorkerProgress& progress);
}
