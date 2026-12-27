#define NOMINMAX
#define WIN32_LEAN_AND_MEAN
#define CLIPSY_CAPTURE_BUILD
#include "ClipsyCapture.h"
#include "Pixels.h"
#include "TileMap.h"
#include "VideoPass.h"
#include "BufferedVideo.h"
#include <dxgi1_6.h>
#include <wrl/client.h>
#include <algorithm>
#include <atomic>
#include <memory>
#include <vector>

using Microsoft::WRL::ComPtr;

namespace {
int64_t clockTicks() noexcept {
    LARGE_INTEGER ticks;
    QueryPerformanceCounter(&ticks);
    return ticks.QuadPart;
}

void check(HRESULT hr) {
    if (FAILED(hr)) throw hr;
}

HRESULT failure() noexcept {
    try { throw; }
    catch (winrt::hresult_error const& error) { return error.code(); }
    catch (HRESULT hr) { return hr; }
    catch (const std::bad_alloc&) { return E_OUTOFMEMORY; }
    catch (...) { return E_FAIL; }
}

struct PhysicalPixels {
    DPI_AWARENESS_CONTEXT previous = SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    ~PhysicalPixels() { if (previous) SetThreadDpiAwarenessContext(previous); }
};

void validateDisplay(IDXGIOutput* output, const DXGI_OUTPUT_DESC& desc) {
    if (desc.Rotation != DXGI_MODE_ROTATION_IDENTITY) throw DXGI_ERROR_UNSUPPORTED;
    ComPtr<IDXGIOutput6> advanced;
    if (SUCCEEDED(output->QueryInterface(IID_PPV_ARGS(&advanced)))) {
        DXGI_OUTPUT_DESC1 color{};
        check(advanced->GetDesc1(&color));
        // На HDR-мониторе SDR-преобразование драйвера может исказить яркость.
        if (color.ColorSpace != DXGI_COLOR_SPACE_RGB_FULL_G22_NONE_P709) throw DXGI_ERROR_UNSUPPORTED;
    }
}

struct Pointer {
    std::vector<BYTE> pixels;
    DXGI_OUTDUPL_POINTER_SHAPE_INFO shape{};
    DXGI_OUTDUPL_POINTER_POSITION position{};
    int64_t stamp{};
    uint64_t version{};

    void update(IDXGIOutputDuplication* duplication, const DXGI_OUTDUPL_FRAME_INFO& data) {
        if (data.LastMouseUpdateTime.QuadPart) {
            stamp = data.LastMouseUpdateTime.QuadPart;
            position = data.PointerPosition;
        }
        if (!data.PointerShapeBufferSize) return;
        pixels.resize(data.PointerShapeBufferSize);
        UINT bytes = 0;
        check(duplication->GetFramePointerShape(data.PointerShapeBufferSize, pixels.data(), &bytes, &shape));
        if (bytes > pixels.size() || !clipsy::validShape(shape, bytes)) throw DXGI_ERROR_UNSUPPORTED;
        pixels.resize(bytes);
        ++version;
    }
};
}

// Одинаковый источник для снимка и записи. В первом случае копия доступна CPU,
// во втором она остаётся на устройстве кодировщика.
struct ClipsyOutput {
    std::unique_ptr<clipsy::BufferedVideo> buffered;
    ComPtr<IDXGIOutputDuplication> duplication;
    ComPtr<ID3D11DeviceContext> context;
    ComPtr<ID3D11Texture2D> texture;
    ComPtr<ID3D11Texture2D> reference;
    std::unique_ptr<clipsy::TileMap> tiles;
    std::unique_ptr<clipsy::VideoPass> video;
    Pointer pointer;
    RECT bounds{};
    int64_t present{};
    uint64_t imageVersion{};
    DXGI_FORMAT sourceFormat = DXGI_FORMAT_B8G8R8A8_UNORM;
    bool held{};
    static constexpr UINT MaxRegions = 512;
    RECT regions[MaxRegions]{};
    UINT regionCount{};

