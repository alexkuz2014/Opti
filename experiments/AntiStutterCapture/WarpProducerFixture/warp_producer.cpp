// Dormant native SDK source for a future disposable Windows *own-child* fixture.
// This TU never creates another process, enables ETW, captures any event or touches a game.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <d3d11.h>
#include <dxgi1_2.h>
#include <wrl/client.h>
#include "warp_producer_native.hpp"
#include <cstring>

#pragma comment(lib, "d3d11.lib")
#pragma comment(lib, "dxgi.lib")
#pragma comment(lib, "user32.lib")

namespace opti::warp_fixture {
using Microsoft::WRL::ComPtr;
static_assert(sizeof(void*) == 8, "Own x64 producer only");
static_assert(DXGI_PRESENT_DO_NOT_WAIT == present_flags);
static_assert((present_flags & DXGI_PRESENT_TEST) == 0);


namespace {
constexpr wchar_t window_class[] = L"OptiIsolatedWarpPresentProducer";
constexpr UINT width_px = 160, height_px = 90;
constexpr DWORD phase_wait_ms = 5000;
constexpr DWORD retire_wait_ms = 10000;

enum class WaitResult { Signal, Cancel, Timeout, Broken };

// Own window only; keep it responsive while waiting on fixture-specific signals.
LRESULT CALLBACK WindowProc(HWND hwnd, UINT message, WPARAM wparam, LPARAM lparam) {
    if (message == WM_DESTROY) { PostQuitMessage(0); return 0; }
    return DefWindowProcW(hwnd, message, wparam, lparam);
}
bool pump_messages() {
    MSG message{};
    // Fixed budget: do not drain an unbounded queue or spin under an abusive scheduler.
    for (unsigned i = 0; i < 64; ++i) {
        if (!PeekMessageW(&message, nullptr, 0, 0, PM_REMOVE)) return true;
        if (message.message == WM_QUIT) return false;
        TranslateMessage(&message);
        DispatchMessageW(&message);
    }
    return false;
}
WaitResult wait_own_events(HANDLE signal, HANDLE cancel, DWORD milliseconds) {
    HANDLE handles[2]{};
    DWORD count = 0;
    if (cancel) handles[count++] = cancel;
    if (signal) handles[count++] = signal;
    const ULONGLONG start = GetTickCount64();
    for (;;) {
        const ULONGLONG elapsed = GetTickCount64() - start;
        if (elapsed >= milliseconds) return WaitResult::Timeout;
        const DWORD remaining = milliseconds - static_cast<DWORD>(elapsed);
        const DWORD result = MsgWaitForMultipleObjectsEx(count, handles, remaining, QS_ALLINPUT, MWMO_INPUTAVAILABLE);
        if (result == WAIT_TIMEOUT) return WaitResult::Timeout;
        if (result == WAIT_FAILED) return WaitResult::Broken;
        if (result == WAIT_OBJECT_0 + count) { if (!pump_messages()) return WaitResult::Broken; continue; }
        if (cancel && result == WAIT_OBJECT_0) return WaitResult::Cancel;
        if (signal && result == WAIT_OBJECT_0 + (cancel ? 1u : 0u)) return WaitResult::Signal;
        return WaitResult::Broken;
    }
}

class OwnWindow {
    HINSTANCE instance_ = nullptr;
    ATOM registered_ = 0;
    HWND window_ = nullptr;
public:
    OwnWindow() = default;
    OwnWindow(const OwnWindow&) = delete;
    OwnWindow& operator=(const OwnWindow&) = delete;
    bool create() {
        instance_ = GetModuleHandleW(nullptr);
        if (!instance_) return false;
        WNDCLASSEXW cls{}; cls.cbSize = sizeof(cls); cls.lpfnWndProc = WindowProc;
        cls.hInstance = instance_; cls.lpszClassName = window_class;
        // If a class already exists, refuse; never reuse an unrelated window/class.
        registered_ = RegisterClassExW(&cls);
        if (!registered_) return false;
        constexpr DWORD style = WS_OVERLAPPED | WS_CAPTION | WS_SYSMENU;
        constexpr DWORD extended = WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
        RECT rectangle{0, 0, static_cast<LONG>(width_px), static_cast<LONG>(height_px)};
        if (!AdjustWindowRectEx(&rectangle, style, FALSE, extended)) return false;
        window_ = CreateWindowExW(extended, window_class, L"Opti isolated fixture", style,
            CW_USEDEFAULT, CW_USEDEFAULT, rectangle.right - rectangle.left, rectangle.bottom - rectangle.top,
            nullptr, nullptr, instance_, nullptr);
        if (!window_) return false;
        ShowWindow(window_, SW_SHOWNOACTIVATE); // small, windowed, not topmost or foreground seizure
        UpdateWindow(window_);
        return pump_messages();
    }
    HWND get() const noexcept { return window_; }
    ~OwnWindow() {
        if (window_ && IsWindow(window_)) DestroyWindow(window_);
        if (registered_) UnregisterClassW(window_class, instance_);
    }
};

class WarpResources {
    ComPtr<ID3D11Device> device_;
    ComPtr<ID3D11DeviceContext> context_;
    ComPtr<IDXGISwapChain1> swap_chain_;
    ComPtr<ID3D11RenderTargetView> target_;
public:
    bool create(HWND own_window) {
        const D3D_FEATURE_LEVEL desired = D3D_FEATURE_LEVEL_11_0;
        D3D_FEATURE_LEVEL actual{};
        // Built-in software renderer only. No fallback to a hardware adapter or external DLL.
        if (FAILED(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_WARP, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            &desired, 1, D3D11_SDK_VERSION, device_.GetAddressOf(), &actual, context_.GetAddressOf())) ||
            device_.Get() == nullptr || context_.Get() == nullptr || actual != desired) return false;
        ComPtr<IDXGIDevice> dxgi_device;
        ComPtr<IDXGIAdapter> adapter;
        ComPtr<IDXGIFactory2> factory;
        if (FAILED(device_.As(&dxgi_device)) || FAILED(dxgi_device->GetAdapter(adapter.GetAddressOf())) ||
            FAILED(adapter->GetParent(IID_PPV_ARGS(factory.GetAddressOf())))) return false;
        DXGI_SWAP_CHAIN_DESC1 desc{};
        desc.Width = width_px; desc.Height = height_px;
        desc.Format = DXGI_FORMAT_R8G8B8A8_UNORM; desc.SampleDesc.Count = 1;
        desc.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT; desc.BufferCount = 2;
        desc.Scaling = DXGI_SCALING_STRETCH; desc.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
        desc.AlphaMode = DXGI_ALPHA_MODE_IGNORE;
        if (FAILED(factory->CreateSwapChainForHwnd(device_.Get(), own_window, &desc, nullptr, nullptr, swap_chain_.GetAddressOf())) ||
            swap_chain_.Get() == nullptr || FAILED(factory->MakeWindowAssociation(own_window, DXGI_MWA_NO_ALT_ENTER))) return false;
        ComPtr<ID3D11Texture2D> buffer;
        if (FAILED(swap_chain_->GetBuffer(0, IID_PPV_ARGS(buffer.GetAddressOf()))) ||
            FAILED(device_->CreateRenderTargetView(buffer.Get(), nullptr, target_.GetAddressOf()))) return false;
        return target_.Get() != nullptr;
    }
    void paint(std::size_t index) {
        const float rgba[4]{index % 2 == 0 ? 0.1f : 0.25f, 0.2f, 0.3f, 1.0f};
        auto* target = target_.Get();
        context_->OMSetRenderTargets(1, &target, nullptr); // flip-model success unbinds buffer 0
        context_->ClearRenderTargetView(target, rgba);
    }
    HRESULT present() {
        // One non-test present. Do not retry on WAS_STILL_DRAWING, OCCLUDED, device removal or any non-S_OK status.
        // DO_NOT_WAIT avoids intentional blocking; no promise that an arbitrary driver call is interruptible.
        return swap_chain_->Present(sync_interval, DXGI_PRESENT_DO_NOT_WAIT);
    }
    ~WarpResources() { if (context_.Get() != nullptr) context_->ClearState(); }
};

bool signals_distinct(const ChildSignals& signals) noexcept {
    const HANDLE handles[]{signals.ready, signals.begin, signals.done, signals.retire, signals.cancel};
    for (unsigned i = 0; i < 5; ++i) {
        if (!handles[i] || handles[i] == INVALID_HANDLE_VALUE) return false;
        for (unsigned j = 0; j < i; ++j) if (handles[i] == handles[j]) return false;
    }
    return true;
}

ChildStatus render_own_fixture_child(const ChildSignals& signals, ProducerReceipt& receipt
#if defined(OPTI_FRAME_LAB_RENDER_TEST)
    , void* completed_receipt = nullptr
#endif
) {
    if (!signals_distinct(signals)) return ChildStatus::InvalidSignals;
    if (WaitForSingleObject(signals.cancel, 0) != WAIT_TIMEOUT) return ChildStatus::Cancelled;
    OwnWindow window;
    if (!window.create()) return ChildStatus::NoUsableWindow;
    WarpResources warp;
    if (!warp.create(window.get())) return ChildStatus::NoWarpDevice;
    LARGE_INTEGER freq{};
    if (!QueryPerformanceFrequency(&freq) || freq.QuadPart <= 0 ||
        static_cast<unsigned long long>(freq.QuadPart) > maximum_qpc_frequency) return ChildStatus::ClockInvalid;
    receipt.qpc_frequency = static_cast<std::uint64_t>(freq.QuadPart);
    // One unmeasured warmup, before readiness, to initialize the provider if it registers lazily. Not a frame result.
    warp.paint(0);
    if (warp.present() != S_OK) return ChildStatus::PresentRejected;
    if (!SetEvent(signals.ready)) return ChildStatus::WaitUnconfirmed;

    ChildStatus status = ChildStatus::Complete;
    const auto begin = wait_own_events(signals.begin, signals.cancel, phase_wait_ms);
    if (begin != WaitResult::Signal) status = begin == WaitResult::Cancel ? ChildStatus::Cancelled : ChildStatus::WaitUnconfirmed;
    for (std::size_t i = 0; status == ChildStatus::Complete && i < present_count; ++i) {
        // A short, fixed, intentionally nonuniform *submission* cadence. No busy spin or benchmark.
        const DWORD delay = i % 2 == 0 ? 30u : 70u;
        const auto pause = wait_own_events(nullptr, signals.cancel, delay);
        if (pause != WaitResult::Timeout) { status = pause == WaitResult::Cancel ? ChildStatus::Cancelled : ChildStatus::WaitUnconfirmed; break; }
        warp.paint(i + 1);
        LARGE_INTEGER before{}, after{};
        if (!QueryPerformanceCounter(&before) || before.QuadPart <= 0) { status = ChildStatus::ClockInvalid; break; }
        const HRESULT result = warp.present();
        // Only actual call attempts, before/after QPC and HRESULT are stored. No stream pointer/address is logged.
        auto& attempt = receipt.attempts[receipt.calls++];
        attempt.before_qpc = before.QuadPart; attempt.result = static_cast<std::int32_t>(result);
        if (!QueryPerformanceCounter(&after) || after.QuadPart < before.QuadPart) { status = ChildStatus::ClockInvalid; break; }
        attempt.after_qpc = after.QuadPart;
        if (result != S_OK) status = ChildStatus::PresentRejected;
    }
    // Even on cancelled/failed production phase, keep own window, swapchain and process alive until explicit retire.
    // The future controller must stop/drain its exact owned trace before signalling retire. Timeout cannot count as proof.
#if defined(OPTI_FRAME_LAB_RENDER_TEST)
    if (completed_receipt) {
        const CompletedRenderReceipt result{1, status, receipt};
        std::memcpy(completed_receipt, &result, sizeof(result)); // publish before own done event
    }
#endif
    if (!SetEvent(signals.done)) return ChildStatus::WaitUnconfirmed;
    if (wait_own_events(signals.retire, nullptr, retire_wait_ms) != WaitResult::Signal) return ChildStatus::WaitUnconfirmed;
    return status;
}
} // namespace

// This is the only future producer entry. The source gate precedes every native call, always.
ChildStatus run_own_warp_child(const ChildSignals& signals, ProducerReceipt& receipt) {
    receipt = {};
    if (!native_fixture_approved) return ChildStatus::GateClosed;
    return render_own_fixture_child(signals, receipt);
}

#if defined(OPTI_FRAME_LAB_RENDER_TEST)
ChildStatus run_own_render_child(const ChildSignals& signals, void* owned_receipt_view) {
    // Only the separate, guarded own-render supervisor invokes this test entry.
    // Existing run_own_warp_child and candidate_tdh_decoder remain hard-off.
    if (!owned_receipt_view) return ChildStatus::InvalidSignals;
    ProducerReceipt receipt{};
    return render_own_fixture_child(signals, receipt, owned_receipt_view);
}
#endif
} // namespace opti::warp_fixture

#if !defined(OPTI_FRAME_LAB_RENDER_TEST)
// Ordinary dormant SDK entrypoint is unchanged; no args, handles, override or real work.
int wmain() { return static_cast<int>(opti::warp_fixture::ChildStatus::GateClosed); }
#endif
