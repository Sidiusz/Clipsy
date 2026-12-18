#pragma once

namespace FramePacing {
    // SystemRelativeTime and the converted QPC clock use 100 ns units.
    // Limit video lag behind audio to a 50 ms target when newer frames exist.
    inline bool IsStale(long long now, long long sample) {
        return now - sample >= 500000;
    }

    // Recover short GPU stalls one queued frame at a time. Limit catch-up work
    // to three additional samples; a longer outage stays on the media timeline.
    inline long long DisplayDuration(long long elapsed, long long interval) {
        if (interval <= 0 || elapsed > 4 * interval) return elapsed;
        return interval;
    }

    inline long long TimeUntilNextFrame(long long now, long long lastFrame, long long duration) {
        if (duration <= 0) return 0;
        const long long nextFrame = (lastFrame / duration + 1) * duration;
        return nextFrame > now ? nextFrame - now : 0;
    }
}
