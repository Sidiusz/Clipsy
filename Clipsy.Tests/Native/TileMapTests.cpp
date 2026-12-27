#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <cstdio>
#include <vector>
#include "../../Clipsy.Capture/TileMap.h"
#include "../../Clipsy.Capture/VideoPass.h"
#include "../../Clipsy.Capture/Pixels.h"
using Microsoft::WRL::ComPtr;

static int video(ID3D11Device* device, ID3D11DeviceContext* context, DXGI_FORMAT format) {
    // Рамка за границей выделения окрашена в красный. Внутри движется
    // узор с номером кадра и указатель, который пересекает границы.
    constexpr UINT w = 160, h = 90;
    D3D11_TEXTURE2D_DESC desc{};
    desc.Width = w;
    desc.Height = h;
    desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
    desc.Format = format;
    desc.BindFlags = D3D11_BIND_SHADER_RESOURCE;
    ComPtr<ID3D11Texture2D> source, spare;
    if (FAILED(device->CreateTexture2D(&desc, nullptr, &source))) return 12;
    if (FAILED(device->CreateTexture2D(&desc, nullptr, &spare))) return 12;
    clipsy::VideoPass pass(source.Get());
    ComPtr<ID3D11Texture2D> encoder[6];
    desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
    desc.BindFlags |= D3D11_BIND_RENDER_TARGET;
    for (auto& slot : encoder)
        if (FAILED(device->CreateTexture2D(&desc, nullptr, &slot))) return 22;
    desc.BindFlags = 0;
    desc.Usage = D3D11_USAGE_STAGING;
    desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
    ComPtr<ID3D11Texture2D> staging;
    if (FAILED(device->CreateTexture2D(&desc, nullptr, &staging))) return 13;
    std::vector<UINT> pixels(w * h);
    auto upload = [&] {
        auto data = pixels;
        // Эталон CPU и выход кодировщика всегда BGRA. Меняем только вход.
        if (format == DXGI_FORMAT_R8G8B8A8_UNORM) {
            for (auto& p : data) p = (p & 0xff00ff00u) | ((p & 255u) << 16) | ((p >> 16) & 255u);
        }
        context->UpdateSubresource(source.Get(), 0, nullptr, data.data(), w * 4, 0);
    };
    UINT colors[]{ 0xff123456, 0x80002244, 0, 0xff000000, 0x00112233, 0xff000101, 0xfffafafa, 0x00000000 };
    BYTE mono[]{ 0x30, 0x60, 0x50, 0xe0 };
    ClipsyVideoFrame cursor{};
    for (UINT i = 0; i < 360; ++i) {
        // У части кадров движется только указатель. Переход на другую форму
        // тоже может совпасть с неподвижным фоном.
        const UINT imageId = (i + 1) / 3 + 1;
        for (UINT p = 0; p < w * h; ++p) pixels[p] = 0xff000000 | ((p * 17 + imageId * 131) & 0xffffff);
        if (!i || (i + 1) % 3 == 0) {
            // WGC leases can rotate to a different texture at the same dimensions.
            if (i) {
                source.Swap(spare);
                pass.setSource(source.Get());
            }
            upload();
        }
        cursor.position = { LONG(i % (w + 6)) - 3, LONG(i % (h + 2)) - 1 };
        cursor.pixels = reinterpret_cast<BYTE*>(colors);
        cursor.shape = { DXGI_OUTDUPL_POINTER_SHAPE_TYPE_COLOR, 4, 2, 16, {} };
        if (i >= 120 && i < 240) {
            cursor.pixels = mono;
            cursor.shape = { DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MONOCHROME, 4, 4, 1, {} };
        } else if (i >= 240) {
            cursor.shape.Type = DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MASKED_COLOR;
            colors[1] = 0xff002244;
        }
        auto image = pass.draw({0, 0, w, h}, w, h, &cursor, i / 120 + 1, imageId);
        if (pass.draw({0, 0, w, h}, w, h, &cursor, i / 120 + 1, imageId) != image) return 21;
        auto slot = encoder[i % 6].Get();
        if (pass.draw({0, 0, w, h}, w, h, &cursor, i / 120 + 1, imageId, slot) != slot) return 23;
        clipsy::drawCursor(pixels.data(), w, h, cursor.position.x, cursor.position.y, cursor.shape, cursor.pixels);
        for (auto actual : {image, slot}) {
            context->CopyResource(staging.Get(), actual);
            D3D11_MAPPED_SUBRESOURCE map{};
            if (FAILED(context->Map(staging.Get(), 0, D3D11_MAP_READ, 0, &map))) return 14;
            UINT errors = 0;
            for (UINT y = 0; y < h; ++y) {
                auto row = reinterpret_cast<UINT*>(static_cast<BYTE*>(map.pData) + y * map.RowPitch);
                for (UINT x = 0; x < w; ++x) {
                    if (row[x] == pixels[y * w + x]) continue;
                    if (!errors++) std::printf("Synthetic pixel (%u, %u) GPU=%08x CPU=%08x\n",
                        x, y, row[x], pixels[y * w + x]);
                }
            }
            context->Unmap(staging.Get(), 0);
            if (errors) { std::printf("Video frame %u, different pixels %u\n", i, errors); return 15; }
        }
    }
    const RECT crop{ 15, 12, 143, 84 };
    std::fill(pixels.begin(), pixels.end(), 0xffff0000u);
    for (LONG y = crop.top; y < crop.bottom; ++y)
        std::fill_n(pixels.data() + y * w + crop.left, crop.right - crop.left, 0xff123456u);
    upload();
    for (UINT scale : {1, 4}) {
        desc.Width = 64 * scale;
        desc.Height = 36 * scale;
        if (FAILED(device->CreateTexture2D(&desc, nullptr, staging.ReleaseAndGetAddressOf()))) return 16;
        auto image = pass.draw(crop, desc.Width, desc.Height, nullptr, 0, 400);
        context->CopyResource(staging.Get(), image);
        D3D11_MAPPED_SUBRESOURCE map{};
        if (FAILED(context->Map(staging.Get(), 0, D3D11_MAP_READ, 0, &map))) return 17;
        UINT errors = 0;
        for (UINT y = 0; y < desc.Height; ++y) {
            auto row = reinterpret_cast<UINT*>(static_cast<BYTE*>(map.pData) + y * map.RowPitch);
            for (UINT x = 0; x < desc.Width; ++x)
                if (row[x] != 0xff123456u) ++errors;
        }
        context->Unmap(staging.Get(), 0);
        if (errors) return 18;
    }
    std::printf("%s: 360 video frames, all cursor types and isolated crops passed\n",
        format == DXGI_FORMAT_B8G8R8A8_UNORM ? "BGRA" : "RGBA");
    return 0;
}