    ClipsyOutput(ID3D11Device* device, HMONITOR monitor, const RECT& rect, BOOL cursor, UINT fps)
        : buffered(std::make_unique<clipsy::BufferedVideo>(device, monitor,
            rect.right - rect.left, rect.bottom - rect.top, cursor != FALSE, fps)), bounds(rect) {}

    ClipsyOutput(ID3D11Device* device, HWND window, BOOL cursor, UINT fps) {
        using Item = clipsy::capture::GraphicsCaptureItem;
        auto factory = winrt::get_activation_factory<Item, IGraphicsCaptureItemInterop>();
        Item item{ nullptr };
        check(factory->CreateForWindow(window, winrt::guid_of<Item>(), winrt::put_abi(item)));
        auto size = item.Size();
        buffered = std::make_unique<clipsy::BufferedVideo>(device, MonitorFromWindow(window, MONITOR_DEFAULTTONEAREST),
            size.Width, size.Height, cursor != FALSE, fps, std::move(item));
    }

    ClipsyOutput(ID3D11Device* device, IDXGIOutput* output, const RECT& rect, bool readback)
        : bounds(rect) {
        ComPtr<IDXGIOutput5> modern;
        // Полноэкранные SDR-игры могут выводить RGBA. Шейдер читает оба формата,
        // поэтому драйверу не нужно отдельно переставлять каналы перед каждым кадром.
        // Для CPU-снимков сохраняем единственную раскладку BGRA.
        const DXGI_FORMAT formats[]{ DXGI_FORMAT_B8G8R8A8_UNORM, DXGI_FORMAT_R8G8B8A8_UNORM };
        if (SUCCEEDED(output->QueryInterface(IID_PPV_ARGS(&modern)))) {
            HRESULT hr = modern->DuplicateOutput1(device, 0, readback ? 1u : 2u, formats, &duplication);
            if (!readback && (hr == E_INVALIDARG || hr == DXGI_ERROR_UNSUPPORTED))
                hr = modern->DuplicateOutput1(device, 0, 1, formats, duplication.ReleaseAndGetAddressOf());
            check(hr);
        } else {
            ComPtr<IDXGIOutput1> basic;
            check(output->QueryInterface(IID_PPV_ARGS(&basic)));
            check(basic->DuplicateOutput(device, &duplication));
        }

        DXGI_OUTDUPL_DESC mode{};
        duplication->GetDesc(&mode);
        sourceFormat = mode.ModeDesc.Format;
        if (mode.Rotation != DXGI_MODE_ROTATION_IDENTITY ||
            mode.ModeDesc.Width != UINT(rect.right - rect.left) ||
            mode.ModeDesc.Height != UINT(rect.bottom - rect.top) ||
            (sourceFormat != formats[0] && (readback || sourceFormat != formats[1]))) throw DXGI_ERROR_UNSUPPORTED;
        D3D11_TEXTURE2D_DESC desc{};
        desc.Width = mode.ModeDesc.Width;
        desc.Height = mode.ModeDesc.Height;
        desc.Format = sourceFormat;
        desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
        if (readback) {
            desc.Usage = D3D11_USAGE_STAGING;
            desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ | D3D11_CPU_ACCESS_WRITE;
        } else {
            desc.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
        }
        check(device->CreateTexture2D(&desc, nullptr, &texture));
        device->GetImmediateContext(&context);
        if (readback) {
            wchar_t verify[2]{};
            if (GetEnvironmentVariableW(L"CLIPSY_FRAME_VERIFY", verify, 2) == 1 && verify[0] == L'1')
                check(device->CreateTexture2D(&desc, nullptr, &reference));
            auto tracker = std::make_unique<clipsy::TileMap>();
            if (tracker->create(device, desc.Width, desc.Height)) tiles = std::move(tracker);
        }
    }

    ~ClipsyOutput() {
        if (held) duplication->ReleaseFrame();
    }

