#pragma once

#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Graphics.Capture.h>
#include <winrt/Windows.Graphics.DirectX.Direct3D11.h>
#include <windows.graphics.capture.interop.h>
#include <windows.graphics.directx.direct3d11.interop.h>
#include <dxgi1_4.h>
#include <chrono>
#include <atomic>
#include <memory>
#include "FrameHistory.h"

namespace clipsy {
namespace capture = winrt::Windows::Graphics::Capture;

// Keep the selected frame leased until the next successful acquisition. Returning
// it earlier lets the producer overwrite the source of a repeat or a snapshot.
class BufferedVideo {
    capture::Direct3D11CaptureFramePool pool{ nullptr };
    capture::GraphicsCaptureSession session{ nullptr };
    capture::Direct3D11CaptureFrame current{ nullptr };
    capture::GraphicsCaptureItem item{ nullptr };
    winrt::event_token closedToken{};
    std::shared_ptr<std::atomic_bool> closed = std::make_shared<std::atomic_bool>(false);
    UINT width, height;
    bool cursor, started = false;
    int depth;
    int64_t frequency{}, last{};
    FrameHistory history;

    static int64_t qpc() {
        LARGE_INTEGER t;
        QueryPerformanceCounter(&t);
        return t.QuadPart;
    }

    static unsigned refreshRate(HMONITOR monitor) {
        MONITORINFOEXW info{};
        info.cbSize = sizeof info;
        DEVMODEW mode{};
        mode.dmSize = sizeof mode;
        if (GetMonitorInfoW(monitor, &info) && EnumDisplaySettingsW(info.szDevice, ENUM_CURRENT_SETTINGS, &mode)
            && (mode.dmFields & DM_DISPLAYFREQUENCY)) return mode.dmDisplayFrequency;
        return 0;
    }

    static int poolDepth(ID3D11Device* device, UINT w, UINT h, UINT fps) {
        Microsoft::WRL::ComPtr<IDXGIDevice> dxgi;
        Microsoft::WRL::ComPtr<IDXGIAdapter> adapter;
        Microsoft::WRL::ComPtr<IDXGIAdapter3> budget;
        DXGI_QUERY_VIDEO_MEMORY_INFO info{};
        if (FAILED(device->QueryInterface(IID_PPV_ARGS(&dxgi))) ||
            FAILED(dxgi->GetAdapter(&adapter)) || FAILED(adapter.As(&budget)) ||
            FAILED(budget->QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP_LOCAL, &info)))
            return 4;
        const auto freeBytes = info.Budget > info.CurrentUsage ? info.Budget - info.CurrentUsage : 0;
        return HistoryDepth(fps, uint64_t(w) * h, freeBytes);
    }

public:
    BufferedVideo(ID3D11Device* device, HMONITOR monitor, UINT w, UINT h, bool includeCursor, UINT fps)
        : width(w), height(h), cursor(includeCursor),
          depth(poolDepth(device, w, h, fps)), history(fps, depth) {
        LARGE_INTEGER hz;
        QueryPerformanceFrequency(&hz);
        frequency = hz.QuadPart;
        auto factory = winrt::get_activation_factory<capture::GraphicsCaptureItem, IGraphicsCaptureItemInterop>();
        winrt::check_hresult(factory->CreateForMonitor(monitor, winrt::guid_of<capture::GraphicsCaptureItem>(),
            winrt::put_abi(item)));
        auto size = item.Size();
        if (size.Width != LONG(w) || size.Height != LONG(h)) throw DXGI_ERROR_UNSUPPORTED;
        winrt::com_ptr<IDXGIDevice> dxgi;
        winrt::check_hresult(device->QueryInterface(IID_PPV_ARGS(dxgi.put())));
        winrt::com_ptr<::IInspectable> inspectable;
        winrt::check_hresult(CreateDirect3D11DeviceFromDXGIDevice(dxgi.get(), inspectable.put()));
        auto gpu = inspectable.as<winrt::Windows::Graphics::DirectX::Direct3D11::IDirect3DDevice>();
        pool = capture::Direct3D11CaptureFramePool::CreateFreeThreaded(gpu,
            winrt::Windows::Graphics::DirectX::DirectXPixelFormat::B8G8R8A8UIntNormalized, depth, size);
        session = pool.CreateCaptureSession(item);
        if (auto timing = session.try_as<capture::IGraphicsCaptureSession5>())
            timing.MinUpdateInterval(winrt::Windows::Foundation::TimeSpan{ CaptureInterval(fps, refreshRate(monitor)) });
        if (auto border = session.try_as<capture::IGraphicsCaptureSession3>()) border.IsBorderRequired(false);
        if (auto pointer = session.try_as<capture::IGraphicsCaptureSession2>()) pointer.IsCursorCaptureEnabled(cursor);
        else if (!cursor) throw DXGI_ERROR_UNSUPPORTED;
        closedToken = item.Closed([flag = closed](auto&&, auto&&) { flag->store(true); });
    }

