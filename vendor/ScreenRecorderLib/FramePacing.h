#pragma once
#include "FrameHistory.h"

namespace FramePacing {
    constexpr unsigned MaxVideoSurfaces = 24;

    // Above 60 fps, more than eight samples can still belong to the writer.
    // Grow on demand, keeping the old limit for large surfaces.
    inline unsigned SurfaceCount(unsigned w, unsigned h, unsigned fps) {
        if (fps <= 60 || !w || !h) return 8;
        constexpr unsigned pixels = 192u * 1024u * 1024u / 4u;
        return std::clamp(pixels / w / h, 8u, MaxVideoSurfaces);
    }

    struct VideoSpan {
        long long start = 0, duration = 0;
    };

    // Keep the output on the requested frame grid. When capture misses a
    // deadline, one longer sample covers the gap without more encoder work.
    class VideoTimeline {
        long long next = 0;
    public:
        long long Extend(long long end, unsigned fps, VideoSpan& span) {
            constexpr long long second = 10000000;
            const auto target = (end * fps + second / 2) / second;
            if (target <= next) return 0;
            const auto ticks = target - next;
            span.start = next * second / fps;
            span.duration = target * second / fps - span.start;
            next = target;
            return ticks;
        }
    };

    // Round the two boundaries, not the duration of every video frame.
    // This keeps adjacent PCM blocks contiguous even at fractional samples/frame.
    inline long long AudioSamples(long long start, long long duration, unsigned sampleRate) {
        if (duration <= 0 || !sampleRate) return 0;
        const auto at = [sampleRate](long long t) {
            constexpr auto second = 10000000LL;
            return t / second * sampleRate + (t % second * sampleRate + second / 2) / second;
        };
        return at(start + duration) - at(start);
    }

    inline unsigned MissingAudioSamples(unsigned long long expected, unsigned long long actual, unsigned capacity) {
        // A reset or a new device clock is not a gap in the current packet queue.
        if (!expected || actual <= expected || actual - expected > capacity) return 0;
        return static_cast<unsigned>(actual - expected);
    }

    // SystemRelativeTime and the converted QPC clock use 100 ns units.
    // Keep at most one output interval of queued WGC history when a newer
    // frame exists. The encoder's queue depth is independent of source age.
    inline long long SourceAgeLimit(unsigned fps) {
        return fps > 20 ? 10000000LL / fps : 500000LL;
    }

    inline bool IsStale(long long now, long long sample, long long limit) {
        return now - sample >= limit;
    }

    inline unsigned LateFrameWait(double delayMs, unsigned repeats) {
        if (repeats >= 2 || delayMs < 4) return 0;
        return delayMs >= 12 ? 3u : static_cast<unsigned>(delayMs / 4);
    }

    // Consume real buffered samples before requesting CFR padding. Bound the
    // catch-up work even if capture is persistently slower than playback.
    inline long long DisplayDuration(long long elapsed, long long interval, bool buffered = false) {
        if (interval <= 0) return elapsed;
        if (elapsed <= 4 * interval) return interval;
        if (!buffered) return elapsed;
        // Pad only the part outside the recoverable window. Keep the
        // remaining media deadlines aligned to the original frame grid.
        const auto ticks = elapsed / interval;
        const auto budget = clipsy::HistoryTicks(interval);
        return ticks > budget ? (ticks - budget) * interval : interval;
    }

    inline long long FrameDelay(long long now, long long lastFrame, long long duration) {
        if (duration <= 0) return 0;
        const long long nextFrame = (lastFrame / duration + 1) * duration;
        return nextFrame - now;
    }

    inline long long TimeUntilNextFrame(long long now, long long lastFrame, long long duration) {
        return (std::max)(0LL, FrameDelay(now, lastFrame, duration));
    }
}