    bool canHideCursor() const noexcept {
        // Например, при одновременной работе WGC драйвер уже рисует курсор
        // в пикселях рабочего стола. Восстановить фон под ним без потерь нельзя.
        if (pointer.position.Visible) return true;
        PhysicalPixels dpi;
        CURSORINFO state{ sizeof(CURSORINFO) };
        if (!GetCursorInfo(&state)) return false;
        return !(state.flags & CURSOR_SHOWING) || !PtInRect(&bounds, state.ptScreenPos);
    }

    void release() {
        if (!held) return;
        held = false;
        check(duplication->ReleaseFrame());
    }

    // Учитываем обе группы изменений. Копируем конечные пиксели перемещений из
    // текущей поверхности, поэтому перекрытия и порядок перемещений не влияют на результат.
    bool readRegions(UINT width, UINT height) {
        DXGI_OUTDUPL_MOVE_RECT moved[MaxRegions];
        UINT bytes = 0, moveBytes = 0;
        HRESULT hr = duplication->GetFrameMoveRects(sizeof(moved), moved, &moveBytes);
        if (hr == DXGI_ERROR_MORE_DATA) return false;
        check(hr);
        hr = duplication->GetFrameDirtyRects(sizeof(regions), regions, &bytes);
        if (hr == DXGI_ERROR_MORE_DATA) return false;
        check(hr);
        const UINT dirty = bytes / sizeof(RECT), moves = moveBytes / sizeof(moved[0]);
        if (dirty + moves == 0 || dirty + moves > MaxRegions) return false;
        for (UINT i = 0; i < moves; ++i) regions[dirty + i] = moved[i].DestinationRect;
        uint64_t pixels = 0;
        for (UINT i = 0; i < dirty + moves; ++i) {
            const auto& r = regions[i];
            if (r.left < 0 || r.top < 0 || UINT(r.right) > width || UINT(r.bottom) > height ||
                IsRectEmpty(&r)) return false;
            pixels += uint64_t(r.right - r.left) * (r.bottom - r.top);
        }
        if (pixels >= uint64_t(width) * height / (tiles ? 12 : 2)) return false;
        regionCount = dirty + moves;
        return true;
    }

    bool acquire(bool incremental = false, DWORD timeoutMs = 0) {
        regionCount = 0;
        ComPtr<IDXGIResource> surface;
        DXGI_OUTDUPL_FRAME_INFO data{};
        const auto deadline = GetTickCount64() + 250;
        for (;;) {
            release();
            auto now = GetTickCount64();
            if (!present && now >= deadline) throw DXGI_ERROR_WAIT_TIMEOUT;
            HRESULT hr = duplication->AcquireNextFrame(present ? timeoutMs : DWORD(deadline - now), &data, &surface);
            if (hr == DXGI_ERROR_WAIT_TIMEOUT && present) return false;
            check(hr);
            held = true;
            pointer.update(duplication.Get(), data);
            if (data.LastPresentTime.QuadPart) break;
            if (present) return false;
            // Первое событие иногда передаёт только форму указателя. Ждём именно изображение.
            surface.Reset();
        }
        ComPtr<ID3D11Texture2D> input;
        check(surface.As(&input));
        D3D11_TEXTURE2D_DESC desc{};
        input->GetDesc(&desc);
        if (desc.Width != UINT(bounds.right - bounds.left) || desc.Height != UINT(bounds.bottom - bounds.top) ||
            desc.Format != sourceFormat) throw DXGI_ERROR_UNSUPPORTED;
        if (reference) context->CopyResource(reference.Get(), input.Get());
        bool partial = incremental && present && data.TotalMetadataBufferSize && readRegions(desc.Width, desc.Height);
        const bool packed = tiles && tiles->update(context.Get(), input.Get(), texture.Get(),
            incremental && present && !partial, regions, MaxRegions, regionCount);
        if (partial) {
            for (UINT i = 0; i < regionCount; ++i) {
                const auto& r = regions[i];
                D3D11_BOX box{ UINT(r.left), UINT(r.top), 0, UINT(r.right), UINT(r.bottom), 1 };
                context->CopySubresourceRegion(texture.Get(), 0, box.left, box.top, 0, input.Get(), 0, &box);
            }
        } else if (!packed) {
            context->CopyResource(texture.Get(), input.Get());
            regionCount = 1;
            regions[0] = { 0, 0, LONG(desc.Width), LONG(desc.Height) };
        }
        present = data.LastPresentTime.QuadPart;
        return true;
    }
};

