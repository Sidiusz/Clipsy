#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <dxgi1_2.h>
#include <cstdio>
#include "../../Clipsy.Capture/Pixels.h"

static bool copyRows() {
    uint32_t a[37]{}, b[38]{};
    for (UINT x = 0; x < 37; ++x) a[x] = 0x11337799u * x;
    // Невыровненное начало, хвост после вектора и сторожевые значения по краям.
    for (UINT n = 0; n <= 36; ++n) {
        b[0] = b[n + 1] = 0x12345678u;
        clipsy::copyOpaque(b + 1, a + 1, n);
        for (UINT x = 1; x <= n; ++x)
            if (b[x] != (a[x] | 0xff000000u)) return false;
        if (b[0] != 0x12345678u || b[n + 1] != 0x12345678u) return false;
    }
    return true;
}

static bool cursor() {
    DXGI_OUTDUPL_POINTER_SHAPE_INFO shape{};
    shape.Type = DXGI_OUTDUPL_POINTER_SHAPE_TYPE_COLOR;
    shape.Width = 4;
    shape.Height = 2;
    shape.Pitch = 20;
    const uint32_t pixels[10]{ 0, 0, 0, 0, 0, 0, 0xffff0000, 0x800000ff, 0, 0 };
    if (!clipsy::validShape(shape, sizeof pixels) || clipsy::validShape(shape, sizeof pixels - 1)) return false;
    uint32_t dst[]{ 1, 0xff000000, 0xff000000, 0xffabcdef, 2 };
    clipsy::drawCursor(dst + 1, 3, 1, -1, -1, shape, reinterpret_cast<const BYTE*>(pixels));
    if (dst[0] != 1 || dst[1] != 0xffff0000 || dst[2] != 0xff000080 ||
        dst[3] != 0xffabcdef || dst[4] != 2) return false;

    shape.Type = DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MASKED_COLOR;
    const uint32_t mask[10]{ 0x00010203, 0xffffffff };
    clipsy::drawCursor(dst + 1, 3, 1, 1, 0, shape, reinterpret_cast<const BYTE*>(mask));
    if (dst[1] != 0xffff0000 || dst[2] != 0xff010203 || dst[3] != 0xff543210 || dst[4] != 2) return false;

    shape.Type = DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MONOCHROME;
    shape.Pitch = 1;
    const BYTE mono[]{ 0x30, 0x50 };
    if (!clipsy::validShape(shape, sizeof mono)) return false;
    uint32_t line[]{ 0xff777777, 0xff112233, 0xff010203, 0xff102030 };
    clipsy::drawCursor(line, 4, 1, 0, 0, shape, mono);
    if (line[0] != 0xff000000 || line[1] != 0xffffffff ||
        line[2] != 0xff010203 || line[3] != 0xffefdfcf) return false;
    shape.Height = 1;
    if (clipsy::validShape(shape, 2)) return false;
    shape.Height = 2;
    shape.Width = 9;
    if (clipsy::validShape(shape, 2)) return false;
    shape.Pitch = 0xffffffffu;
    return !clipsy::validShape(shape, 0xffffffffu);
}

int main() {
    if (!copyRows()) return 1;
    if (!cursor()) return 2;
    std::puts("Opaque BGRA and DXGI cursor tests passed");
    return 0;
}
