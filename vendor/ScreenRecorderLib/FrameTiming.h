#pragma once
#include <algorithm>
#include <dxgi1_4.h>
#include <vector>

// Диагностический замер на потоке рекордера. Без флага не запрашиваем
// синхронизацию с GPU, чтобы не сериализовать обычную запись.
class FrameTiming final {
    CComPtr<ID3D11Query> fence;
    CComPtr<IDXGIAdapter3> adapter;
    UINT64 peakBytes = 0;
    unsigned memoryTicks = 0;
    LARGE_INTEGER frequency{}, requested{};
    INT64 source = 0, lastSource = 0, lastReady = 0;
    std::vector<double> elapsed, age, intervals, steps;
    unsigned repeated = 0;

    static void Report(const wchar_t* stage, const wchar_t* label, std::vector<double>& values) {
        if (values.empty()) return;
        std::sort(values.begin(), values.end());
        const size_t n = values.size();
        LOG_INFO(L"Display %ls %ls n=%u p50=%.3f p95=%.3f p99=%.3f max=%.3f ms", stage, label, unsigned(n),
            (values[(n - 1) / 2] + values[n / 2]) * 0.5, values[(n * 95 - 1) / 100],
            values[(n * 99 - 1) / 100], values.back());
    }

public:
    void Initialize(ID3D11Device* device) {
        wchar_t enabled[2]{};
        if (GetEnvironmentVariableW(L"CLIPSY_FRAME_PROFILE", enabled, 2) != 1) return;
        if (enabled[0] == L'2') {
            // Timestamp CPU submission without flushing the GPU command queue.
            QueryPerformanceFrequency(&frequency);
            CComQIPtr<IDXGIDevice> dxgi(device);
            CComPtr<IDXGIAdapter> owner;
            if (dxgi && SUCCEEDED(dxgi->GetAdapter(&owner))) owner.QueryInterface(&adapter);
            return;
        }
        if (enabled[0] != L'1') return;
        D3D11_QUERY_DESC event{ D3D11_QUERY_EVENT, 0 };
        if (FAILED(device->CreateQuery(&event, &fence))) {
            LOG_WARN(L"Display GPU timing unavailable");
            return;
        }
        QueryPerformanceFrequency(&frequency);
    }

    void Begin() {
        if (!frequency.QuadPart) return;
        source = 0;
        QueryPerformanceCounter(&requested);
    }

    void Native(INT64 qpc) {
        if (frequency.QuadPart) source = max(source, qpc);
    }

    void Wgc(INT64 time100ns) {
        if (frequency.QuadPart) Native(static_cast<INT64>(time100ns * (double(frequency.QuadPart) / 1.0e7)));
    }

    void Ready(ID3D11DeviceContext* context) {
        if (!frequency.QuadPart) return;
        if (!fence) {
            Sample();
            if (adapter && memoryTicks++ % 30 == 0) {
                DXGI_QUERY_VIDEO_MEMORY_INFO info{};
                if (SUCCEEDED(adapter->QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP_LOCAL, &info)))
                    peakBytes = max(peakBytes, info.CurrentUsage);
            }
            return;
        }
        context->End(fence);
        context->Flush();
        HRESULT hr;
        const auto deadline = GetTickCount64() + 2000;
        while ((hr = context->GetData(fence, nullptr, 0, D3D11_ASYNC_GETDATA_DONOTFLUSH)) == S_FALSE) {
            if (GetTickCount64() >= deadline) break;
            SwitchToThread();
        }
        if (hr != S_OK) {
            LOG_WARN(L"Display GPU timing failed 0x%08x", hr);
            frequency.QuadPart = 0;
            return;
        }
        Sample();
    }

    void Sample() {
        LARGE_INTEGER now{};
        QueryPerformanceCounter(&now);
        // Count only strictly increasing source timestamps in both modes.
        if (source <= lastSource) {
            ++repeated;
            return;
        }
        double ms = 1000.0 / frequency.QuadPart;
        double duration = (now.QuadPart - requested.QuadPart) * ms;
        if (!lastReady) {
            LOG_INFO(L"Display first %ls %.3f ms, source age %.3f ms",
                fence ? L"ready" : L"submit", duration, (now.QuadPart - source) * ms);
        } else if (elapsed.size() < 36000) {
            elapsed.push_back(duration);
            age.push_back((now.QuadPart - source) * ms);
            intervals.push_back((now.QuadPart - lastReady) * ms);
            steps.push_back((source - lastSource) * ms);
        }
        lastReady = now.QuadPart;
        lastSource = source;
    }

    ~FrameTiming() {
        const auto stage = fence ? L"ready" : L"submit";
        Report(stage, L"request", elapsed);
        Report(stage, L"age", age);
        Report(stage, L"fresh interval", intervals);
        Report(stage, L"source step", steps);
        if (lastReady) LOG_INFO(L"Display %ls repeats %u", stage, repeated);
        if (peakBytes) LOG_INFO(L"Display process peak local memory %.1f MiB", peakBytes / 1048576.0);
    }
};


// Collect bounded, media-time-aligned counters. Defer disk I/O until capture ends.
class WindowTiming final {
    struct Bucket {
        unsigned submitted = 0, fresh = 0, overflow = 0;
        double acquireMs = 0, writeMs = 0, holdMs = 0;
    };
    static constexpr unsigned seconds = 60;
    Bucket buckets[seconds]{};
    INT64 lastChange = 0;
    int firstHold = -1, firstAcquire = -1, firstWrite = -1, firstOverflow = -1;

public:
    void Record(INT64 start, INT64 duration, bool fresh, bool overflow, double acquire, double write) {
        if (start < 0 || start >= INT64(seconds) * 10000000) return;
        const auto ms = static_cast<int>(start / 10000);
        auto& b = buckets[ms / 1000];
        ++b.submitted;
        if (fresh) { ++b.fresh; lastChange = start; }
        if (overflow) {
            ++b.overflow;
            if (firstOverflow < 0) firstOverflow = ms;
        }
        const auto hold = (start + duration - lastChange) / 10000.0;
        if (firstHold < 0 && hold >= 49.9) firstHold = static_cast<int>(lastChange / 10000);
        if (firstAcquire < 0 && acquire >= 16.0) firstAcquire = ms;
        if (firstWrite < 0 && write >= 16.0) firstWrite = ms;
        b.holdMs = (std::max)(b.holdMs, hold);
        b.writeMs = (std::max)(b.writeMs, write);
        b.acquireMs = (std::max)(b.acquireMs, acquire);
    }

    void Report() const {
        if (!buckets[0].submitted) return;
        LOG_INFO(L"Window first 60 s, onset in media ms (-1 absent): hold50=%d overflow=%d acquire16=%d write16=%d",
            firstHold, firstOverflow, firstAcquire, firstWrite);
        for (unsigned i = 0; i < seconds; ++i) {
            const auto& b = buckets[i];
            if (!b.submitted) continue;
            LOG_INFO(L"Window second %u: %u fresh/%u submitted, %u overflow, max hold %.1f ms, acquire overrun %.2f ms, write %.2f ms",
                i, b.fresh, b.submitted, b.overflow, b.holdMs, b.acquireMs, b.writeMs);
        }
    }
};