namespace {
// Несколько участков одной уже отображённой текстуры можно читать параллельно.
// Сам D3D-контекст остаётся на вызывающем потоке. Если пул занят, этот же
// поток завершит все строки и отменит ещё не запущенные задания.
class Readback {
    struct Copy {
        uint32_t* target;
        const BYTE* source;
        size_t stride;
        size_t pitch;
        UINT columns, rows;
        std::atomic<UINT> next{ 0 };

        void run() noexcept {
            constexpr UINT block = 32;
            for (;;) {
                UINT start = next.fetch_add(block, std::memory_order_relaxed);
                if (start >= rows) return;
                const UINT end = std::min(rows, start + block);
                for (UINT y = start; y < end; ++y)
                    clipsy::copyOpaque(target + y * stride,
                        reinterpret_cast<const uint32_t*>(source + y * pitch), columns);
            }
        }
    };
    Copy* active = nullptr;
    static void CALLBACK run(PTP_CALLBACK_INSTANCE, void* owner, PTP_WORK) noexcept {
        static_cast<Readback*>(owner)->active->run();
    }
    const DWORD processors = GetActiveProcessorCount(ALL_PROCESSOR_GROUPS);
    PTP_WORK work = processors >= 4 ? CreateThreadpoolWork(run, this, nullptr) : nullptr;
public:
    ~Readback() { if (work) CloseThreadpoolWork(work); }
    void rect(uint32_t* target, UINT stride, D3D11_MAPPED_SUBRESOURCE map, RECT area) noexcept {
        Copy copy{ target + size_t(area.top) * stride + area.left,
            static_cast<const BYTE*>(map.pData) + size_t(area.top) * map.RowPitch + 4 * area.left,
            stride, map.RowPitch, UINT(area.right - area.left), UINT(area.bottom - area.top) };
        if (!work || size_t(copy.columns) * copy.rows < 1024 * 1024) {
            copy.run();
            return;
        }
        active = &copy;
        SubmitThreadpoolWork(work);
        if (processors >= 6) SubmitThreadpoolWork(work);
        if (processors >= 8) SubmitThreadpoolWork(work);
        copy.run();
        WaitForThreadpoolWorkCallbacks(work, TRUE);
        active = nullptr;
    }
};

struct Desktop {
    ComPtr<IDXGIFactory1> factory;
    std::vector<ComPtr<ID3D11Device>> devices;
    std::vector<std::unique_ptr<ClipsyOutput>> displays;
    Readback readback;
    RECT previous{};
    bool gaps{};
    uint64_t key{};

    bool matches(const RECT* screens, UINT count) const {
        if (!factory->IsCurrent()) return false;
        if (displays.empty()) return true;
        if (displays.size() != count) return false;
        for (UINT i = 0; i < count; ++i)
            if (!EqualRect(&displays[i]->bounds, &screens[i])) return false;
        return true;
    }

    Desktop() { check(CreateDXGIFactory1(IID_PPV_ARGS(&factory))); }

    void suspend() noexcept {
        key = 0;
        displays.clear();
        // В контексте драйвер может держать ссылки на привязанные ресурсы.
        for (const auto& device : devices) {
            if (!device) continue;
            ComPtr<ID3D11DeviceContext> context;
            device->GetImmediateContext(&context);
            context->ClearState();
            context->Flush();
        }
    }

