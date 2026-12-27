#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mfreadwrite.h>
#include <mferror.h>
#include <shlwapi.h>
#include <wrl/client.h>
#include <fcntl.h>
#include <io.h>
#include <cstdio>
#include <cstring>
#include <vector>
#include <algorithm>

using Microsoft::WRL::ComPtr;

static void check(HRESULT hr) {
    if (FAILED(hr)) throw hr;
}

static ComPtr<IMFSourceReader> openStream(const std::vector<BYTE>& data, DWORD stream) {
    ComPtr<IStream> mp4;
    mp4.Attach(SHCreateMemStream(data.data(), static_cast<UINT>(data.size())));
    if (!mp4) throw E_OUTOFMEMORY;
    ComPtr<IMFByteStream> bytes;
    check(MFCreateMFByteStreamOnStream(mp4.Get(), &bytes));
    ComPtr<IMFSourceReader> reader;
    check(MFCreateSourceReaderFromByteStream(bytes.Get(), nullptr, &reader));
    check(reader->SetStreamSelection(MF_SOURCE_READER_ALL_STREAMS, FALSE));
    check(reader->SetStreamSelection(stream, TRUE));
    return reader;
}

static void verifySilence(const std::vector<BYTE>& data) {
    const DWORD audio = static_cast<DWORD>(MF_SOURCE_READER_FIRST_AUDIO_STREAM);
    auto reader = openStream(data, audio);
    ComPtr<IMFMediaType> type, actual;
    check(MFCreateMediaType(&type));
    check(type->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Audio));
    check(type->SetGUID(MF_MT_SUBTYPE, MFAudioFormat_PCM));
    check(reader->SetCurrentMediaType(audio, nullptr, type.Get()));
    check(reader->GetCurrentMediaType(audio, &actual));
    UINT32 rate = 0, align = 0;
    check(actual->GetUINT32(MF_MT_AUDIO_SAMPLES_PER_SECOND, &rate));
    check(actual->GetUINT32(MF_MT_AUDIO_BLOCK_ALIGNMENT, &align));
    if (!rate || !align) throw E_FAIL;
    LONGLONG first = 0, last = 0, end = 0, samples = 0;
    for (;;) {
        DWORD flags = 0;
        LONGLONG stamp = 0;
        ComPtr<IMFSample> sample;
        check(reader->ReadSample(audio, 0, nullptr, &flags, &stamp, &sample));
        if (flags & MF_SOURCE_READERF_ERROR) throw E_FAIL;
        if (flags & MF_SOURCE_READERF_ENDOFSTREAM) break;
        if (!sample) continue;
        if (!samples) first = stamp;
        else if (stamp <= last) throw MF_E_INVALID_TIMESTAMP;
        DWORD bytes = 0;
        check(sample->GetTotalLength(&bytes));
        if (bytes % align) throw E_FAIL;
        samples += bytes / align;
        end = stamp + (bytes / align) * 10000000LL / rate;
        last = stamp;
    }
    if (!samples) throw E_FAIL;
    std::printf("Silent PCM %lldms start=%lldms end=%lldms\n", samples * 1000 / rate, first / 10000, end / 10000);
}

