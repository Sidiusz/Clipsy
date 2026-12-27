#include "FramePacing.h"
#include <cstdio>

static bool KeepsCadence(int fps) {
    const long long duration = 10000000 / fps;
    long long now = 0, lastFrame = 0, copyTime = 0;
    for (int frame = 1; frame <= 600; ++frame) {
        copyTime = duration / 4 + (frame % 4 + 1) * 1000;
        now += FramePacing::TimeUntilNextFrame(now, lastFrame, duration);
        now += copyTime;
        lastFrame = now;
        now += 1000;
    }
    return lastFrame == 600 * duration + copyTime;
}

static bool RecoversQueuedFrames() {
    constexpr long long period = 10000000 / 60;
    constexpr long long start = 10000000;
    clipsy::FrameHistory history(60, 16);
    history.begin(start);
    constexpr auto now = start + 14 * period + period / 2;
    auto position = start;
    for (int i = 0; i < 14; ++i) {
        history.begin(now);
        if (history.cutoff(now) != position) return false;
        history.received();
        position += FramePacing::DisplayDuration(now - position, period, true);
    }
    if (position != start + 14 * period) return false;
    if (FramePacing::DisplayDuration(now - start, period, false) != now - start) return false;
    if (FramePacing::DisplayDuration(16 * period, period, true) != period) return false;
    if (FramePacing::DisplayDuration(17 * period, period, true) != 2 * period) return false;
    if (FramePacing::DisplayDuration(9 * 333333, 333333, true) != 2 * 333333) return false;
    history.begin(now + 10000000);
    return history.cutoff(now + 10000000) == now + 10000000 - clipsy::MaxHistoryAge;
}

static bool BoundsRecovery() {
    constexpr auto pixels = 2560u * 1440u;
    constexpr uint64_t memory = 4ull << 30;
    if (clipsy::HistoryDepth(60, pixels, memory) != 16 ||
        clipsy::HistoryDepth(60, pixels, memory, true) != 16 ||
        clipsy::HistoryDepth(120, pixels, memory, true) != 32 ||
        clipsy::HistoryDepth(120, pixels, 8ull * 4 * pixels * 19 - 1, true) != 18 ||
        clipsy::HistoryDepth(120, pixels, 0, true) != 4 ||
        clipsy::HistoryDepth(120, 3840u * 2160u, memory, true) != 4 ||
        clipsy::HistoryDepth(30, pixels, memory) != 9 ||
        clipsy::HistoryDepth(240, pixels, memory) != 16 ||
        clipsy::HistoryDepth(60, 3840u * 2160u, memory) != 4 ||
        clipsy::HistoryDepth(60, pixels, 0) != 4 ||
        clipsy::HistoryDepth(60, pixels, 8ull * 4 * pixels * 7 - 1) != 6) return false;
    for (int fps : { 24, 30, 50, 60, 90, 120, 144, 240 }) {
        const auto interval = 10000000LL / fps;
        for (int gap = 1; gap <= fps * 3; ++gap) {
            const auto now = interval * gap + interval / 3;
            long long rendered = 0;
            int calls = 0;
            while (rendered + interval <= now) {
                const auto duration = FramePacing::DisplayDuration(now - rendered, interval, true);
                if (duration < interval || duration % interval || ++calls > 16) return false;
                rendered += duration;
            }
            if (rendered != gap * interval) return false;
        }
    }
    return true;
}

static bool DropsExcessHistory() {
    constexpr long long period = 10000000 / 60;
    long long now = 10000000;
    clipsy::FrameHistory history(60, 7);
    history.begin(now);
    history.late();
    history.received();
    history.late();
    auto previous = history.cutoff(now);
    if (previous < now - 3 * period || previous > now - 3 * period + period / 60 + 1) return false;
    for (int i = 0; i < 120; ++i) {
        now += period;
        history.begin(now);
        history.received();
        const auto cutoff = history.cutoff(now);
        if (cutoff < previous + period || cutoff > previous + period + period / 60 + 1) return false;
        previous = cutoff;
    }
    if (history.cutoff(now) != now - period) return false;
    for (int i = 0; i < 10; ++i) history.late();
    if (history.cutoff(now) != now - period) return false;
    clipsy::FrameHistory largeDisplay(60, 4);
    largeDisplay.begin(now);
    largeDisplay.late();
    if (largeDisplay.cutoff(now) != now - 2 * period) return false;
    clipsy::FrameHistory slow(10, 7);
    slow.begin(now);
    slow.late();
    return now - slow.cutoff(now) <= 833333;
}

