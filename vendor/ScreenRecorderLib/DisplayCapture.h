#pragma once
#include "WindowsGraphicsCapture.h"
#include "HighresTimer.h"

// Fixed-rate display recording only. WGC handles cursor capture. Pull the
// latest surfaces on the encoder device, once per tick, without a second device,
// a keyed mutex or a full virtual desktop copy. Coordinates are canvas-relative.
class DisplayCapture final {
    struct Display {
        RECORDING_SOURCE* source;
        RECT bounds;
        std::unique_ptr<WindowsGraphicsCapture> capture;
        CComPtr<ID3D11Texture2D> last;
    };
    std::vector<Display> displays;
    HighresTimer timer;
    ID3D11Device* device;
    ID3D11DeviceContext* context;
    CComPtr<ID3D11Texture2D> composite;
    CComPtr<ID3D11RenderTargetView> target;
    SIZE size{};
    SIZE outputSize{};
    unsigned ticks = 0, fresh = 0, repeats = 0, longest = 0;
    unsigned recovered = 0;
    bool retryLate = false;

    HRESULT Start(Display& d) {
        auto capture = std::make_unique<WindowsGraphicsCapture>();
        capture->PollLatest(retryLate);
        RETURN_ON_BAD_HR(capture->Initialize(context, device));
        RETURN_ON_BAD_HR(capture->StartCapture(*d.source));
        d.capture = std::move(capture);
        LOG_INFO(L"Display %ls: Windows Graphics Capture", d.source->SourcePath.c_str());
        return S_OK;
    }

    HRESULT PrepareComposite(LONG width, LONG height) {
        if (!target || width != size.cx || height != size.cy) {
            target.Release();
            composite.Release();
            D3D11_TEXTURE2D_DESC desc{};
            desc.Width = width;
            desc.Height = height;
            desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
            desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
            desc.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
            RETURN_ON_BAD_HR(device->CreateTexture2D(&desc, nullptr, &composite));
            RETURN_ON_BAD_HR(device->CreateRenderTargetView(composite, nullptr, &target));
            size = { width, height };
        }
        const float black[] = { 0, 0, 0, 1 };
        context->ClearRenderTargetView(target, black);
        return S_OK;
    }

public:
    DisplayCapture(ID3D11Device* dev, ID3D11DeviceContext* ctx, SIZE output, bool directNvenc)
        : device(dev), context(ctx), retryLate(directNvenc) {
        if (output.cx > 0 && output.cy > 0 && !(output.cx % 2) && !(output.cy % 2))
            outputSize = output;
    }
    ~DisplayCapture() {
        if (retryLate) { LOG_INFO(L"Display late frames recovered: %u", recovered); }
        LOG_INFO(L"Display direct: %u ticks, %u with fresh input, longest repeat %u ticks", ticks, fresh, longest);
    }

    HRESULT Initialize(const std::vector<RECORDING_SOURCE*>& sources, RECT& canvas) {
        CComQIPtr<IDXGIDevice> dxgi(device);
        if (dxgi) {
            const HRESULT priority = dxgi->SetGPUThreadPriority(7);
            LOG_INFO(L"Display GPU thread priority +7: 0x%08x", priority);
        }
        std::vector<std::pair<RECORDING_SOURCE*, RECT>> outputs;
        RETURN_ON_BAD_HR(GetOutputRectsForRecordingSources(sources, &outputs));
        if (outputs.size() != sources.size()) return E_FAIL;
        canvas = {};
        for (const auto& output : outputs) {
            displays.push_back({ output.first, output.second, {}, {} });
            UnionRect(&canvas, &canvas, &output.second);
            if (output.first->IsVideoCaptureEnabled.value_or(true)) {
                RETURN_ON_BAD_HR(Start(displays.back()));
            }
        }
        LOG_INFO(L"Display direct: sampling displays on the encoder device");
        return S_OK;
    }

