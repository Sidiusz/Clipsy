#pragma once
#include <d3d11.h>
#include <dxgi1_2.h>
#include <stdint.h>

#ifdef CLIPSY_CAPTURE_BUILD
#define CLIPSY_API extern "C" __declspec(dllexport)
#else
#define CLIPSY_API extern "C" __declspec(dllimport)
#endif

// Все метки в тиках QPC. Обновление одного курсора не считается новым изображением.
struct ClipsyFrameInfo {
    int64_t acquired;
    int64_t mapped;
    int64_t latestPresent;
    uint32_t updated;
    uint32_t outputs;
    uint32_t copied;
    uint32_t verified;
};

// Прямоугольники заданы в физических координатах рабочего стола.
// Буфер принадлежит вызывающему коду. При ошибке его содержимое использовать нельзя.
CLIPSY_API HRESULT WINAPI ClipsyGrab(const RECT* desktop, const RECT* screens, UINT count,
    BOOL cursor, BYTE* bgra, UINT capacity, uint64_t prepared, ClipsyFrameInfo* info) noexcept;
// Создаёт основу для следующего снимка из уже прочитанных поверхностей, без захвата.
CLIPSY_API HRESULT WINAPI ClipsyPrepare(BYTE* bgra, UINT capacity, uint64_t* key) noexcept;
// При простое можно оставить только устройства. Поверхности и сеансы DXGI закрываются всегда.
CLIPSY_API void WINAPI ClipsyReleaseDesktop(BOOL keepDevices = FALSE) noexcept;

struct ClipsyOutput;
struct ClipsyWindowStats {
    unsigned received, evicted, peak, worker, reader;
    int64_t maxStep; // WGC timestamps in 100 ns units
};
struct ClipsyVideoFrame {
    // Текстура BGRA8 или RGBA8 и форма курсора действительны до следующего чтения
    // или закрытия. Оба варианта ClipsyRender возвращают кодировщику BGRA8.
    ID3D11Texture2D* texture;
    int64_t present;
    int64_t mouse;
    POINT position;
    DXGI_OUTDUPL_POINTER_SHAPE_INFO shape;
    BYTE* pixels;
    UINT bytes;
    BOOL visible;
    BOOL changed;
};

// Запись использует устройство и поток кодировщика. Один выход читает один поток.
CLIPSY_API HRESULT WINAPI ClipsyOpenOutput(ID3D11Device* device, const wchar_t* name,
    UINT width, UINT height, ClipsyOutput** output) noexcept;
CLIPSY_API HRESULT WINAPI ClipsyOpenBufferedOutput(ID3D11Device* device, const wchar_t* name,
    UINT width, UINT height, BOOL cursor, UINT fps, ClipsyOutput** output) noexcept;
// Окно остаётся единственным источником, даже если оно перекрыто другим окном.
CLIPSY_API HRESULT WINAPI ClipsyOpenBufferedWindow(ID3D11Device* device, HWND window,
    BOOL cursor, UINT fps, ClipsyOutput** output) noexcept;
CLIPSY_API BOOL WINAPI ClipsyGetWindowStats(ClipsyOutput* output, ClipsyWindowStats* stats) noexcept;
// Если указатель уже нарисован драйвером, запрос без него вернёт DXGI_ERROR_UNSUPPORTED.
CLIPSY_API HRESULT WINAPI ClipsyReadOutput(ClipsyOutput* output, BOOL includeCursor, ClipsyVideoFrame* frame) noexcept;
CLIPSY_API HRESULT WINAPI ClipsyWaitOutput(ClipsyOutput* output, BOOL includeCursor, DWORD timeoutMs,
    ClipsyVideoFrame* frame) noexcept;
// Координаты локальны для выхода. Текстура доступна только для чтения до следующего
// обращения к выходу. Для асинхронного кодирования нужна собственная копия.
CLIPSY_API HRESULT WINAPI ClipsyRenderOutput(ClipsyOutput* output, const RECT* crop,
    UINT width, UINT height, BOOL cursor, ID3D11Texture2D** result) noexcept;
// Буфер на том же устройстве предоставляет кодировщик. Он отвечает за то,
// чтобы предыдущая запись в этот буфер уже была полностью обработана.
CLIPSY_API HRESULT WINAPI ClipsyRenderInto(ClipsyOutput* output, const RECT* crop,
    UINT width, UINT height, BOOL cursor, ID3D11Texture2D* destination) noexcept;
CLIPSY_API void WINAPI ClipsyCloseOutput(ClipsyOutput* output) noexcept;
