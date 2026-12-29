// Source-only asInvoker launcher UI research. Built-in native common controls, not WPF/CLR.
// No setup/controller/payload launch or network integrated. Real native actions remain hard-off.
#include "windows_ports.hpp"
#include <commctrl.h>
#include <cwchar>
#pragma comment(lib,"comctl32.lib")

namespace opti::runtime_bootstrapper {
namespace {
constexpr int affirmative=1001,decline=1002,older=1003;
bool terminal(WorkerState s) noexcept {
    return s==WorkerState::Cancelled || s==WorkerState::Failed || s==WorkerState::HashMatched;
}
struct ProgressDialogContext {
    WorkerProgress& worker;
    bool marquee=true;
    bool complete_normally=false;
};
HRESULT CALLBACK progress_callback(HWND hwnd,UINT notification,WPARAM event,LPARAM,LONG_PTR data) {
    auto& context=*reinterpret_cast<ProgressDialogContext*>(data);
    auto& worker=context.worker;
    if(notification==TDN_CREATED) {
        SendMessageW(hwnd,TDM_SET_MARQUEE_PROGRESS_BAR,TRUE,0);
        SendMessageW(hwnd,TDM_SET_PROGRESS_BAR_MARQUEE,TRUE,30);
        return S_OK;
    }
    if(notification==TDN_BUTTON_CLICKED && (event==IDCANCEL || event==IDCLOSE)) {
        const auto state=worker.state.load(std::memory_order_acquire);
        if(terminal(state)) return S_OK;
        worker.request_cancel();
        SendMessageW(hwnd,TDM_SET_ELEMENT_TEXT,TDE_CONTENT,reinterpret_cast<LPARAM>(L"Останавливаем загрузку… Дождитесь подтверждения."));
        SendMessageW(hwnd,TDM_ENABLE_BUTTON,IDCANCEL,FALSE);
        // Keep dialog/worker context alive until actual termination acknowledgement. No forced thread close.
        return S_FALSE;
    }
    if(notification!=TDN_TIMER) return S_OK;
    const auto state=worker.state.load(std::memory_order_acquire);
    if(terminal(state)) {
        context.complete_normally=state==WorkerState::HashMatched;
        SendMessageW(hwnd,TDM_ENABLE_BUTTON,IDCANCEL,TRUE);
        SendMessageW(hwnd,TDM_CLICK_BUTTON,IDCANCEL,0);
        return S_OK;
    }
    if(state==WorkerState::CancelRequested || worker.cancel.load(std::memory_order_acquire)) return S_OK;
    const auto received=worker.received.load(std::memory_order_acquire);
    const auto total=worker.total.load(std::memory_order_acquire);
    if(received>max_installer_bytes || (total && (!plausible_length(total) || received>total))) {
        worker.request_cancel(); return S_OK; // inconsistent transport progress cannot be displayed as success
    }
    wchar_t text[160]{};
    constexpr double mib=1024.0*1024.0;
    if(total) {
        if(context.marquee) {
            SendMessageW(hwnd,TDM_SET_PROGRESS_BAR_MARQUEE,FALSE,0);
            SendMessageW(hwnd,TDM_SET_MARQUEE_PROGRESS_BAR,FALSE,0);
            SendMessageW(hwnd,TDM_SET_PROGRESS_BAR_RANGE,0,MAKELPARAM(0,100));
            context.marquee=false;
        }
        const unsigned percent=static_cast<unsigned>(100*received/total);
        SendMessageW(hwnd,TDM_SET_PROGRESS_BAR_POS,percent,0);
        swprintf_s(text,L"Получено %.1f из %.1f МБ",received/mib,total/mib);
    } else {
        swprintf_s(text,L"Получено %.1f МБ. Общий размер пока неизвестен.",received/mib);
    }
    SendMessageW(hwnd,TDM_SET_ELEMENT_TEXT,TDE_CONTENT,reinterpret_cast<LPARAM>(text));
    return S_OK;
}
} // namespace

UiAction show_status_dialog(HWND owner,State state) {
    // All copy comes from the fixed typed state. Not connected to a setup controller.
    const auto page=presentation(state);
    TASKDIALOG_BUTTON buttons[3]{};
    UINT count=0;
    if(!page.primary.empty()) buttons[count++]={affirmative,page.primary.data()};
    if(state==State::CompatibleOlderPatch) buttons[count++]={older,L"Открыть без обновления"};
    if(!page.secondary.empty()) buttons[count++]={decline,page.secondary.data()};
    TASKDIALOGCONFIG dialog{};
    dialog.cbSize=sizeof(dialog); dialog.hwndParent=owner;
    dialog.dwFlags=TDF_ALLOW_DIALOG_CANCELLATION|TDF_POSITION_RELATIVE_TO_WINDOW|TDF_SIZE_TO_CONTENT;
    dialog.pszWindowTitle=L"Opti"; dialog.pszMainInstruction=page.title.data(); dialog.pszContent=page.detail.data();
    dialog.cButtons=count; dialog.pButtons=count?buttons:nullptr; dialog.nDefaultButton=count?buttons[0].nButtonID:0;
    if(!count) dialog.dwCommonButtons=TDCBF_CLOSE_BUTTON;
    int selected=0;
    if(FAILED(TaskDialogIndirect(&dialog,&selected,nullptr,nullptr))) return UiAction::Cancel;
    if(selected==affirmative) return page.action;
    if(selected==older && state==State::CompatibleOlderPatch) return UiAction::OpenOlderConfirmed;
    return UiAction::Cancel;
}

bool show_transfer_progress(HWND owner,WorkerProgress& progress) {
    // No worker launch here. An independently owned, joined transport must accompany this dialog in the future.
    if(!native_download_available || !native_activation_available) return false;
    ProgressDialogContext context{progress};
    TASKDIALOGCONFIG dialog{};
    dialog.cbSize=sizeof(dialog); dialog.hwndParent=owner; dialog.pszWindowTitle=L"Opti";
    dialog.pszMainInstruction=L"Скачиваем .NET";
    dialog.pszContent=L"Получаем официальный файл Microsoft…";
    dialog.dwFlags=TDF_ALLOW_DIALOG_CANCELLATION|TDF_CALLBACK_TIMER|TDF_SHOW_PROGRESS_BAR|TDF_SIZE_TO_CONTENT;
    dialog.dwCommonButtons=TDCBF_CANCEL_BUTTON; dialog.pfCallback=progress_callback;
    dialog.lpCallbackData=reinterpret_cast<LONG_PTR>(&context);
    if(FAILED(TaskDialogIndirect(&dialog,nullptr,nullptr,nullptr))) {
        progress.request_cancel(); return false; // owning controller must join
    }
    return context.complete_normally && progress.state.load()==WorkerState::HashMatched;
}

} // namespace opti::runtime_bootstrapper

// Standalone prototype entry, not packaged. Only the honest gate-closed native dialog is reachable.
// No command line, payload path, variant from filename, registry probe, installer or app launch.
int WINAPI wWinMain(HINSTANCE,HINSTANCE,PWSTR,int) {
    INITCOMMONCONTROLSEX init{sizeof(INITCOMMONCONTROLSEX),ICC_STANDARD_CLASSES};
    if(!InitCommonControlsEx(&init)) return 77;
    TaskDialog(nullptr,nullptr,L"Opti",L"Подготовка .NET пока недоступна",
        L"Это отдельный эксперимент. Проверка, скачивание, установка и запуск Opti отключены.",
        TDCBF_CLOSE_BUTTON,TD_INFORMATION_ICON,nullptr);
    return 77;
}
