#pragma once
#include "WindowsGraphicsCapture.h"
#include "HighresTimer.h"
#include "ClipsyCapture.h"
#include "FrameTiming.h"
#include "FramePacing.h"
#include "OutputManager.h"
#pragma comment(lib, "Clipsy.Capture.lib")

// Захват на устройстве кодировщика. Для каждого монитора можно независимо
// перейти на WGC, сохранив общую область, таймер и открытый файл записи.
class DisplayCapture final {
    struct CloseOutput {
        void operator()(ClipsyOutput* p) const { ClipsyCloseOutput(p); }
    };
    struct Display {
        RECORDING_SOURCE* source;
        RECT bounds;
        std::unique_ptr<WindowsGraphicsCapture> capture;
        CComPtr<ID3D11Texture2D> last;
        std::unique_ptr<ClipsyOutput, CloseOutput> native;
        ClipsyVideoFrame sample{};
        bool buffered = false;
    };
    FrameTiming timing;
    std::vector<Display> displays;
    HighresTimer timer;
    ID3D11Device* device;
    ID3D11DeviceContext* context;
    CComPtr<ID3D11Texture2D> composite;
    CComPtr<ID3D11RenderTargetView> target;
    SIZE size{};
    SIZE outputSize{};
    unsigned ticks = 0, fresh = 0, repeats = 0, longest = 0;
    bool acquiredNewFrame = false;
    unsigned recovered = 0;
    unsigned rendered = 0;
    bool disablePass = false;
    bool disableTarget = false;
    bool retryLate = false;
    unsigned fps;
    bool refreshWgc = false;
    ClipsyOutput* lastOutput = nullptr;
    RECT lastCrop{};
    bool lastCursor = false;

    static constexpr int softRealtime = (1 << 30) | 16;
    using QueryClass = LONG (WINAPI*)(HANDLE, int*);
    QueryClass queryClass = nullptr;
    int gpuClass = -1;

    void SetDevicePriority(bool highRateWindow) {
        CComQIPtr<IDXGIDevice> dxgi(device);
        if (!dxgi) return;
        // A relative boost can still leave capture and MF conversion starved
        // behind a game. Use the lowest yielding soft realtime level.
        int requested = highRateWindow ? softRealtime : 7;
        HRESULT result = dxgi->SetGPUThreadPriority(requested);
        if (FAILED(result) && highRateWindow) {
            LOG_WARN(L"Window GPU soft realtime unavailable 0x%08x, retrying relative +7", result);
            queryClass = nullptr;
            requested = 7;
            result = dxgi->SetGPUThreadPriority(requested);
        }
        LOG_INFO(L"Display GPU thread priority %ls: 0x%08x",
            requested == softRealtime ? L"soft realtime 16" : L"relative +7", result);
    }

    void CheckGpuClass() {
        // A process class change can reset the scheduling of existing queues.
        // Reapply only the recording device's priority before its pool fills.
        if (!queryClass || ticks % 3 != 0) return;
        int current;
        if (queryClass(GetCurrentProcess(), &current) != 0 || current == gpuClass) return;
        LOG_INFO(L"Window GPU class %d -> %d", gpuClass, current);
        gpuClass = current;
        SetDevicePriority(true);
    }