static int run(D3D_DRIVER_TYPE type) {
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    if (FAILED(D3D11CreateDevice(nullptr, type, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT, nullptr, 0,
        D3D11_SDK_VERSION, &device, nullptr, &context))) return 1;
    const UINT w = 1291, h = 723;
    clipsy::TileMap tiles;
    if (!tiles.create(device.Get(), w, h)) return 2;
    D3D11_TEXTURE2D_DESC desc{};
    desc.Width = w;
    desc.Height = h;
    desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
    desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
    ComPtr<ID3D11Texture2D> image;
    if (FAILED(device->CreateTexture2D(&desc, nullptr, &image))) return 3;
    desc.Usage = D3D11_USAGE_STAGING;
    desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ | D3D11_CPU_ACCESS_WRITE;
    ComPtr<ID3D11Texture2D> cache;
    if (FAILED(device->CreateTexture2D(&desc, nullptr, &cache))) return 3;

    // Сверяем восстановленное изображение целиком после каждого перехода.
    std::vector<UINT> frame(w * h, 0x12345678u), restored(w * h);
    RECT rects[512];
    UINT count = 0;
    auto update = [&](bool compare, UINT capacity = 512) {
        context->UpdateSubresource(image.Get(), 0, nullptr, frame.data(), w * 4, 0);
        bool partial = tiles.update(context.Get(), image.Get(), cache.Get(), compare, rects, capacity, count);
        if (!partial) {
            context->CopyResource(cache.Get(), image.Get());
            restored = frame;
        }
        else {
            if (count > capacity) return -1;
            D3D11_MAPPED_SUBRESOURCE map{};
            if (FAILED(context->Map(cache.Get(), 0, D3D11_MAP_READ, 0, &map))) return -4;
            bool valid = true;
            for (UINT i = 0; i < count; ++i) {
                auto r = rects[i];
                if (r.left < 0 || r.top < 0 || r.left >= r.right || r.top >= r.bottom ||
                    r.right > LONG(w) || r.bottom > LONG(h)) { valid = false; break; }
                for (LONG y = r.top; y < r.bottom; ++y) {
                    auto row = reinterpret_cast<UINT*>(static_cast<BYTE*>(map.pData) + y * map.RowPitch);
                    for (LONG x = r.left; x < r.right; ++x) restored[y * w + x] = row[x];
                }
            }
            context->Unmap(cache.Get(), 0);
            if (!valid) return -2;
        }
        for (size_t i = 0; i < frame.size(); ++i)
            if (((restored[i] ^ frame[i]) & 0x00ffffff) != 0) return -3;
        return partial ? 1 : 0;
    };
    if (update(true) != 0) return 4;
    frame[0] ^= 0xff000000u;
    if (update(true) != 1 || count) return 5;
    for (unsigned i : { 0u, 15u, 16u, w - 1, 15 * w + 15, 16 * w + 16, (h - 1) * w, w * h - 1 })
        frame[i] ^= 0x00010101u;
    if (update(true) != 1 || !count) return 6;
    if (update(true) != 1 || count) return 7;
    // Переход через границу короткой передачи и обратно, включая вторую часть карты.
    for (UINT changed : { 128u, 129u, 512u, 1u, 511u }) {
        for (UINT i = 0; i < changed; ++i) frame[(i / 80) * 16 * w + (i % 80) * 16] ^= 0x00010000u;
        if (update(true) != 1 || count != changed) return 20;
    }
    for (auto& p : frame) p ^= 0x00ffffffu;
    if (update(true) != 0) return 8;
    for (unsigned i = 0; i < 8; ++i) {
        frame[i * 1547] ^= 0x00010000u;
        if (update(true) < 0) return 9;
    }
    frame[777] ^= 1;
    if (update(false) != 0 || update(true) != 1 || count) return 10;
    frame[11] ^= 1;
    frame.back() ^= 1;
    if (update(true, 1) != 0) return 11;
    int result = video(device.Get(), context.Get(), DXGI_FORMAT_B8G8R8A8_UNORM);
    if (result) return result;
    return video(device.Get(), context.Get(), DXGI_FORMAT_R8G8B8A8_UNORM);
}

int main(int argc, char**) {
    int code;
    try { code = run(argc > 1 ? D3D_DRIVER_TYPE_HARDWARE : D3D_DRIVER_TYPE_WARP); }
    catch (HRESULT hr) { std::printf("Video error 0x%08lx\n", hr); return 19; }
    if (code) std::printf("Capture test failed, step %d\n", code);
    else std::puts("Tile reconstruction tests passed");
    return code;
}
