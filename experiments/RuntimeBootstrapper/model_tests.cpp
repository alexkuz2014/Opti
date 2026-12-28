// Offline synthetic model tests only. No Windows, networking, package download,
// filesystem payload extraction, real installer, privileges, or real process execution.
#include "model.hpp"
#include <array>
#include <cstdio>
#include <cstdlib>
#include <type_traits>

namespace b = opti::runtime_bootstrapper;
using b::Assessment;
using b::State;
using b::Variant;

#define CHECK(x) do { if (!(x)) { std::fprintf(stderr, "FAIL line %d: %s\n", __LINE__, #x); std::exit(1); } } while (false)

constexpr b::FrameworkVersion stable(unsigned patch) { return {10, 0, patch, true}; }
constexpr b::RuntimeObservation ready(unsigned core = 16, unsigned desktop = 16) {
    return {b::Platform::SupportedNativeX64, true, true, true, b::HostResolution::Compatible, stable(core), stable(desktop)};
}
constexpr b::RuntimeObservation missing() {
    return {b::Platform::SupportedNativeX64, true, true, true, b::HostResolution::Missing, {}, {}};
}
constexpr b::InstallerEvidence package_receipt() {
    return {47, 4096, b::desktop_x64_pin, true, true, true, true, true, true};
}
constexpr b::InstallConsent consent() { return {true, true, true, true}; }
constexpr b::PayloadEvidence payload(Variant variant) {
    return {variant, b::payload_name(variant), true, true, true, true, true, true, true};
}
void offer(b::Model& model) {
    CHECK(model.observe_runtime(missing()));
    CHECK(model.state() == State::RuntimeMissing);
    CHECK(model.offer_download());
    CHECK(model.state() == State::AwaitDownloadConsent);
}
void download(b::Model& model) {
    offer(model);
    CHECK(model.confirm_download(true, b::desktop_x64_pin));
    CHECK(model.state() == State::Downloading);
}
void verified_download(b::Model& model) {
    download(model);
    CHECK(model.complete_download(b::DownloadOutcome::Completed, package_receipt()));
    CHECK(model.state() == State::AwaitInstallConsent);
    CHECK(model.has_verified_installer_lease());
}
void installing(b::Model& model) {
    verified_download(model);
    CHECK(model.confirm_install(consent(), package_receipt()));
    CHECK(model.state() == State::Installing);
    CHECK(!model.can_cancel());
}

