#pragma once
#include "model.hpp"
#include <array>
#include <atomic>
#include <limits>
#include <string_view>

namespace opti::runtime_bootstrapper {

// Native verification, download and execution remain separately hard-closed, with no build-time bypass.
inline constexpr bool native_hostfxr_available = false;
inline constexpr bool native_download_available = false;
inline constexpr bool native_install_available = false;
inline constexpr bool native_payload_launch_available = false;
inline constexpr std::wstring_view desktop_x64_host = L"builds.dotnet.microsoft.com";
inline constexpr std::wstring_view desktop_x64_path = L"/dotnet/WindowsDesktop/10.0.16/windowsdesktop-runtime-10.0.16-win-x64.exe";
constexpr bool split_pin_matches() noexcept {
    constexpr std::string_view scheme="https://";
    const auto url=desktop_x64_pin.url;
    if(url.substr(0,scheme.size())!=scheme || url.size()!=scheme.size()+desktop_x64_host.size()+desktop_x64_path.size()) return false;
    std::size_t offset=scheme.size();
    for(auto c:desktop_x64_host) if(c!=static_cast<unsigned char>(url[offset++])) return false;
    for(auto c:desktop_x64_path) if(c!=static_cast<unsigned char>(url[offset++])) return false;
    return true;
}
static_assert(split_pin_matches(),"Vendor host/path must be identical to the approved HTTPS URL");
inline constexpr std::wstring_view installer_arguments = L"/install /norestart";
inline constexpr std::size_t max_frameworks = 2;
inline constexpr std::size_t maximum_native_path = 512;

constexpr std::optional<unsigned> decimal_component(std::wstring_view text) noexcept {
    if (text.empty() || text.size() > 5 || (text.size()>1 && text.front()==L'0')) return {};
    unsigned value=0;
    for (const auto c:text) {
        if (c<L'0' || c>L'9') return {};
        value=value*10+static_cast<unsigned>(c-L'0');
    }
    return value;
}
constexpr std::optional<FrameworkVersion> stable_10(std::wstring_view text) noexcept {
    if (text.substr(0,5)!=L"10.0.") return {};
    const auto patch=decimal_component(text.substr(5));
    if (!patch) return {};
    return FrameworkVersion{10,0,*patch,true};
}
enum class Framework { Unknown, Core, Desktop };
constexpr Framework framework_name(std::wstring_view name) noexcept {
    return name==L"Microsoft.NETCore.App" ? Framework::Core :
        name==L"Microsoft.WindowsDesktop.App" ? Framework::Desktop : Framework::Unknown;
}
struct FrameworkReceipt {
    Framework name=Framework::Unknown;
    std::wstring_view requested{}, selected{};
    // Only the native adapter's exact same-root directory lease evidence may set this.
    bool selected_exact_root=false;
};
// Separate pure validation, not a discovery source or a substitute for OS host resolution.
inline RuntimeObservation finish_resolution(Platform platform, bool trusted_root, bool exact_config,
    int api_status, bool callback_once, std::size_t resolved_count, std::size_t unresolved_count,
    const std::array<FrameworkReceipt,max_frameworks>& rows) noexcept {
    RuntimeObservation out{};
    out.platform=platform; out.trusted_architecture_root=trusted_root; out.exact_runtimeconfig=exact_config;
    if (platform!=Platform::SupportedNativeX64 || !trusted_root || !exact_config || !callback_once ||
        api_status!=0 || resolved_count!=max_frameworks || unresolved_count!=0) return out;
    std::optional<FrameworkVersion> core, desktop;
    for (const auto& row:rows) {
        const auto requested=stable_10(row.requested), selected=stable_10(row.selected);
        if (!requested || !selected || selected->patch<requested->patch || !row.selected_exact_root) return out;
        if (row.name==Framework::Core && !core) core=selected;
        else if (row.name==Framework::Desktop && !desktop) desktop=selected;
        else return out;
    }
    if (!core || !desktop) return out;
    out.selected_core=core; out.selected_desktop=desktop;
    out.lookup_complete=true; out.resolution=HostResolution::Compatible;
    return out;
}
constexpr bool plausible_length(std::uint64_t size) noexcept { return size>0 && size<=max_installer_bytes; }
constexpr std::optional<std::uint64_t> content_length(std::wstring_view raw) noexcept {
    // Whitelist decimal Content-Length only, no duplicate/comma/sign/whitespace, no overflow.
    if (raw.empty() || raw.size()>9 || (raw.size()>1 && raw.front()==L'0')) return {};
    std::uint64_t value=0;
    for (auto c:raw) { if (c<L'0' || c>L'9') return {}; value=value*10+static_cast<unsigned>(c-L'0'); }
    return plausible_length(value) ? std::optional<std::uint64_t>{value} : std::nullopt;
}

enum class TransferPhase { Idle, Receiving, CancelRequested, Stopped, Complete, Failed };
class TransferLedger {
public:
    bool begin(std::optional<std::uint64_t> total) noexcept {
        if (phase_!=TransferPhase::Idle || (total && !plausible_length(*total))) return false;
        phase_=TransferPhase::Receiving; total_=total; return true;
    }
    bool receive(std::uint64_t delta) noexcept {
        if (phase_!=TransferPhase::Receiving || delta==0 || delta>max_installer_bytes-received_ ||
            (total_ && delta>*total_-received_)) return false;
        received_+=delta; return true;
    }
    bool complete(bool sha512_exact) noexcept {
        if (phase_!=TransferPhase::Receiving || !plausible_length(received_) ||
            (total_ && *total_!=received_) || !sha512_exact) return false;
        phase_=TransferPhase::Complete; return true;
    }
    bool request_cancel() noexcept {
        if (phase_!=TransferPhase::Idle && phase_!=TransferPhase::Receiving) return false;
        phase_=TransferPhase::CancelRequested; return true;
    }
    void acknowledge_stopped() noexcept {
        if (phase_==TransferPhase::CancelRequested) phase_=TransferPhase::Stopped;
    }
    bool fail() noexcept {
        if (phase_!=TransferPhase::Receiving && phase_!=TransferPhase::Idle) return false;
        phase_=TransferPhase::Failed; return true;
    }
    TransferPhase phase() const noexcept { return phase_; }
    std::uint64_t received() const noexcept { return received_; }
    std::optional<std::uint64_t> total() const noexcept { return total_; }
    std::optional<unsigned> percent() const noexcept {
        if (!total_ || !*total_ || received_>*total_) return {};
        return static_cast<unsigned>(100*received_/(*total_));
    }
private:
    TransferPhase phase_=TransferPhase::Idle;
    std::uint64_t received_=0;
    std::optional<std::uint64_t> total_;
};

// A single owner/worker receipt shared with native common controls; no files, network or worker creation.
// Atomic handoff ensures accepted cancellation wins before a terminal result is published.
enum class WorkerState { Idle, Receiving, CancelRequested, Cancelled, Failed, HashMatched };
enum class WorkerClaim { Started, CancelledBeforeStart, AlreadyClaimed };
struct WorkerProgress {
    std::atomic<bool> cancel{false};
    std::atomic<bool> claimed{false};
    std::atomic<std::uint64_t> received{0}, total{0};
    std::atomic<WorkerState> state{WorkerState::Idle};
    bool request_cancel() noexcept {
        auto expected=state.load(std::memory_order_acquire);
        while(expected==WorkerState::Idle || expected==WorkerState::Receiving) {
            if(state.compare_exchange_weak(expected,WorkerState::CancelRequested,std::memory_order_acq_rel)) {
                cancel.store(true,std::memory_order_release); return true;
            }
        }
        return false;
    }
    WorkerClaim claim_start() noexcept {
        // Exactly one worker may acknowledge a pre-start cancellation. A duplicate cannot
        // acknowledge on behalf of an original worker which is still inside an OS call.
        bool unclaimed=false;
        if(!claimed.compare_exchange_strong(unclaimed,true,std::memory_order_acq_rel)) return WorkerClaim::AlreadyClaimed;
        auto expected=WorkerState::Idle;
        if(state.compare_exchange_strong(expected,WorkerState::Receiving,std::memory_order_acq_rel)) return WorkerClaim::Started;
        if(expected==WorkerState::CancelRequested && acknowledge_cancel()) return WorkerClaim::CancelledBeforeStart;
        return WorkerClaim::AlreadyClaimed;
    }
    bool try_publish(WorkerState terminal) noexcept {
        if(terminal!=WorkerState::HashMatched && terminal!=WorkerState::Failed && terminal!=WorkerState::Cancelled)
            return false;
        auto expected=WorkerState::Receiving;
        return state.compare_exchange_strong(expected,terminal,std::memory_order_acq_rel);
    }
    bool acknowledge_cancel() noexcept {
        auto expected=WorkerState::CancelRequested;
        return state.compare_exchange_strong(expected,WorkerState::Cancelled,std::memory_order_acq_rel);
    }
};

enum class UiAction { None, DownloadReview, DownloadConfirmed, InstallConfirmed, OpenExisting, OpenOlderConfirmed, Cancel };
struct UiPresentation { std::wstring_view title, detail, primary, secondary; UiAction action; };
inline UiPresentation presentation(State state) noexcept {
    using A=UiAction;
    switch (state) {
        case State::RuntimeMissing: return {L"Для запуска нужен .NET",L".NET Desktop Runtime 10.0.16 (x64), официальный файл Microsoft. После скачивания Opti отдельно спросит об установке. Оптимизация ещё не началась.",
            L"Скачать .NET",L"Не сейчас",A::DownloadConfirmed};
        case State::AwaitDownloadConsent: return {L"Скачать .NET от Microsoft?",L"Версия 10.0.16, Windows x64. Opti проверит файл и отдельно спросит перед установкой.",
            L"Скачать",L"Отмена",A::DownloadConfirmed};
        case State::AwaitInstallConsent: return {L"Разрешить установку .NET?",L"Проверен официальный файл Microsoft. Откроется обычное окно установки Windows; перезагрузки без вашего решения не будет.",
            L"Установить .NET",L"Отмена",A::InstallConfirmed};
        case State::Ready: return {L"Всё необходимое есть",L"Отдельная установка .NET не нужна.",L"Открыть Opti",L"Закрыть",A::OpenExisting};
        case State::CompatibleOlderPatch: return {L"Opti совместим с установленным .NET",L"Microsoft предлагает обновление безопасности .NET 10.0.16 (x64). Можно продолжить без обновления.",
            L"Скачать обновление",L"Закрыть",A::DownloadConfirmed};
        case State::ReadyOlderPatchAccepted: return {L"Открыть Opti без обновления",L"Установленный .NET совместим, но отстаёт от поддерживаемого обновления.",
            L"Открыть Opti",L"Закрыть",A::OpenExisting};
        case State::Downloading: return {L"Скачиваем .NET",L"Получаем файл только с официального адреса Microsoft.",{},L"Отмена",A::Cancel};
        case State::Installing: return {L"Идёт установка .NET",L"Дождитесь окончания окна Microsoft. Opti не закрывает установщик и не перезагружает Windows.",{}, {},A::None};
        case State::Offline: return {L"Нет подключения к Microsoft",L"Ничего не установлено. Проверьте подключение и откройте Opti снова.",{},L"Закрыть",A::Cancel};
        case State::VerificationFailed: return {L"Проверка файла не прошла",L"Установка остановлена. Opti не запустит непроверенный файл.",{},L"Закрыть",A::Cancel};
        case State::ElevationDeclined: return {L"Установка не разрешена",L"Opti не будет обходить предупреждение Windows.",{},L"Закрыть",A::Cancel};
        case State::RestartRequired: return {L"Требуется перезагрузка Windows",L"Сохраните работу. После удобной перезагрузки откройте Opti снова.",{},L"Закрыть",A::Cancel};
        case State::Unsupported: return {L"Не подтверждена поддержка Windows",L"Эта подготовка рассчитана на подтверждённую Windows x64.",{},L"Закрыть",A::Cancel};
        case State::RecheckNotReady: return {L"Готовность .NET не подтверждена",L"Opti не считает завершение установщика подтверждением готовности.",{},L"Закрыть",A::Cancel};
        case State::Cancelled: return {L"Подготовка отменена",L"Установка не начата.",{},L"Закрыть",A::Cancel};
        case State::RuntimeUnknown: return {L"Не удалось подтвердить .NET",L"Opti не будет скачивать или запускать файлы при неизвестном состоянии.",{},L"Закрыть",A::Cancel};
        case State::InstallFailed: case State::InstallUncertain: return {L"Установка не подтверждена",L"Проверьте, завершилось ли окно Microsoft. Не повторяйте установку, пока результат неизвестен.",{},L"Закрыть",A::Cancel};
        case State::RecheckPending: case State::Checking: return {L"Проверяем готовность Opti",L"Проверка не изменяет настройки компьютера.",{},L"Отмена",A::Cancel};
        case State::DownloadFailed: return {L"Загрузка не завершилась",L"Установка не начата. Можно открыть Opti снова после устранения причины.",{},L"Закрыть",A::Cancel};
        case State::PayloadRejected: return {L"Не удалось подтвердить файл Opti",L"Не запускаем неподтверждённое приложение.",{},L"Закрыть",A::Cancel};
        default: return {L"Действие недоступно",L"Этот вариант не выполняется автоматически.",{},L"Закрыть",A::Cancel};
    }
}
} // namespace opti::runtime_bootstrapper
