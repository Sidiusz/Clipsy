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
