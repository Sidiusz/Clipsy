#pragma once
#include "ClipsyCapture.h"
#include "FrameHistory.h"
#include <winrt/Windows.Graphics.Capture.h>
#include <chrono>
#include <condition_variable>
#include <mutex>
#include <vector>

namespace clipsy {
// CreateFreeThreaded dispatches FrameArrived on a WGC worker. Lease the
// surfaces there, leaving the D3D11 immediate context on the recorder thread.
class WindowFrames final {
    using Frame = winrt::Windows::Graphics::Capture::Direct3D11CaptureFrame;
    using Pool = winrt::Windows::Graphics::Capture::Direct3D11CaptureFramePool;
    std::vector<Frame> frames;
    unsigned head = 0, count = 0;
    const unsigned capacity;
    std::mutex gate;
    std::condition_variable available;
    HRESULT status = S_OK;
    ClipsyWindowStats stats{};
    int64_t lastStamp = 0;

    Frame pop() {
        Frame result = std::move(frames[head]);
        head = (head + 1) % capacity;
        --count;
        return result;
    }

public:
    // Reserve one surface for the encoder and one for the next arrival.
    explicit WindowFrames(unsigned depth) : frames(depth - 2, nullptr), capacity(depth - 2) {}

    void stop(HRESULT reason) noexcept {
        {
            std::lock_guard lock(gate);
            if (SUCCEEDED(status)) status = reason;
        }
        available.notify_all();
    }

    void arrived(Pool const& sender) noexcept {
        try {
            for (unsigned i = 0; i < capacity; ++i) {
                Frame expired{ nullptr };
                {
                    // Serialize the nonblocking dequeue with stop so a late
                    // callback cannot touch a closed or replaced frame pool.
                    std::lock_guard lock(gate);
                    if (FAILED(status)) return;
                    auto frame = sender.TryGetNextFrame();
                    if (!frame) return;
                    const auto stamp = frame.SystemRelativeTime().count();
                    if (stamp <= lastStamp) {
                        expired = std::move(frame);
                    } else {
                        if (count == capacity) {
                            expired = pop();
                            ++stats.evicted;
                        }
                        frames[(head + count) % capacity] = std::move(frame);
                        ++count;
                        ++stats.received;
                        stats.worker = GetCurrentThreadId();
                        stats.peak = std::max(stats.peak, count);
                        if (lastStamp) stats.maxStep = std::max(stats.maxStep, stamp - lastStamp);
                        lastStamp = stamp;
                    }
                }
                available.notify_one();
                if (expired) expired.Close();
            }
        } catch (...) { stop(winrt::to_hresult()); }
    }

    Frame take(DWORD timeoutMs, int64_t through) {
        std::unique_lock lock(gate);
        if (!count && timeoutMs)
            available.wait_for(lock, std::chrono::milliseconds(timeoutMs), [&] { return count || FAILED(status); });
        if (FAILED(status)) throw status;
        stats.reader = GetCurrentThreadId();
        // Leave future samples queued, even if the encoder is catching up.
        return count && frames[head].SystemRelativeTime().count() <= through ? pop() : nullptr;
    }

    ClipsyWindowStats snapshot() {
        std::lock_guard lock(gate);
        return stats;
    }

    void shutdown() noexcept {
        stop(E_ABORT);
        for (auto& frame : frames) {
            try { if (frame) frame.Close(); } catch (...) {}
            frame = nullptr;
        }
    }
};
}