    void open(const RECT* screens, UINT count) {
        displays.resize(count);
        UINT remaining = count;
        for (UINT i = 0; remaining; ++i) {
            ComPtr<IDXGIAdapter1> adapter;
            check(factory->EnumAdapters1(i, &adapter));
            // Порядок адаптеров стабилен до смены фабрики. Удалённое устройство не переиспользуем.
            if (devices.size() <= i) devices.resize(size_t(i) + 1);
            auto& device = devices[i];
            if (device && FAILED(device->GetDeviceRemovedReason())) device.Reset();
            for (UINT j = 0; remaining; ++j) {
                ComPtr<IDXGIOutput> output;
                HRESULT hr = adapter->EnumOutputs(j, &output);
                if (hr == DXGI_ERROR_NOT_FOUND) break;
                check(hr);
                DXGI_OUTPUT_DESC desc{};
                check(output->GetDesc(&desc));
                if (!desc.AttachedToDesktop) continue;
                for (UINT k = 0; k < count; ++k) {
                    if (displays[k] || !EqualRect(&screens[k], &desc.DesktopCoordinates)) continue;
                    validateDisplay(output.Get(), desc);
                    if (!device) {
                        check(D3D11CreateDevice(adapter.Get(), D3D_DRIVER_TYPE_UNKNOWN, nullptr,
                            D3D11_CREATE_DEVICE_BGRA_SUPPORT, nullptr, 0, D3D11_SDK_VERSION,
                            &device, nullptr, nullptr));
                        ComPtr<IDXGIDevice> dxgi;
                        if (SUCCEEDED(device.As(&dxgi))) dxgi->SetGPUThreadPriority(7);
                    }
                    displays[k] = std::make_unique<ClipsyOutput>(device.Get(), output.Get(), screens[k], true);
                    --remaining;
                    break;
                }
            }
        }
    }

    void read(const RECT& area, uint32_t* dst, bool fillGaps, BOOL cursor, uint64_t prepared, ClipsyFrameInfo& info) {
        const bool incremental = prepared && prepared == key && EqualRect(&previous, &area);
        key = 0;
        previous = area;
        gaps = fillGaps;
        ClipsyOutput* mouse = nullptr;
        info = {};
        info.outputs = static_cast<uint32_t>(displays.size());
        // Ставим все копии в очередь до первой синхронизации с GPU.
        for (const auto& d : displays) {
            if (d->acquire(incremental)) {
                ++info.updated;
                info.latestPresent = std::max(info.latestPresent, d->present);
            }
            // При удержании поверхности до следующего снимка драйвер может не успеть
            // подготовить накопившиеся изменения к неблокирующему чтению.
            d->release();
            if (!cursor && !d->canHideCursor()) throw DXGI_ERROR_UNSUPPORTED;
            if (cursor && d->pointer.position.Visible && (!mouse || d->pointer.stamp > mouse->pointer.stamp))
                mouse = d.get();
        }
        info.acquired = clockTicks();
        copy(dst, incremental, info);
        // Контрольный прогон сравнивает каждую точку с полной копией именно
        // той же поверхности. В штатном режиме дополнительная текстура отсутствует.
        for (const auto& d : displays) {
            if (!d->reference) continue;
            const auto& r = d->bounds;
            D3D11_MAPPED_SUBRESOURCE map{};
            check(d->context->Map(d->reference.Get(), 0, D3D11_MAP_READ, 0, &map));
            bool equal = true;
            for (LONG y = r.top; equal && y < r.bottom; ++y) {
                auto row = static_cast<const BYTE*>(map.pData) + size_t(y - r.top) * map.RowPitch;
                auto expected = reinterpret_cast<const uint32_t*>(row);
                auto actual = dst + size_t(y - area.top) * (area.right - area.left) + (r.left - area.left);
                for (LONG x = 0; x < r.right - r.left; ++x)
                    if (actual[x] != (expected[x] | 0xff000000u)) { equal = false; break; }
            }
            d->context->Unmap(d->reference.Get(), 0);
            if (!equal) throw HRESULT_FROM_WIN32(ERROR_INVALID_DATA);
            ++info.verified;
        }
        if (mouse) {
            const auto& p = mouse->pointer;
            if (p.pixels.empty()) throw DXGI_ERROR_UNSUPPORTED;
            clipsy::drawCursor(dst, area.right - area.left, area.bottom - area.top,
                (mouse->bounds.left - area.left) + p.position.Position.x,
                (mouse->bounds.top - area.top) + p.position.Position.y, p.shape, p.pixels.data());
        }
    }