// MP4 может содержать индекс в конце. В памяти доступен произвольный переход
// по файлу, а в обычном канале stdin его нет. Пиксели не записываем на диск.
static void verify(bool numbered, bool silence) {
    _setmode(_fileno(stdin), _O_BINARY);
    std::vector<BYTE> data;
    BYTE block[65536];
    while (size_t n = std::fread(block, 1, sizeof block, stdin)) {
        if (data.size() + n > 512u * 1024u * 1024u) throw E_OUTOFMEMORY;
        data.insert(data.end(), block, block + n);
    }
    if (data.empty() || std::ferror(stdin)) throw E_FAIL;
    if (silence) verifySilence(data);
    const DWORD video = static_cast<DWORD>(MF_SOURCE_READER_FIRST_VIDEO_STREAM);
    auto reader = openStream(data, video);
    ComPtr<IMFMediaType> requested, actual;
    check(MFCreateMediaType(&requested));
    check(requested->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video));
    check(requested->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_NV12));
    check(reader->SetCurrentMediaType(video, nullptr, requested.Get()));
    check(reader->GetCurrentMediaType(video, &actual));
    UINT32 width, height;
    check(MFGetAttributeSize(actual.Get(), MF_MT_FRAME_SIZE, &width, &height));
    const UINT32 stride = MFGetAttributeUINT32(actual.Get(), MF_MT_DEFAULT_STRIDE, width);
    UINT32 left = 0, top = 0;
    // HEVC may expose aligned storage (e.g. 1088 rows) and describe the
    // visible picture only on the compressed stream's media type.
    ComPtr<IMFMediaType> native;
    check(reader->GetNativeMediaType(video, 0, &native));
    MFVideoArea area{};
    for (const auto& type : { actual, native }) {
        if (FAILED(type->GetBlob(MF_MT_MINIMUM_DISPLAY_APERTURE,
            reinterpret_cast<BYTE*>(&area), sizeof area, nullptr))) continue;
        if (area.OffsetX.value < 0 || area.OffsetY.value < 0 || area.OffsetX.fract || area.OffsetY.fract ||
            area.Area.cx <= 0 || area.Area.cy <= 0) throw MF_E_INVALIDMEDIATYPE;
        if (UINT32(area.Area.cx) == width && UINT32(area.Area.cy) == height) break;
        left = area.OffsetX.value;
        top = area.OffsetY.value;
        if (left + area.Area.cx > width || top + area.Area.cy > height) throw MF_E_INVALIDMEDIATYPE;
        width = area.Area.cx;
        height = area.Area.cy;
        break;
    }
    if (!width || !height || stride < left + width) throw MF_E_INVALIDMEDIATYPE;

    unsigned frames = 0, same = 0, changed = 0;
    unsigned invalid = 0, reordered = 0, duplicated = 0, skipped = 0, previousId = 0;
    LONGLONG start = 0, last = 0, gap = 0;
    std::vector<BYTE> previous, visible;
    for (;;) {
        DWORD flags = 0;
        LONGLONG stamp = 0;
        ComPtr<IMFSample> sample;
        check(reader->ReadSample(video, 0, nullptr, &flags, &stamp, &sample));
        if (flags & MF_SOURCE_READERF_ERROR) throw E_FAIL;
        if (flags & MF_SOURCE_READERF_ENDOFSTREAM) break;
        if (!sample) continue;
        if (!frames) start = stamp;
        else if (stamp <= last) throw MF_E_INVALID_TIMESTAMP;
        if (frames) gap = std::max(gap, stamp - last);
        last = stamp;
        ComPtr<IMFMediaBuffer> buffer;
        check(sample->ConvertToContiguousBuffer(&buffer));
        BYTE* pixels = nullptr;
        DWORD length = 0;
        check(buffer->Lock(&pixels, nullptr, &length));
        const size_t plane = size_t(width) * height;
        if (size_t(top + height - 1) * stride + left + width > length) {
            buffer->Unlock();
            throw E_FAIL;
        }
        pixels += size_t(top) * stride + left;
        if (stride != width) {
            visible.resize(plane);
            for (UINT32 y = 0; y < height; ++y)
                std::memcpy(visible.data() + size_t(y) * width, pixels + size_t(y) * stride, width);
            pixels = visible.data();
        }
        if (numbered) {
            // В середине каждой клетки яркость после сжатия должна оставаться
            // уверенно по свою сторону порога. Пропуски и повторы считаем отдельно.
            if (width < 288 || height < 64) { buffer->Unlock(); throw E_INVALIDARG; }
            unsigned id = 0;
            bool readable = true;
            for (unsigned bit = 0; bit < 16; ++bit) {
                const unsigned x = 16 + bit * 16 + 8;
                int diff = 0;
                for (unsigned y = 22; y < 26; ++y)
                    for (unsigned u = x - 2; u < x + 2; ++u)
                        diff += int(pixels[y * width + u]) - pixels[(y + 16) * width + u];
                if (std::abs(diff) < 16 * 96) readable = false;
                if (diff > 0) id |= 1u << bit;
            }
            if (!readable) ++invalid;
            if (frames) {
                if (id < previousId) ++reordered;
                else if (id == previousId) ++duplicated;
                else skipped += id - previousId - 1;
            }
            previousId = id;
        }
        // Сравниваем яркость соседних декодированных кадров. Потери кодека
        // могут менять младшие биты даже при неизменном изображении.
        if (frames) {
            if (std::memcmp(previous.data(), pixels, plane) == 0) ++same;
            else {
                unsigned significant = 0;
                for (size_t i = 0; i < plane; ++i) {
                    if (std::abs(int(previous[i]) - pixels[i]) > 8 && ++significant >= 64) {
                        ++changed;
                        break;
                    }
                }
            }
        }
        previous.assign(pixels, pixels + plane);
        check(buffer->Unlock());
        ++frames;
    }
    std::printf("Decoded %u frames %ux%u span=%lldms maxGap=%lldus sameLuma=%u changedLuma=%u\n",
        frames, width, height, (last - start) / 10000, gap / 10, same, changed);
    if (numbered) std::printf("Numbered invalid=%u reordered=%u duplicates=%u skipped=%u last=%u\n",
        invalid, reordered, duplicated, skipped, previousId);
}

int main(int argc, char** argv) {
    bool numbered = false, silence = false;
    for (int i = 1; i < argc; ++i) {
        if (!std::strcmp(argv[i], "--numbered")) numbered = true;
        else if (!std::strcmp(argv[i], "--silence")) silence = true;
        else return 2;
    }
    auto hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    if (FAILED(hr)) return 1;
    hr = MFStartup(MF_VERSION);
    if (SUCCEEDED(hr)) {
        try { verify(numbered, silence); }
        catch (HRESULT error) { hr = error; }
        catch (...) { hr = E_FAIL; }
        MFShutdown();
    }
    CoUninitialize();
    if (FAILED(hr)) std::fprintf(stderr, "Media Foundation decode error 0x%08lx\n", hr);
    return FAILED(hr) ? 1 : 0;
}