void test_disconnected_defaults() {
    static_assert(!b::native_activation_available);
    static_assert(!std::is_copy_constructible_v<b::Model>);
    b::Model unknown(Variant::Unknown);
    CHECK(unknown.state() == State::Unsupported);
    b::Model model(Variant::Ordinary);
    CHECK(model.state() == State::Checking);
    CHECK(!model.offer_download());
    CHECK(!model.confirm_download(true, b::desktop_x64_pin));
    CHECK(!model.confirm_install(consent(), package_receipt()));
    CHECK(!model.confirm_launch(true, payload(Variant::Ordinary)));
}
void test_runtime_pair_and_patch() {
    CHECK(b::assess(ready()) == Assessment::CurrentPatch);
    CHECK(b::assess(ready(17, 18)) == Assessment::CurrentPatch);
    CHECK(b::assess(ready(0, 15)) == Assessment::CompatibleOlderPatch);
    CHECK(b::assess(ready(16, 15)) == Assessment::CompatibleOlderPatch);
    CHECK(b::assess(ready(15, 16)) == Assessment::CompatibleOlderPatch);
    CHECK(b::assess(missing()) == Assessment::Missing);
    auto half = missing(); half.selected_core = stable(16);
    CHECK(b::assess(half) == Assessment::Missing);
    auto conflict = ready(); conflict.resolution = b::HostResolution::Missing;
    CHECK(b::assess(conflict) == Assessment::Unknown);
    auto missing_desktop = ready(); missing_desktop.selected_desktop = {};
    CHECK(b::assess(missing_desktop) == Assessment::Unknown);
    auto next_major = ready(); next_major.selected_desktop = b::FrameworkVersion{11, 0, 0, true};
    CHECK(b::assess(next_major) == Assessment::Unknown);
    auto preview = ready(); preview.selected_core->stable = false;
    CHECK(b::assess(preview) == Assessment::Unknown);
}
void test_unknown_and_wrong_platform_never_download() {
    for (int i = 0; i < 5; ++i) {
        auto o = missing();
        if (i == 0) o.platform = b::Platform::Unknown;
        else if (i == 1) o.trusted_architecture_root = false;
        else if (i == 2) o.lookup_complete = false;
        else if (i == 3) o.exact_runtimeconfig = false;
        else o.resolution = b::HostResolution::Unknown;
        b::Model model(Variant::Dev);
        CHECK(model.observe_runtime(o)); CHECK(model.state() == State::RuntimeUnknown);
        CHECK(!model.offer_download()); CHECK(!model.confirm_launch(true, payload(Variant::Dev)));
    }
    auto unsupported = ready(); unsupported.platform = b::Platform::Unsupported;
    b::Model model(Variant::Ordinary); CHECK(model.observe_runtime(unsupported));
    CHECK(model.state() == State::Unsupported); CHECK(!model.offer_download());
}
void test_already_ready_and_old_patch_explicit() {
    b::Model normal(Variant::Ordinary); CHECK(normal.observe_runtime(ready()));
    CHECK(normal.state() == State::Ready); CHECK(!normal.offer_download());
    CHECK(normal.confirm_launch(true, payload(Variant::Ordinary))); CHECK(normal.state() == State::WouldLaunch);
    CHECK(!normal.confirm_launch(true, payload(Variant::Ordinary)));
    b::Model older(Variant::Dev); CHECK(older.observe_runtime(ready(16, 15)));
    CHECK(older.state() == State::CompatibleOlderPatch);
    CHECK(!older.confirm_launch(true, payload(Variant::Dev)));
    CHECK(!older.accept_older_compatible_runtime(false));
    CHECK(older.accept_older_compatible_runtime(true)); CHECK(older.state() == State::ReadyOlderPatchAccepted);
    CHECK(older.confirm_launch(true, payload(Variant::Dev))); CHECK(older.state() == State::WouldLaunch);
    b::Model update(Variant::Ordinary); CHECK(update.observe_runtime(ready(12, 12)));
    CHECK(update.offer_download()); CHECK(update.state() == State::AwaitDownloadConsent);
}
void test_consent_exact_and_once() {
    b::Model model(Variant::Ordinary); offer(model);
    CHECK(!model.complete_download(b::DownloadOutcome::Completed, package_receipt()));
    CHECK(!model.confirm_install(consent(), package_receipt()));
    CHECK(model.confirm_download(true, b::desktop_x64_pin));
    CHECK(!model.confirm_download(true, b::desktop_x64_pin));
    CHECK(!model.offer_download());
    b::Model declined(Variant::Ordinary); offer(declined);
    CHECK(declined.confirm_download(false, b::desktop_x64_pin)); CHECK(declined.state() == State::Cancelled);
    CHECK(!declined.confirm_download(true, b::desktop_x64_pin));
    for (int i = 0; i < 4; ++i) {
        b::Model pin_mismatch(Variant::Ordinary); offer(pin_mismatch); auto pin = b::desktop_x64_pin;
        if (i == 0) pin.version = "synthetic-other-version";
        else if (i == 1) pin.url = "synthetic-other-url";
        else if (i == 2) pin.sha512 = "synthetic-wrong-hash";
        else pin.publisher = "synthetic-wrong-publisher";
        CHECK(!pin_mismatch.confirm_download(true, pin)); CHECK(pin_mismatch.state() == State::VerificationFailed);
    }
}
void test_bounded_progress_and_cancel() {
    b::Model model(Variant::Ordinary); download(model);
    CHECK(model.record_progress(128, {})); CHECK(!model.total_bytes());
    CHECK(model.record_progress(256, 4096)); CHECK(model.total_bytes() == 4096);
    CHECK(!model.record_progress(255, 4096)); CHECK(!model.record_progress(4097, 4096));
    CHECK(!model.record_progress(512, 2048)); CHECK(!model.record_progress(512, {}));
    CHECK(!model.record_progress(b::max_installer_bytes + 1, {})); CHECK(model.received_bytes() == 256);
    CHECK(model.cancel()); CHECK(model.state() == State::Cancelled);
    CHECK(!model.complete_download(b::DownloadOutcome::Completed, package_receipt()));
    CHECK(!model.record_progress(4096, 4096)); CHECK(!model.has_verified_installer_lease());
    b::Model indeterminate(Variant::Ordinary); download(indeterminate);
    CHECK(!indeterminate.record_progress(0, 0));
    CHECK(!indeterminate.record_progress(0, b::max_installer_bytes + 1));
    CHECK(indeterminate.record_progress(8, {}));
}
void test_offline_download_failure() {
    for (const auto outcome : {b::DownloadOutcome::Offline, b::DownloadOutcome::Failed, b::DownloadOutcome::Cancelled}) {
        b::Model model(Variant::Dev); download(model); CHECK(model.complete_download(outcome));
        const auto expected = outcome == b::DownloadOutcome::Offline ? State::Offline :
            outcome == b::DownloadOutcome::Failed ? State::DownloadFailed : State::Cancelled;
        CHECK(model.state() == expected); CHECK(!model.has_verified_installer_lease());
        CHECK(!model.offer_download()); CHECK(!model.confirm_install(consent(), package_receipt()));
    }
}
void test_verification_all_receipt_fields() {
    // Need each independent positive fact, not a filename/subject string by itself.
    for (int i = 0; i < 13; ++i) {
        b::Model model(Variant::Ordinary); download(model); auto bad = package_receipt();
        switch (i) {
            case 0: bad.lease_token = 0; break;
            case 1: bad.bytes = 0; break;
            case 2: bad.bytes = b::max_installer_bytes + 1; break;
            case 3: bad.observed.version = "wrong"; break;
            case 4: bad.observed.url = "wrong"; break;
            case 5: bad.observed.sha512 = "wrong"; break;
            case 6: bad.observed.publisher = "wrong"; break;
            case 7: bad.https_certificate_valid = false; break;
            case 8: bad.no_redirect = false; break;
            case 9: bad.authenticode_verified_by_windows = false; break;
            case 10: bad.verified_leaf_is_microsoft = false; break;
            case 11: bad.protected_same_file_lease = false; break;
            case 12: bad.attachment_policy_not_bypassed = false; break;
        }
        CHECK(!model.complete_download(b::DownloadOutcome::Completed, bad));
        CHECK(model.state() == State::VerificationFailed); CHECK(!model.has_verified_installer_lease());
    }
    b::Model incomplete(Variant::Ordinary); download(incomplete);
    CHECK(incomplete.record_progress(64, 8192)); CHECK(!incomplete.complete_download(b::DownloadOutcome::Completed, package_receipt()));
    b::Model regression(Variant::Ordinary); download(regression);
    CHECK(regression.record_progress(8192, {})); CHECK(!regression.complete_download(b::DownloadOutcome::Completed, package_receipt()));
}
void test_separate_interactive_install_and_lease_recheck() {
    b::Model model(Variant::Dev); verified_download(model);
    CHECK(!model.complete_install(b::InstallOutcome::Exited, 0));
    CHECK(!model.confirm_launch(true, payload(Variant::Dev)));
    CHECK(model.confirm_install(consent(), package_receipt())); CHECK(model.state() == State::Installing);
    CHECK(!model.confirm_install(consent(), package_receipt())); CHECK(!model.cancel());
    CHECK(model.complete_install(b::InstallOutcome::StillRunning)); CHECK(model.state() == State::Installing);
    b::Model declined(Variant::Ordinary); verified_download(declined);
    auto no = consent(); no.accepted = false;
    CHECK(declined.confirm_install(no, package_receipt())); CHECK(declined.state() == State::Cancelled); CHECK(!declined.has_verified_installer_lease());
    for (int i = 0; i < 6; ++i) {
        b::Model rejected(Variant::Ordinary); verified_download(rejected); auto evidence = package_receipt(); auto c = consent();
        switch (i) {
            case 0: c.interactive_microsoft_ui = false; break;
            case 1: c.normal_windows_elevation_only = false; break;
            case 2: c.prevent_automatic_restart = false; break;
            case 3: ++evidence.lease_token; break;
            case 4: ++evidence.bytes; break;
            case 5: evidence.authenticode_verified_by_windows = false; break;
        }
        CHECK(!rejected.confirm_install(c, evidence)); CHECK(rejected.state() == State::VerificationFailed);
        CHECK(!rejected.has_verified_installer_lease());
    }
}
void test_installer_exit_requires_fresh_paired_runtime() {
    b::Model model(Variant::Ordinary); installing(model);
    CHECK(model.complete_install(b::InstallOutcome::Exited, 0)); CHECK(model.state() == State::RecheckPending);
    CHECK(!model.has_verified_installer_lease()); CHECK(!model.confirm_launch(true, payload(Variant::Ordinary)));
    CHECK(model.observe_runtime(ready())); CHECK(model.state() == State::Ready);
    CHECK(model.confirm_launch(true, payload(Variant::Ordinary))); CHECK(model.state() == State::WouldLaunch);
    for (auto not_ready : {ready(16, 15), missing(), b::RuntimeObservation{}}) {
        b::Model failed(Variant::Ordinary); installing(failed); CHECK(failed.complete_install(b::InstallOutcome::Exited, 0));
        CHECK(failed.observe_runtime(not_ready)); CHECK(failed.state() == State::RecheckNotReady);
        CHECK(!failed.offer_download()); CHECK(!failed.confirm_launch(true, payload(Variant::Ordinary)));
    }
}
void test_uac_restart_failure_uncertain_never_launch() {
    struct Case { b::InstallOutcome kind; std::optional<unsigned> result; State expected; };
    for (const auto& c : std::array<Case, 8>{{
        {b::InstallOutcome::ElevationDeclined, {}, State::ElevationDeclined},
        {b::InstallOutcome::FailedToStart, {}, State::InstallFailed},
        {b::InstallOutcome::Uncertain, {}, State::InstallUncertain},
        {b::InstallOutcome::Exited, 1603, State::InstallFailed},
        {b::InstallOutcome::Exited, 3010, State::RestartRequired},
        {b::InstallOutcome::Exited, 1641, State::InstallUncertain},
        {b::InstallOutcome::Exited, {}, State::InstallUncertain},
        {b::InstallOutcome::StillRunning, 0, State::InstallUncertain}
    }}) {
        b::Model model(Variant::Dev); installing(model);
        (void)model.complete_install(c.kind, c.result);
        CHECK(model.state() == c.expected); CHECK(!model.has_verified_installer_lease());
        CHECK(!model.observe_runtime(ready())); CHECK(!model.offer_download()); CHECK(!model.confirm_launch(true, payload(Variant::Dev)));
    }
}
void test_exact_variant_payload_and_explicit_open() {
    b::Model dev(Variant::Dev); CHECK(dev.observe_runtime(ready()));
    CHECK(dev.confirm_launch(false, payload(Variant::Dev))); CHECK(dev.state() == State::Cancelled);
    for (int i = 0; i < 9; ++i) {
        b::Model model(Variant::Ordinary); CHECK(model.observe_runtime(ready())); auto proof = payload(Variant::Ordinary);
        switch (i) {
            case 0: proof.variant = Variant::Dev; break;
            case 1: proof.filename = "Opti.Dev.exe"; break;
            case 2: proof.authenticated_embedded_manifest_matched = false; break;
            case 3: proof.exact_payload_sha_matched = false; break;
            case 4: proof.exact_source_and_variant_matched = false; break;
            case 5: proof.protected_same_file_lease = false; break;
            case 6: proof.attachment_policy_not_bypassed = false; break;
            case 7: proof.fresh_runtime_resolution = false; break;
            case 8: proof.existing_windows_elevation_policy_preserved = false; break;
        }
        CHECK(!model.confirm_launch(true, proof)); CHECK(model.state() == State::PayloadRejected);
    }
    b::Model v(Variant::Dev); CHECK(v.observe_runtime(ready()));
    CHECK(v.confirm_launch(true, payload(Variant::Dev))); CHECK(v.state() == State::WouldLaunch);
    CHECK(!b::native_activation_available);
}

int main() {
    const std::array tests{
        test_disconnected_defaults, test_runtime_pair_and_patch, test_unknown_and_wrong_platform_never_download,
        test_already_ready_and_old_patch_explicit, test_consent_exact_and_once, test_bounded_progress_and_cancel,
        test_offline_download_failure, test_verification_all_receipt_fields, test_separate_interactive_install_and_lease_recheck,
        test_installer_exit_requires_fresh_paired_runtime, test_uac_restart_failure_uncertain_never_launch,
        test_exact_variant_payload_and_explicit_open
    };
    for (auto test : tests) test();
    std::printf("PASS: %zu independent synthetic runtime bootstrapper groups; native activation disabled\n", tests.size());
}
