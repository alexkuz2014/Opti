#include "probe_contract.hpp"
#include <iostream>
#include <stdexcept>
#include <thread>

using namespace opti::runtime_bootstrapper;
namespace {
int checks{};
#define CHECK(expression) do { ++checks; if(!(expression)) throw std::runtime_error(#expression); } while(false)

std::array<FrameworkReceipt,max_frameworks> valid() {
    return {{{Framework::Core,L"10.0.0",L"10.0.16",true},
             {Framework::Desktop,L"10.0.0",L"10.0.17",true}}};
}
RuntimeObservation receipt(std::array<FrameworkReceipt,max_frameworks> rows=valid(), int status=0,
    bool callback=true,std::size_t resolved=2,std::size_t unresolved=0,
    bool root=true,bool config=true,Platform platform=Platform::SupportedNativeX64) {
    return finish_resolution(platform,root,config,status,callback,resolved,unresolved,rows);
}
void unknown(const RuntimeObservation& r) {
    CHECK(!r.lookup_complete);
    CHECK(assess(r)==Assessment::Unknown);
    CHECK(!r.selected_core && !r.selected_desktop);
}
void versions() {
    static_assert(!native_activation_available && !native_hostfxr_available && !native_download_available &&
        !native_install_available && !native_payload_launch_available);
    CHECK(stable_10(L"10.0.0")->patch==0u);
    CHECK(stable_10(L"10.0.16")->patch==16u);
    CHECK(stable_10(L"10.0.99999")->patch==99999u);
    for(auto invalid:{L"",L"10.0",L"10.1.16",L"11.0.16",L"10.0.16-preview",L"10.0.01",L"10.0.-1",
        L"10.0.100000",L"10.0.16four",L"10.0.16.0",L"10.0.16 ",L"10.0.+16"})
        CHECK(!stable_10(invalid));
    CHECK(framework_name(L"Microsoft.NETCore.App")==Framework::Core);
    CHECK(framework_name(L"Microsoft.WindowsDesktop.App")==Framework::Desktop);
    CHECK(framework_name(L"Microsoft.AspNetCore.App")==Framework::Unknown);
    CHECK(framework_name(L"microsoft.netcore.app")==Framework::Unknown);
    CHECK(receipt().lookup_complete);
    CHECK(assess(receipt())==Assessment::CurrentPatch);
    auto rows=valid(); std::swap(rows[0],rows[1]); CHECK(assess(receipt(rows))==Assessment::CurrentPatch);
    rows=valid(); rows[0].requested=L"10.0.16"; CHECK(assess(receipt(rows))==Assessment::CurrentPatch);
    rows=valid(); rows[1].selected=L"10.0.15"; CHECK(assess(receipt(rows))==Assessment::CompatibleOlderPatch);
    rows=valid(); rows[0].requested=L"10.0.18"; unknown(receipt(rows));
    rows=valid(); rows[1].selected=L"11.0.1"; unknown(receipt(rows));
    rows=valid(); rows[1].selected=L"10.0.16-preview.1"; unknown(receipt(rows));
    rows=valid(); rows[1].name=Framework::Core; unknown(receipt(rows));
    rows=valid(); rows[1].name=Framework::Unknown; unknown(receipt(rows));
    rows=valid(); rows[1].selected_exact_root=false; unknown(receipt(rows));
    unknown(receipt(valid(),1)); unknown(receipt(valid(),0,false));
    unknown(receipt(valid(),0,true,1)); unknown(receipt(valid(),0,true,3));
    unknown(receipt(valid(),0,true,2,1)); unknown(receipt(valid(),0,true,2,0,false));
    unknown(receipt(valid(),0,true,2,0,true,false)); unknown(receipt(valid(),0,true,2,0,true,true,Platform::Unknown));
    CHECK(assess(receipt(valid(),0,true,2,0,true,true,Platform::Unsupported))==Assessment::Unsupported);
}
void progress() {
    CHECK(content_length(L"1")==std::uint64_t{1}); CHECK(content_length(L"268435456")==max_installer_bytes);
    for(auto invalid:{L"",L"0",L"-1",L"+1",L"01",L" 10",L"10 ",L"10,10",L"268435457",L"9999999999",L"9.1"})
        CHECK(!content_length(invalid));
    TransferLedger known;
    CHECK(!known.receive(1)); CHECK(!known.begin(0)); CHECK(known.begin(100));
    CHECK(!known.begin(100)); CHECK(known.percent()==0u); CHECK(known.receive(40)); CHECK(known.percent()==40u);
    CHECK(!known.receive(0)); CHECK(!known.receive(61)); CHECK(!known.complete(true));
    CHECK(known.receive(60)); CHECK(known.percent()==100u);
    CHECK(!known.complete(false)); CHECK(known.complete(true)); CHECK(!known.receive(1));
    CHECK(!known.request_cancel()); CHECK(known.phase()==TransferPhase::Complete);
    TransferLedger unknown_length;
    CHECK(unknown_length.begin({})); CHECK(unknown_length.receive(max_installer_bytes));
    CHECK(!unknown_length.percent()); CHECK(!unknown_length.receive(1)); CHECK(unknown_length.complete(true));
    TransferLedger cancelled;
    CHECK(cancelled.begin(100)); CHECK(cancelled.receive(30)); CHECK(cancelled.request_cancel());
    CHECK(cancelled.phase()==TransferPhase::CancelRequested); CHECK(!cancelled.complete(true)); CHECK(!cancelled.receive(5));
    cancelled.acknowledge_stopped(); CHECK(cancelled.phase()==TransferPhase::Stopped);
    CHECK(!cancelled.request_cancel()); CHECK(!cancelled.fail());
    TransferLedger failed;
    CHECK(failed.begin({})); CHECK(!failed.complete(true)); CHECK(failed.fail());
    CHECK(failed.phase()==TransferPhase::Failed); CHECK(!failed.complete(true));
}
void worker_contract() {
    {
        WorkerProgress worker;
        CHECK(worker.request_cancel()); CHECK(worker.claim_start()==WorkerClaim::CancelledBeforeStart); CHECK(!worker.try_publish(WorkerState::HashMatched));
        CHECK(worker.claim_start()==WorkerClaim::AlreadyClaimed); CHECK(worker.state==WorkerState::Cancelled);
    }
    {
        WorkerProgress worker;
        CHECK(worker.claim_start()==WorkerClaim::Started); CHECK(worker.claim_start()==WorkerClaim::AlreadyClaimed); CHECK(!worker.try_publish(WorkerState::Idle));
        CHECK(worker.request_cancel()); CHECK(!worker.try_publish(WorkerState::HashMatched));
        CHECK(worker.claim_start()==WorkerClaim::AlreadyClaimed); CHECK(worker.state==WorkerState::CancelRequested);
        CHECK(!worker.try_publish(WorkerState::Failed)); CHECK(worker.acknowledge_cancel());
        CHECK(worker.state==WorkerState::Cancelled); CHECK(!worker.request_cancel());
    }
    {
        WorkerProgress worker;
        CHECK(worker.claim_start()==WorkerClaim::Started); CHECK(worker.try_publish(WorkerState::HashMatched));
        CHECK(!worker.request_cancel()); CHECK(!worker.try_publish(WorkerState::Failed));
        CHECK(worker.state==WorkerState::HashMatched && !worker.cancel);
    }
    // Actual portable atomics: either the accepted cancellation or terminal receipt wins, never both.
    for(unsigned i=0;i<64;++i) {
        WorkerProgress worker; CHECK(worker.claim_start()==WorkerClaim::Started);
        bool cancelled=false,completed=false;
        std::thread a([&]{cancelled=worker.request_cancel();});
        std::thread b([&]{completed=worker.try_publish(WorkerState::HashMatched);});
        a.join(); b.join();
        CHECK(cancelled!=completed);
        if(cancelled) { CHECK(worker.acknowledge_cancel()); CHECK(worker.state==WorkerState::Cancelled); }
        else { CHECK(!worker.acknowledge_cancel()); CHECK(worker.state==WorkerState::HashMatched); }
    }
}
void ux_contract() {
    CHECK(desktop_x64_pin.version=="10.0.16");
    CHECK(desktop_x64_host==L"builds.dotnet.microsoft.com");
    CHECK(desktop_x64_path==L"/dotnet/WindowsDesktop/10.0.16/windowsdesktop-runtime-10.0.16-win-x64.exe");
    CHECK(installer_arguments==L"/install /norestart");
    CHECK(payload_name(Variant::Ordinary)=="Opti.exe"); CHECK(payload_name(Variant::Dev)=="Opti.Dev.exe");
    CHECK(presentation(State::RuntimeMissing).action==UiAction::DownloadConfirmed);
    CHECK(presentation(State::RuntimeUnknown).action==UiAction::Cancel);
    CHECK(presentation(State::AwaitInstallConsent).action==UiAction::InstallConfirmed);
    CHECK(presentation(State::CompatibleOlderPatch).action==UiAction::DownloadConfirmed);
    CHECK(presentation(State::Downloading).action==UiAction::Cancel);
    CHECK(presentation(State::Installing).action==UiAction::None);
    CHECK(presentation(State::RestartRequired).primary.empty());
    CHECK(presentation(State::Ready).action==UiAction::OpenExisting);
    CHECK(presentation(State::PayloadRejected).action==UiAction::Cancel);
    CHECK(presentation(State::VerificationFailed).action==UiAction::Cancel);
    // Hash-only transfer cannot advance the existing model to installer consent without truthful full evidence.
    Model model{Variant::Ordinary};
    RuntimeObservation absent{Platform::SupportedNativeX64,true,true,true,HostResolution::Missing,{},{}};
    CHECK(model.observe_runtime(absent)); CHECK(model.offer_download()); CHECK(model.confirm_download(true,desktop_x64_pin));
    InstallerEvidence hash_only{};
    hash_only.observed=desktop_x64_pin; hash_only.bytes=10; hash_only.https_certificate_valid=true;hash_only.no_redirect=true;
    CHECK(!model.complete_download(DownloadOutcome::Completed,hash_only));
    CHECK(model.state()==State::VerificationFailed);
}
}
int main() {
    try { versions(); progress(); worker_contract(); ux_contract(); }
    catch(const std::exception& e){std::cerr<<"Failed: "<<e.what()<<'\n'; return 1;}
    std::cout<<"Runtime prerequisite portable tests passed ("<<checks<<" checks; no native operations)\n";
    return 0;
}