    HRESULT Start(Display& d, bool fallback = false, bool whole = false) {
        d.buffered = false;
        if (d.source->Type == RecordingSourceType::Window) {
            if (IsIconic(d.source->SourceWindow)) return S_OK;
            ClipsyOutput* output = nullptr;
            RETURN_ON_BAD_HR(ClipsyOpenBufferedWindow(device, d.source->SourceWindow,
                d.source->IsCursorCaptureEnabled.value_or(true), fps, &output));
            d.native.reset(output);
            d.buffered = true;
            LOG_INFO(L"Window: Clipsy Capture (buffered WGC)");
            return S_OK;
        }
        if (!fallback && d.source->SourceApi == RecordingSourceApi::ClipsyCapture) {
            ClipsyOutput* output = nullptr;
            if (whole && fps && !d.source->IsBorderRequired.value_or(false)) {
                const auto buffered = ClipsyOpenBufferedOutput(device, d.source->SourcePath.c_str(),
                    RectWidth(d.bounds), RectHeight(d.bounds), d.source->IsCursorCaptureEnabled.value_or(true),
                    fps, &output);
                if (SUCCEEDED(buffered)) {
                    d.native.reset(output);
                    d.buffered = true;
                    LOG_INFO(L"Display %ls: Clipsy Capture (buffered WGC)", d.source->SourcePath.c_str());
                    return S_OK;
                }
                LOG_WARN(L"Display pool open 0x%08x, trying DXGI", buffered);
            }
            auto hr = ClipsyOpenOutput(device, d.source->SourcePath.c_str(), RectWidth(d.bounds),
                RectHeight(d.bounds), &output);
            if (SUCCEEDED(hr)) {
                d.native.reset(output);
                LOG_INFO(L"Display %ls: Clipsy Capture", d.source->SourcePath.c_str());
                return S_OK;
            }
            LOG_WARN(L"Clipsy Capture open 0x%08x, trying WGC", hr);
        }
        auto capture = std::make_unique<WindowsGraphicsCapture>();
        capture->PollLatest(retryLate, FramePacing::SourceAgeLimit(fps));
        RETURN_ON_BAD_HR(capture->Initialize(context, device));
        RETURN_ON_BAD_HR(capture->StartCapture(*d.source));
        d.capture = std::move(capture);
        LOG_INFO(L"Display %ls: Windows Graphics Capture", d.source->SourcePath.c_str());
        return S_OK;
    }

    static std::optional<PTR_INFO> Cursor(const Display& d, RECT crop) {
        if (!d.native || !d.source->IsCursorCaptureEnabled.value_or(true) || !d.sample.visible ||
            !d.sample.bytes) return std::nullopt;
        const auto& s = d.sample;
        POINT p{ s.position.x + d.bounds.left - crop.left, s.position.y + d.bounds.top - crop.top };
        const LONG height = LONG(s.shape.Height) /
            (s.shape.Type == DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MONOCHROME ? 2 : 1);
        if (p.x >= RectWidth(crop) || p.y >= RectHeight(crop) ||
            p.x + LONG(s.shape.Width) <= 0 || p.y + height <= 0) return std::nullopt;
        PTR_INFO ptr{};
        ptr.Visible = true;
        ptr.Position = p;
        ptr.ShapeInfo = s.shape;
        ptr.PtrShapeBuffer = s.pixels;
        ptr.BufferSize = s.bytes;
        ptr.LastTimeStamp.QuadPart = s.mouse;
        return ptr;
    }

    HRESULT PrepareComposite(LONG width, LONG height, bool clear = true) {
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
        if (clear) {
            const float black[] = { 0, 0, 0, 1 };
            context->ClearRenderTargetView(target, black);
        }
        return S_OK;
    }

public:
    DisplayCapture(ID3D11Device* dev, ID3D11DeviceContext* ctx, SIZE output, bool directNvenc, unsigned rate)
        : device(dev), context(ctx), retryLate(directNvenc), fps(rate) {
        if (output.cx > 0 && output.cy > 0 && !(output.cx % 2) && !(output.cy % 2))
            outputSize = output;
    }
    ~DisplayCapture() {
        for (auto& d : displays) {
            ClipsyWindowStats stats{};
            if (d.native && ClipsyGetWindowStats(d.native.get(), &stats)) {
                LOG_INFO(L"Window WGC: %u received, %u evicted, peak %u, max step %.3f ms, worker %u, reader %u",
                    stats.received, stats.evicted, stats.peak, stats.maxStep / 10000.0, stats.worker, stats.reader);
            }
        }
        if (rendered) { LOG_INFO(L"Display single pass: %u ticks", rendered); }
        if (retryLate || recovered) { LOG_INFO(L"Display late frames recovered: %u", recovered); }
        LOG_INFO(L"Display direct: %u ticks, %u with fresh input, longest repeat %u ticks", ticks, fresh, longest);
    }