    void copy(uint32_t* dst, bool incremental, ClipsyFrameInfo& info) {
        const int width = previous.right - previous.left;
        if (gaps && !incremental)
            std::fill_n(dst, size_t(width) * (previous.bottom - previous.top), 0xff000000u);

        for (const auto& d : displays) {
            if (incremental && !d->regionCount) continue;
            const auto& r = d->bounds;
            auto target = dst + size_t(r.top - previous.top) * width + (r.left - previous.left);
            D3D11_MAPPED_SUBRESOURCE map{};
            check(d->context->Map(d->texture.Get(), 0, D3D11_MAP_READ, 0, &map));
            if (!info.mapped) info.mapped = clockTicks();
            const RECT full{ 0, 0, r.right - r.left, r.bottom - r.top };
            for (UINT i = 0; i < (incremental ? d->regionCount : 1); ++i) {
                const auto& rect = incremental ? d->regions[i] : full;
                const UINT columns = rect.right - rect.left;
                info.copied += columns * (rect.bottom - rect.top);
                readback.rect(target, width, map, rect);
            }
            d->context->Unmap(d->texture.Get(), 0);
        }
        if (!info.mapped) info.mapped = info.acquired;
    }
};

// На один выход DXGI допускает только одну сессию дублирования в процессе.
// При старте видео освобождаем сессию снимков. Во время записи снимки идут через WGC.
SRWLOCK desktopLock = SRWLOCK_INIT;
struct Guard {
    Guard() { AcquireSRWLockExclusive(&desktopLock); }
    ~Guard() { ReleaseSRWLockExclusive(&desktopLock); }
};
Desktop* desktop = nullptr;
unsigned recording = 0;

void clearDesktop() noexcept {
    delete desktop;
    desktop = nullptr;
}
}

HRESULT WINAPI ClipsyGrab(const RECT* area, const RECT* screens, UINT count, BOOL cursor,
    BYTE* bgra, UINT capacity, uint64_t prepared, ClipsyFrameInfo* info) noexcept {
    if (!area || !screens || !count || count > 64 || !bgra || !info ||
        (reinterpret_cast<uintptr_t>(bgra) & 3)) return E_INVALIDARG;
    const int64_t width = int64_t(area->right) - area->left, height = int64_t(area->bottom) - area->top;
    if (width <= 0 || height <= 0 || width > INT_MAX || height > INT_MAX ||
        width * height > capacity / 4) return E_INVALIDARG;
    int64_t covered = 0;
    for (UINT i = 0; i < count; ++i) {
        const auto& r = screens[i];
        if (r.left < area->left || r.top < area->top || r.right > area->right ||
            r.bottom > area->bottom || IsRectEmpty(&r)) return E_INVALIDARG;
        RECT overlap;
        for (UINT j = 0; j < i; ++j)
            if (IntersectRect(&overlap, &screens[j], &r)) return DXGI_ERROR_UNSUPPORTED;
        covered += int64_t(r.right - r.left) * (r.bottom - r.top);
    }
    Guard lock;
    if (recording) return DXGI_ERROR_NOT_CURRENTLY_AVAILABLE;
    PhysicalPixels dpi;
    try {
        if (desktop && !desktop->matches(screens, count)) clearDesktop();
        if (!desktop) desktop = new Desktop;
        if (desktop->displays.empty()) desktop->open(screens, count);
        desktop->read(*area, reinterpret_cast<uint32_t*>(bgra), covered != width * height, cursor, prepared, *info);
        return S_OK;
    } catch (...) {
        clearDesktop();
        return failure();
    }
}