static bool RespectsDisplayRefresh() {
    if (clipsy::CaptureInterval(60, 180) != 120000 || clipsy::CaptureInterval(60, 0) ||
        clipsy::CaptureInterval(60, 90) || clipsy::CaptureInterval(0, 240)) return false;
    for (unsigned fps : { 24u, 30u, 50u, 60u, 90u, 120u, 144u, 240u }) {
        for (unsigned refresh = fps; refresh <= 540; ++refresh) {
            const auto minimum = clipsy::CaptureInterval(fps, refresh);
            const auto ticks = (minimum * refresh + 9999999) / 10000000;
            if (minimum < 0 || ticks * fps > refresh || minimum * fps > 7500000) return false;
        }
    }
    return true;
}

static bool RejectsTimerJitter() {
    constexpr long long period = 10000000 / 60;
    constexpr long long start = 10000000;
    clipsy::FrameHistory history(60, 11);
    history.begin(start);
    for (int i = 1; i <= 600; ++i) {
        const auto ideal = start + i * period;
        const auto now = ideal + (i % 2 ? period / 5 : -period / 5);
        history.begin(now);
        history.received();
        const auto error = history.cutoff(now) + period - ideal;
        if (error < -period / 32 || error > period / 32) return false;
    }
    return true;
}

static bool KeepsAudioDuration() {
    for (int fps : { 30, 60, 120, 144, 180, 240 }) {
        for (unsigned rate : { 44100u, 48000u }) {
            long long count = 0;
            const auto frame = (10000000LL + fps / 2) / fps;
            for (int i = 0; i < fps * 600; ++i) {
                const auto start = i * frame;
                count += FramePacing::AudioSamples(start, frame, rate);
                if (count != ((start + frame) * rate + 5000000) / 10000000) return false;
            }
        }
    }
    return FramePacing::AudioSamples(0, 166666, 48000) == 800 &&
        FramePacing::AudioSamples(0, 166667, 48000) == 800 &&
        FramePacing::AudioSamples(83490123456789LL, 10000000, 48000) == 48000 &&
        FramePacing::AudioSamples(0, 0, 48000) == 0;
}

static bool HoldsMissedTicksWithoutResubmitting() {
    for (unsigned fps : { 30u, 60u, 120u, 144u, 240u }) {
        FramePacing::VideoTimeline timeline;
        FramePacing::VideoSpan span;
        long long end = 0;
        long long previous = 0;
        // Include a nearly one-second stall, then a regular frame immediately.
        for (long long frame : { 1, 2, 3, 114, 115, 130, 131, 132, 10000000 }) {
            const auto boundary = frame * 10000000 / fps;
            if (timeline.Extend(boundary, fps, span) != frame - previous) return false;
            if (span.start != end || span.duration <= 0 || span.start + span.duration != boundary) return false;
            if (timeline.Extend(boundary + 1, fps, span) != 0) return false;
            if (timeline.Extend(end, fps, span) != 0) return false;
            end = boundary;
            previous = frame;
        }
    }
    return true;
}