    HRESULT Initialize(const std::vector<RECORDING_SOURCE*>& sources, RECT& canvas, RECT crop) {
        timing.Initialize(device);
        const bool highRateWindow = !retryLate && fps > 60 && sources.size() == 1 && sources.front() &&
            sources.front()->Type == RecordingSourceType::Window;
        if (highRateWindow) {
            auto gdi = GetModuleHandleW(L"gdi32.dll");
            if (gdi) queryClass = reinterpret_cast<QueryClass>(GetProcAddress(gdi, "D3DKMTGetProcessSchedulingPriorityClass"));
            if (queryClass && queryClass(GetCurrentProcess(), &gpuClass) == 0) {
                LOG_INFO(L"Window GPU class %d", gpuClass);
            }
        }
        SetDevicePriority(highRateWindow);
        std::vector<std::pair<RECORDING_SOURCE*, RECT>> outputs;
        RETURN_ON_BAD_HR(GetOutputRectsForRecordingSources(sources, &outputs));
        if (outputs.size() != sources.size()) return E_FAIL;
        canvas = {};
        for (const auto& output : outputs) {
            displays.push_back({ output.first, output.second, {}, {}, {}, {} });
            UnionRect(&canvas, &canvas, &output.second);
            if (output.first->IsVideoCaptureEnabled.value_or(true)) {
                RETURN_ON_BAD_HR(Start(displays.back(), false, EqualRect(&crop, &output.second)));
            }
        }
        LOG_INFO(L"Direct capture: sampling on the encoder device");
        return S_OK;
    }

    void NoteFrameReady() {
        // A read can be cancelled before processing or serve only a paused preview.
        // Submit reads of the WGC surface before handing the result to the
        // asynchronous sink. A Flush here does not wait for GPU completion.
        if (!retryLate && fps > 60 && displays.size() == 1 &&
            displays.front().source->Type == RecordingSourceType::Window)
            context->Flush();
        ++ticks;
        if (acquiredNewFrame) { ++fresh; repeats = 0; }
        else { ++repeats; longest = max(longest, repeats); }
        timing.Ready(context);
    }
    bool HasBufferedFrame() const {
        for (const auto& d : displays) {
            // A temporarily empty poll does not mean the whole backlog was
            // lost. Recheck the pool on each tick before asking for padding.
            if (d.buffered && d.native) return true;
        }
        return false;
    }
    HRESULT Wait(double delayMs) {
        return delayMs > 0.001 ? timer.WaitFor(static_cast<INT64>(delayMs * 10000)) : S_OK;
    }
    void Resume() { refreshWgc = true; }

    // NVENC может ещё читать последний кадр. Для снимка повторяем тот же
    // проход с чистого фона в собственную текстуру без значка записи.
    HRESULT Snapshot(ID3D11Texture2D* saved, CComPtr<ID3D11Texture2D>& image) {
        if (!lastOutput) {
            image = saved;
            return S_OK;
        }
        ID3D11Texture2D* clean = nullptr;
        RETURN_ON_BAD_HR(ClipsyRenderOutput(lastOutput, &lastCrop, outputSize.cx, outputSize.cy,
            lastCursor, &clean));
        image = clean;
        return S_OK;
    }