HRESULT WINAPI ClipsyPrepare(BYTE* bgra, UINT capacity, uint64_t* key) noexcept {
    if (!bgra || !key || (reinterpret_cast<uintptr_t>(bgra) & 3)) return E_INVALIDARG;
    Guard lock;
    if (!desktop || desktop->displays.empty()) return DXGI_ERROR_NOT_CURRENTLY_AVAILABLE;
    const auto& r = desktop->previous;
    if (int64_t(r.right - r.left) * (r.bottom - r.top) > capacity / 4) return E_INVALIDARG;
    try {
        ClipsyFrameInfo ignored{};
        desktop->copy(reinterpret_cast<uint32_t*>(bgra), false, ignored);
        static uint64_t version = 0;
        *key = desktop->key = ++version;
        return S_OK;
    } catch (...) { return failure(); }
}

void WINAPI ClipsyReleaseDesktop(BOOL keepDevices) noexcept {
    Guard lock;
    if (keepDevices && desktop) desktop->suspend();
    else clearDesktop();
}

HRESULT WINAPI ClipsyOpenOutput(ID3D11Device* device, const wchar_t* name,
    UINT width, UINT height, ClipsyOutput** output) noexcept {
    return ClipsyOpenBufferedOutput(device, name, width, height, FALSE, 0, output);
}

HRESULT WINAPI ClipsyOpenBufferedOutput(ID3D11Device* device, const wchar_t* name,
    UINT width, UINT height, BOOL cursor, UINT fps, ClipsyOutput** output) noexcept {
    if (!device || !name || !output || !width || !height) return E_INVALIDARG;
    *output = nullptr;
    Guard lock;
    // Поток Media Foundation может не наследовать DPI-контекст приложения.
    // На таком потоке DuplicateOutput1 иногда возвращает DXGI_ERROR_UNSUPPORTED.
    PhysicalPixels dpi;
    clearDesktop();
    try {
        ComPtr<IDXGIDevice> dxgi;
        check(device->QueryInterface(IID_PPV_ARGS(&dxgi)));
        ComPtr<IDXGIAdapter> adapter;
        check(dxgi->GetAdapter(&adapter));
        // При выводе через другую видеокарту оставляем WGC, чтобы не гонять кадр через CPU.
        for (UINT i = 0; ; ++i) {
            ComPtr<IDXGIOutput> monitor;
            check(adapter->EnumOutputs(i, &monitor));
            DXGI_OUTPUT_DESC desc{};
            check(monitor->GetDesc(&desc));
            if (!desc.AttachedToDesktop || _wcsicmp(desc.DeviceName, name)) continue;
            validateDisplay(monitor.Get(), desc);
            const auto& r = desc.DesktopCoordinates;
            if (UINT(r.right - r.left) != width || UINT(r.bottom - r.top) != height)
                return DXGI_ERROR_UNSUPPORTED;
            *output = fps ? new ClipsyOutput(device, desc.Monitor, r, cursor, fps)
                          : new ClipsyOutput(device, monitor.Get(), r, false);
            ++recording;
            return S_OK;
        }
    } catch (...) { return failure(); }
}

HRESULT WINAPI ClipsyOpenBufferedWindow(ID3D11Device* device, HWND window,
    BOOL cursor, UINT fps, ClipsyOutput** output) noexcept {
    if (!device || !window || !fps || !output) return E_INVALIDARG;
    *output = nullptr;
    Guard lock;
    PhysicalPixels dpi;
    clearDesktop();
    try {
        *output = new ClipsyOutput(device, window, cursor, fps);
        ++recording;
        return S_OK;
    } catch (...) { return failure(); }
}

BOOL WINAPI ClipsyGetWindowStats(ClipsyOutput* output, ClipsyWindowStats* stats) noexcept {
    return output && output->buffered && stats && output->buffered->windowStats(*stats);
}