static bool SamplesWindowOnClock() {
    constexpr long long second = 10000000;
    constexpr long long period = second / 120;
    const long long start = second;
    for (int fps : {60, 90, 100, 120, 144, 180}) {
        clipsy::FrameHistory history(120, 16);
        int next = 0, previous = -1, changes = 0, repeats = 0;
        auto stamp = [&](int index) { return start + index * second / fps; };
        for (int i = 0; i <= 1200; ++i) {
            const auto now = start + i * second / 120;
            history.begin(now);
            auto limit = history.windowDeadline(now);
            auto target = history.windowTarget(now);
            if (limit > now || target > limit || limit - target != period) return false;
            int selected = previous;
            if (stamp(next) <= limit) {
                selected = next++;
                while (stamp(selected) <= target && stamp(next) <= limit) selected = next++;
            }
            if (selected >= 0 && stamp(selected) > limit) return false;
            if (selected != previous) { ++changes; repeats = 0; }
            else if (previous >= 0 && ++repeats > 1) return false;
            previous = selected;
        }
        const int expected = (std::min)(fps, 120) * 10;
        if (changes < expected - 1 || changes > expected + 1) return false;
    }
    return true;
}

int main() {
    const int frameRates[] = { 30, 60, 120, 240 };
    for (int fps : frameRates) {
        if (!KeepsCadence(fps)) {
            std::printf("Capture and render overhead changed the %d fps cadence\n", fps);
            return 1;
        }
    }
    const long long duration = 10000000 / 60;
    if (FramePacing::TimeUntilNextFrame(10 * duration, duration, duration) != 0) return 2;
    const long long recovered = 10 * duration + 1000;
    const long long wait = FramePacing::TimeUntilNextFrame(recovered, recovered, duration);
    if (wait <= 0 || recovered + wait != 11 * duration) return 3;
    if (FramePacing::TimeUntilNextFrame(0, 0, 0) != 0) return 4;
    long long position = 0;
    const auto late = 3 * duration;
    for (int i = 0; i < 3; ++i) {
        if (FramePacing::TimeUntilNextFrame(late, position, duration) != 0) return 5;
        position += FramePacing::DisplayDuration(late - position, duration);
    }
    if (position != late || FramePacing::TimeUntilNextFrame(late, position, duration) != duration) return 6;
    if (FramePacing::DisplayDuration(60 * duration, duration) != 60 * duration) return 7;
    if (FramePacing::SourceAgeLimit(0) != 500000 || FramePacing::SourceAgeLimit(10) != 500000) return 8;
    for (int fps : frameRates) {
        const auto limit = FramePacing::SourceAgeLimit(fps);
        if (limit != 10000000 / fps || FramePacing::IsStale(limit - 1, 0, limit) ||
            !FramePacing::IsStale(limit, 0, limit)) return 10;
    }
    if (FramePacing::LateFrameWait(0, 0) || FramePacing::LateFrameWait(3.99, 1) ||
        FramePacing::LateFrameWait(16.6, 2) || FramePacing::LateFrameWait(16.6, 0) != 3 ||
        FramePacing::LateFrameWait(8.3, 1) != 2 || FramePacing::LateFrameWait(100, 0) != 3) return 11;
    if (FramePacing::DisplayDuration(4 * duration, duration) != duration) return 9;
    if (!RecoversQueuedFrames()) return 12;
    if (!DropsExcessHistory()) return 13;
    if (!KeepsAudioDuration()) return 14;
    if (FramePacing::MissingAudioSamples(0, 480, 9600) ||
        FramePacing::MissingAudioSamples(960, 100, 9600) ||
        FramePacing::MissingAudioSamples(960, 960, 9600) ||
        FramePacing::MissingAudioSamples(960, 1440, 9600) != 480 ||
        FramePacing::MissingAudioSamples(960, 100000000, 9600)) return 15;
    if (!RespectsDisplayRefresh()) return 16;
    if (!RejectsTimerJitter()) return 17;
    if (!BoundsRecovery()) return 18;
    if (!HoldsMissedTicksWithoutResubmitting()) return 19;
    if (!SamplesWindowOnClock()) return 20;
    if (FramePacing::SurfaceCount(1920, 1080, 120) != 24 || FramePacing::SurfaceCount(1920, 1080, 60) != 8 ||
        FramePacing::SurfaceCount(2560, 1440, 120) != 13 || FramePacing::SurfaceCount(3840, 2160, 120) != 8) return 21;
    std::puts("Frame pacing tests passed");
    return 0;
}