    ~BufferedVideo() {
        item.Closed(closedToken);
        try { if (current) current.Close(); } catch (...) {}
        try { if (session) session.Close(); } catch (...) {}
        try { if (pool) pool.Close(); } catch (...) {}
    }

    bool read(BOOL includeCursor, DWORD timeoutMs, Microsoft::WRL::ComPtr<ID3D11Texture2D>& texture, int64_t& present) {
        if (closed->load()) throw DXGI_ERROR_ACCESS_LOST;
        if (!!includeCursor != cursor) throw DXGI_ERROR_UNSUPPORTED;
        using namespace std::chrono;
        // Media Foundation can spend hundreds of milliseconds opening the
        // sink. Start on demand so the first frame cannot predate that work.
        if (!started) {
            session.StartCapture();
            started = true;
        }
        if (!timeoutMs && current) history.begin(static_cast<int64_t>(qpc() * 1.0e7 / frequency));
        auto until = steady_clock::now() + milliseconds(current ? timeoutMs : 500);
        auto frame = pool.TryGetNextFrame();
        if (!frame) {
            if (current && !timeoutMs) {
                history.late();
                return false;
            }
            do {
                Sleep(1);
                frame = pool.TryGetNextFrame();
            } while (!frame && steady_clock::now() < until);
            if (!frame) {
                if (current) return false;
                throw DXGI_ERROR_WAIT_TIMEOUT;
            }
        }
        const auto now = static_cast<int64_t>(qpc() * 1.0e7 / frequency);
        if (!current) history.begin(now);
        const auto cutoff = history.cutoff(now);
        for (int i = 1; i < depth && frame.SystemRelativeTime().count() <= cutoff; ++i) {
            auto next = pool.TryGetNextFrame();
            if (!next) break;
            frame.Close();
            frame = std::move(next);
        }
        const auto stamp = frame.SystemRelativeTime().count();
        if (current && stamp <= last) { frame.Close(); return false; }
        const auto size = frame.ContentSize();
        if (size.Width != LONG(width) || size.Height != LONG(height)) throw DXGI_ERROR_ACCESS_LOST;
        auto access = frame.Surface().as<Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess>();
        Microsoft::WRL::ComPtr<ID3D11Texture2D> next;
        winrt::check_hresult(access->GetInterface(IID_PPV_ARGS(&next)));
        D3D11_TEXTURE2D_DESC desc{};
        next->GetDesc(&desc);
        if (desc.Width != width || desc.Height != height || desc.Format != DXGI_FORMAT_B8G8R8A8_UNORM ||
            !(desc.BindFlags & D3D11_BIND_SHADER_RESOURCE)) throw DXGI_ERROR_UNSUPPORTED;
        if (current) current.Close();
        current = std::move(frame);
        texture = std::move(next);
        last = stamp;
        history.received();
        present = static_cast<int64_t>(stamp * (double(frequency) / 1.0e7));
        return true;
    }
};
}
