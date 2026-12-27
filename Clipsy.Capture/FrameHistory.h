#pragma once
#include <algorithm>
#include <cstdint>

namespace clipsy {
constexpr int64_t MaxHistoryAge = 2500000; // 250 ms in 100 ns units
constexpr int MaxHistoryTicks = 15;

inline int64_t HistoryTicks(int64_t period) {
    return period > 0 ? (std::min)(int64_t{MaxHistoryTicks}, MaxHistoryAge / period) : 0;
}

inline int HistoryDepth(unsigned fps, uint64_t pixels, uint64_t headroom, bool window = false) {
    if (!pixels || pixels > 4096u * 1024u) return 4;
    // Keep a slot for the surface currently in use. Spend at most one
    // eighth of the remaining local budget on the pool above the minimum.
    // Window capture needs spare surfaces while GPU reads submitted to
    // Media Foundation are in flight. These do not extend the playback queue.
    const auto wanted = window && fps > 60 ? 32u :
        1 + (std::min)(unsigned(MaxHistoryTicks), (fps + 3u) / 4u);
    const auto affordable = headroom / 8 / (pixels * 4);
    return static_cast<int>((std::max)(uint64_t{4}, (std::min)(uint64_t{wanted}, affordable)));
}

// Set the minimum spacing just past the last refresh we can skip. For
// example, 180 Hz -> 60 fps can skip two refreshes, 90 Hz -> 60 cannot.
inline int64_t CaptureInterval(unsigned fps, unsigned refresh) {
    if (!fps || refresh / fps < 2) return 0;
    const auto skip = refresh / fps - 1;
    const auto millis = 1000LL * skip / refresh + 1;
    return (std::min)(millis * 10000, 7500000LL / fps);
}

// WGC timestamps and the playback clock are expressed in 100 ns units.
class FrameHistory final {
    const int64_t period, backlog, extraLimit, decay;
    int64_t due = 0, extra = 0;
    unsigned misses = 0;

public:
    FrameHistory(unsigned fps, unsigned depth)
        : period(10000000LL / fps), backlog(HistoryTicks(period) * period),
          extraLimit(depth >= 5 ? 2 * period : depth == 4 ? period : 0),
          decay((period + fps - 1) / fps) {}

    void begin(int64_t now) {
        const auto delay = now - due - period;
        // Follow the capture clock without letting timer jitter move the
        // sampling point by a whole display refresh. Keep missed deadlines
        // intact when draining the pool after a short encoder stall.
        if (due && delay >= -period && delay <= backlog) {
            due += period;
            if (delay < period / 2)
                due += std::clamp(delay / 4, -period / 32, period / 32);
        } else {
            // A longer hitch can still leave usable frames near its end.
            due = due && delay > backlog ? now - backlog : now;
            extra = 0;
            misses = 0;
        }
    }

    void late() {
        if (misses < 2) {
            ++misses;
            extra = (std::min)(extraLimit, extra + period);
        } else extra = 0;
    }

    void received() {
        misses = 0;
        // Release one extra frame per second gradually to avoid a jump.
        extra = (std::max)(int64_t{0}, extra - decay);
    }

    int64_t cutoff(int64_t now) const {
        const auto age = (std::min)(period + extra, int64_t{ 833333 });
        return (std::max)(due - age, now - MaxHistoryAge);
    }

    // Allow one interval of source jitter. Keep the same tolerance as begin()
    // so rounding a fractional period cannot delay a frame by another tick.
    int64_t windowDeadline(int64_t now) const {
        return (std::max)(due - period + period / 32, now - MaxHistoryAge);
    }

    int64_t windowTarget(int64_t now) const {
        return (std::max)(due - 2 * period + period / 32, now - MaxHistoryAge);
    }
};
}