    HRESULT Read(double delayMs, RECT crop, CComPtr<ID3D11Texture2D>& result, CAPTURED_FRAME* frame) {
        if (delayMs > 0.001) {
            RETURN_ON_BAD_HR(timer.WaitFor(static_cast<INT64>(delayMs * 10000)));
        }
        bool changed = false;
        for (auto& d : displays) {
            RECT visible{};
            if (!IntersectRect(&visible, &crop, &d.bounds)) {
                d.last.Release();
                d.capture.reset();
                continue;
            }
            const bool whole = EqualRect(&crop, &d.bounds);
            if (!whole && d.capture && d.capture->IsScaled()) {
                // Partial crops need native coordinates, even on a static desktop.
                d.last.Release();
                d.capture.reset();
            }
            if (!d.capture) {
                RETURN_ON_BAD_HR(Start(d));
            }
            d.capture->SetDisplayTarget(whole ? outputSize : SIZE{});
            CComPtr<ID3D11Texture2D> next;
            HRESULT hr = d.capture->AcquireNextFrame(0, &next);
            // Only spend time on a late frame when the clock had a positive
            // wait budget. Static desktops stop retrying after two misses.
            if (retryLate && whole && ticks && repeats < 2 && delayMs > 2 && hr == DXGI_ERROR_WAIT_TIMEOUT) {
                const auto until = std::chrono::steady_clock::now() +
                    std::chrono::milliseconds(min(12, static_cast<int>(delayMs) - 1));
                do {
                    RETURN_ON_BAD_HR(timer.WaitFor(10000));
                    hr = d.capture->AcquireNextFrame(0, &next);
                } while (hr == DXGI_ERROR_WAIT_TIMEOUT && std::chrono::steady_clock::now() < until);
                if (hr == S_OK && next) ++recovered;
            }
            if (!ticks && hr == DXGI_ERROR_WAIT_TIMEOUT) {
                const auto start = GetTickCount64();
                while (hr == DXGI_ERROR_WAIT_TIMEOUT && GetTickCount64() - start < 1000) {
                    Sleep(1);
                    hr = d.capture->AcquireNextFrame(0, &next);
                }
                if (hr == DXGI_ERROR_WAIT_TIMEOUT) return E_FAIL;
            }
            if (hr == DXGI_ERROR_WAIT_TIMEOUT) continue;
            RETURN_ON_BAD_HR(hr);
            if (next) {
                d.last = next;
                changed = true;
            }
        }
        ++ticks;
        if (changed) { ++fresh; repeats = 0; }
        else { ++repeats; longest = max(longest, repeats); }
        const LONG width = RectWidth(crop), height = RectHeight(crop);
        if (width <= 0 || height <= 0) return E_INVALIDARG;
        bool copied = false;
        for (const auto& d : displays) {
            if (!d.last) continue;
            D3D11_TEXTURE2D_DESC desc{};
            d.last->GetDesc(&desc);
            if (EqualRect(&d.bounds, &crop) && (d.capture->IsScaled() ||
                (desc.Width == static_cast<UINT>(width) && desc.Height == static_cast<UINT>(height)))) {
                result = d.last;
                *frame = { result.p, std::nullopt, changed ? 1 : 0 };
                return S_OK;
            }
            RECT available = d.bounds, visible{};
            available.right = min(available.right, available.left + static_cast<LONG>(desc.Width));
            available.bottom = min(available.bottom, available.top + static_cast<LONG>(desc.Height));
            if (!IntersectRect(&visible, &crop, &available)) continue;
            if (!copied) {
                RETURN_ON_BAD_HR(PrepareComposite(width, height));
                copied = true;
            }
            D3D11_BOX box{ static_cast<UINT>(visible.left - d.bounds.left),
                static_cast<UINT>(visible.top - d.bounds.top), 0,
                static_cast<UINT>(visible.right - d.bounds.left),
                static_cast<UINT>(visible.bottom - d.bounds.top), 1 };
            context->CopySubresourceRegion(composite, 0, visible.left - crop.left,
                visible.top - crop.top, 0, d.last, 0, &box);
        }
        if (!copied) {
            RETURN_ON_BAD_HR(PrepareComposite(width, height));
        }
        result = composite;
        *frame = { result.p, std::nullopt, changed ? 1 : 0 };
        return S_OK;
    }
};