HRESULT WINAPI ClipsyReadOutput(ClipsyOutput* output, BOOL includeCursor, ClipsyVideoFrame* frame) noexcept {
    return ClipsyWaitOutput(output, includeCursor, 0, frame);
}

HRESULT WINAPI ClipsyWaitOutput(ClipsyOutput* output, BOOL includeCursor, DWORD timeoutMs, ClipsyVideoFrame* frame) noexcept {
    if (!output || !frame) return E_INVALIDARG;
    *frame = {};
    try {
        if (output->buffered) {
            frame->changed = output->buffered->read(includeCursor, timeoutMs, output->texture, output->present);
            if (frame->changed) {
                output->bounds = output->buffered->bounds();
                ++output->imageVersion;
                if (output->video) output->video->setSource(output->texture.Get());
            }
            frame->texture = output->texture.Get();
            frame->present = output->present;
            return S_OK;
        }
        // Курсор накладывается на отдельную текстуру. Базовый кадр остаётся
        // чистым, поэтому малые изменения обновляем прямо на устройстве записи.
        frame->changed = output->acquire(true, timeoutMs);
        if (frame->changed) ++output->imageVersion;
        // Опрос без ожидания после позднего ReleaseFrame на некоторых драйверах
        // видит новый кадр только через такт. Даём DXGI время во время паузы таймера.
        output->release();
        if (!includeCursor && !output->canHideCursor()) return DXGI_ERROR_UNSUPPORTED;
        frame->texture = output->texture.Get();
        frame->present = output->present;
        auto& p = output->pointer;
        frame->mouse = p.stamp;
        frame->visible = p.position.Visible;
        frame->position = p.position.Position;
        frame->shape = p.shape;
        frame->pixels = p.pixels.data();
        frame->bytes = static_cast<UINT>(p.pixels.size());
        return S_OK;
    } catch (...) { return failure(); }
}

static HRESULT renderVideo(ClipsyOutput* output, const RECT* crop, UINT width, UINT height,
    BOOL cursor, ID3D11Texture2D* destination, ID3D11Texture2D** result) noexcept {
    if (!output || !crop || !result || !width || !height || !output->present ||
        crop->left < 0 || crop->top < 0 || IsRectEmpty(crop) ||
        crop->right > output->bounds.right - output->bounds.left ||
        crop->bottom > output->bounds.bottom - output->bounds.top) return E_INVALIDARG;
    *result = nullptr;
    try {
        if (!output->video) output->video = std::make_unique<clipsy::VideoPass>(output->texture.Get());
        auto& p = output->pointer;
        ClipsyVideoFrame mouse{};
        const bool draw = cursor && p.position.Visible;
        if (draw) {
            if (p.pixels.empty()) return DXGI_ERROR_UNSUPPORTED;
            mouse.position = p.position.Position;
            mouse.shape = p.shape;
            mouse.pixels = p.pixels.data();
        }
        if (destination == output->texture.Get()) return E_INVALIDARG;
        *result = output->video->draw(*crop, width, height, draw ? &mouse : nullptr,
            p.version, output->imageVersion, destination);
        return S_OK;
    } catch (...) { return failure(); }
}

HRESULT WINAPI ClipsyRenderOutput(ClipsyOutput* output, const RECT* crop,
    UINT width, UINT height, BOOL cursor, ID3D11Texture2D** result) noexcept {
    return renderVideo(output, crop, width, height, cursor, nullptr, result);
}

HRESULT WINAPI ClipsyRenderInto(ClipsyOutput* output, const RECT* crop,
    UINT width, UINT height, BOOL cursor, ID3D11Texture2D* destination) noexcept {
    if (!destination) return E_INVALIDARG;
    ID3D11Texture2D* rendered = nullptr;
    return renderVideo(output, crop, width, height, cursor, destination, &rendered);
}

void WINAPI ClipsyCloseOutput(ClipsyOutput* output) noexcept {
    if (!output) return;
    Guard lock;
    delete output;
    --recording;
}