    HRESULT Read(double delayMs, OUTPUT_OPTIONS& options, RECT canvas,
        CComPtr<ID3D11Texture2D>& result, CAPTURED_FRAME* frame, OutputManager* encoder) {
        // Старые поверхности WGC могли попасть в очередь ещё во время паузы.
        // На неподвижном экране новая сессия также даёт актуальный начальный кадр.
        if (refreshWgc) {
            for (auto& d : displays) {
                if (!d.capture && !d.buffered) continue;
                d.last.Release();
                d.capture.reset();
                d.native.reset();
                d.sample = {};
                d.buffered = false;
            }
            refreshWgc = false;
        }
        CheckGpuClass();
        timing.Begin();
        const RECT crop = options.GetSourceRectangle().value_or(canvas);
        bool changed = false;
        // Пересобираем весь кадр после смены источника. Каждый выход за один
        // такт может перейти с DXGI на WGC только один раз.
        for (size_t i = 0; i <= displays.size(); ++i) {
            bool retry = false;
            const auto status = ReadOnce(i ? 0 : delayMs, crop, result, frame, encoder, changed, retry);
            if (status == E_ABORT) return status;
            RETURN_ON_BAD_HR(status);
            if (retry) continue;
            acquiredNewFrame = changed;
            return S_OK;
        }
        return E_FAIL;
    }

private:
    HRESULT ReadOnce(double delayMs, RECT crop, CComPtr<ID3D11Texture2D>& result,
        CAPTURED_FRAME* frame, OutputManager* encoder, bool& changed, bool& retry) {
        lastOutput = nullptr;
        result.Release();
        std::optional<PTR_INFO> cursor;
        for (auto& d : displays) {
            const bool window = d.source->Type == RecordingSourceType::Window;
            if (window) {
                if (!IsWindow(d.source->SourceWindow)) return E_ABORT;
                crop = d.bounds;
                if (IsIconic(d.source->SourceWindow)) {
                    // Release queued frames. A restored window must start with its current contents.
                    d.last.Release();
                    d.native.reset();
                    d.sample = {};
                    d.buffered = false;
                    continue;
                }
            }
            RECT visible{};
            if (!IntersectRect(&visible, &crop, &d.bounds)) {
                d.last.Release();
                d.capture.reset();
                d.native.reset();
                d.sample = {};
                continue;
            }
            const bool whole = EqualRect(&crop, &d.bounds);
            if (!whole && d.capture && d.capture->IsScaled()) {
                // Partial crops need native coordinates, even on a static desktop.
                d.last.Release();
                d.capture.reset();
            }
            if (!d.capture && !d.native) {
                RETURN_ON_BAD_HR(Start(d, false, whole));
                if (window && !d.native) continue;
            }
            if (d.native) {
                const bool includeCursor = d.source->IsCursorCaptureEnabled.value_or(true);
                auto hr = ClipsyReadOutput(d.native.get(), includeCursor, &d.sample);
                // A window is a single source. For displays keep the wait
                // inside the current tick, even with several outputs.
                if (SUCCEEDED(hr) && d.sample.texture && !d.sample.changed && whole && ticks && !(window && fps > 60)) {
                    const auto waitMs = FramePacing::LateFrameWait(delayMs, repeats) * (d.buffered ? 3 : 1);
                    if (waitMs) {
                        hr = ClipsyWaitOutput(d.native.get(), includeCursor, waitMs, &d.sample);
                        if (SUCCEEDED(hr) && d.sample.changed) ++recovered;
                    }
                }
                // Never substitute a monitor for an HWND, even on capture failure.
                if (window) {
                    if (hr == E_ABORT) return hr;
                    RETURN_ON_BAD_HR(hr);
                    if (d.sample.texture) {
                        D3D11_TEXTURE2D_DESC desc{};
                        d.sample.texture->GetDesc(&desc);
                        crop = d.bounds = RECT{ 0, 0, LONG(desc.Width), LONG(desc.Height) };
                    }
                }
                if (SUCCEEDED(hr) && (window || !d.sample.visible || d.sample.bytes || !includeCursor)) {
                    d.last = d.sample.texture;
                    if (d.sample.changed) {
                        changed = true;
                        timing.Native(d.sample.present);
                    }
                    auto nextCursor = Cursor(d, crop);
                    if (nextCursor && (!cursor || nextCursor->LastTimeStamp.QuadPart > cursor->LastTimeStamp.QuadPart))
                        cursor = nextCursor;
                    continue;
                }
                const HRESULT reason = device->GetDeviceRemovedReason();
                if (FAILED(reason)) return DXGI_ERROR_DEVICE_REMOVED;
                LOG_WARN(L"Clipsy Capture read 0x%08x, trying WGC", hr);
                d.native.reset();
                d.sample = {};
                d.last.Release();
                RETURN_ON_BAD_HR(Start(d, true));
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
            if (!d.last && hr == DXGI_ERROR_WAIT_TIMEOUT) {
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
                timing.Wgc(d.capture->SourceTime100ns());
            }
        }
        const LONG width = RectWidth(crop), height = RectHeight(crop);
        if (width <= 0 || height <= 0) return E_INVALIDARG;
        bool copied = false;
        for (auto& d : displays) {
            if (!d.last) continue;
            D3D11_TEXTURE2D_DESC desc{};
            d.last->GetDesc(&desc);
            RECT contained{};
            const bool rgba = d.native && desc.Format == DXGI_FORMAT_R8G8B8A8_UNORM;
            const bool simple = !cursor && !rgba && width == outputSize.cx && height == outputSize.cy;
            if (d.native && !disablePass && outputSize.cx && outputSize.cy &&
                (!simple || d.buffered || (encoder && !disableTarget && !EqualRect(&d.bounds, &crop))) &&
                INT64(width) * outputSize.cy == INT64(height) * outputSize.cx &&
                IntersectRect(&contained, &crop, &d.bounds) && EqualRect(&contained, &crop)) {
                RECT local = crop;
                OffsetRect(&local, -d.bounds.left, -d.bounds.top);
                if (encoder && !disableTarget) {
                    if (auto buffer = encoder->VideoTarget(outputSize.cx, outputSize.cy)) {
                        HRESULT hr = S_OK;
                        if (simple) {
                            // Для области без масштабирования и курсора достаточно одной
                            // копии сразу в свободную поверхность, без промежуточного холста.
                            D3D11_BOX box{ UINT(local.left), UINT(local.top), 0, UINT(local.right), UINT(local.bottom), 1 };
                            context->CopySubresourceRegion(buffer, 0, 0, 0, 0, d.last, 0, &box);
                        } else {
                            hr = ClipsyRenderInto(d.native.get(), &local, outputSize.cx, outputSize.cy,
                                cursor.has_value(), buffer);
                        }
                        if (SUCCEEDED(hr)) {
                            ++rendered;
                            lastOutput = d.native.get();
                            lastCrop = local;
                            lastCursor = cursor.has_value();
                            *frame = { buffer, std::nullopt, changed ? 1 : 0 };
                            return S_OK;
                        }
                        disableTarget = true;
                        LOG_WARN(L"Display target unavailable 0x%08x, using private pass", hr);
                    }
                }
                ID3D11Texture2D* ready = nullptr;
                const auto hr = ClipsyRenderOutput(d.native.get(), &local, outputSize.cx, outputSize.cy,
                    cursor.has_value(), &ready);
                if (SUCCEEDED(hr)) {
                    ++rendered;
                    result = ready;
                    *frame = { result.p, std::nullopt, changed ? 1 : 0 };
                    return S_OK;
                }
                disablePass = true;
                LOG_WARN(L"Display single pass unavailable 0x%08x, using compositor", hr);
            }
            // При объединении нескольких мониторов холст имеет один формат BGRA.
            // Приводим только RGBA-источники и оставляем наложение курсора компоновщику.
            ID3D11Texture2D* background = d.last;
            if (rgba) {
                RECT full{ 0, 0, LONG(desc.Width), LONG(desc.Height) };
                const auto convert = ClipsyRenderOutput(d.native.get(), &full, desc.Width, desc.Height, FALSE, &background);
                if (FAILED(convert)) {
                    RETURN_ON_BAD_HR(device->GetDeviceRemovedReason());
                    LOG_WARN(L"Clipsy Capture RGBA 0x%08x, trying WGC", convert);
                    d.last.Release();
                    d.native.reset();
                    d.sample = {};
                    RETURN_ON_BAD_HR(Start(d, true));
                    retry = true;
                    return S_OK;
                }
            }
            // Рекордер рисует курсор поверх переданной текстуры. Храним чистый
            // фон отдельно, чтобы на неподвижном экране не оставалось следов.
            // A WGC lease must not escape into a preview or an async encoder.
            if (!cursor && !d.buffered && EqualRect(&d.bounds, &crop)) {
                result = background;
                *frame = { result.p, std::nullopt, changed ? 1 : 0 };
                return S_OK;
            }
            RECT available = d.bounds, visible{};
            available.right = min(available.right, available.left + static_cast<LONG>(desc.Width));
            available.bottom = min(available.bottom, available.top + static_cast<LONG>(desc.Height));
            if (!IntersectRect(&visible, &crop, &available)) continue;
            if (!copied) {
                RETURN_ON_BAD_HR(PrepareComposite(width, height, !EqualRect(&visible, &crop)));
                copied = true;
            }
            D3D11_BOX box{ static_cast<UINT>(visible.left - d.bounds.left),
                static_cast<UINT>(visible.top - d.bounds.top), 0,
                static_cast<UINT>(visible.right - d.bounds.left),
                static_cast<UINT>(visible.bottom - d.bounds.top), 1 };
            context->CopySubresourceRegion(composite, 0, visible.left - crop.left,
                visible.top - crop.top, 0, background, 0, &box);
        }
        if (!copied) {
            RETURN_ON_BAD_HR(PrepareComposite(width, height));
        }
        result = composite;
        *frame = { result.p, cursor, changed ? 1 : 0 };
        return S_OK;
    }
};
