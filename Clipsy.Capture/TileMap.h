#pragma once
#include <d3d11.h>
#include <wrl/client.h>
#include <algorithm>
#include <cstring>
#include "ChangedTiles.h"

namespace clipsy {
// Драйвер может пометить изменённым весь экран из-за маленькой анимации.
// Карта различий исключает чтение неизменённых пикселей через PCIe.
// Применяется только на выделенном устройстве для снимков.
class TileMap {
    template<typename T> using Ptr = Microsoft::WRL::ComPtr<T>;
    static constexpr UINT tile = 16;
    Ptr<ID3D11Texture2D> image[2], flags, staging;
    Ptr<ID3D11ShaderResourceView> view[2];
    Ptr<ID3D11UnorderedAccessView> result;
    Ptr<ID3D11ComputeShader> shader;
    UINT width, height, columns, rows, index = 0;
    bool initialized = false;
    UINT cooldown = 0;

    // Строка содержит координаты и BGRA одного блока. При переполнении
    // полностью обновим поверхность, не полагаясь на неполную выборку.
    static constexpr UINT slots = 512;
    static constexpr UINT shortBatch = 128;
    UINT batch = shortBatch;
    bool collect(ID3D11DeviceContext* context, ID3D11Texture2D* cache, const D3D11_MAPPED_SUBRESOURCE& map,
        RECT* rects, UINT capacity, UINT& count) const noexcept {
        count = *static_cast<const UINT*>(map.pData);
        if (count > slots || count > capacity) return false;
        if (!count) return true;
        D3D11_MAPPED_SUBRESOURCE snapshot{};
        if (FAILED(context->Map(cache, 0, D3D11_MAP_READ_WRITE, 0, &snapshot))) return false;
        bool valid = true;
        for (UINT i = 0; i < count; ++i) {
            auto row = reinterpret_cast<const UINT*>(static_cast<const BYTE*>(map.pData) + (i + 1) * map.RowPitch);
            const UINT x = (*row & 65535) * tile, y = (*row >> 16) * tile;
            if (x >= width || y >= height) { valid = false; break; }
            const UINT end = std::min(height, y + tile), right = std::min(width, x + tile);
            rects[i] = { LONG(x), LONG(y), LONG(right), LONG(end) };
            for (UINT j = y; j < end; ++j) {
                auto dst = static_cast<BYTE*>(snapshot.pData) + size_t(j) * snapshot.RowPitch + x * 4;
                std::memcpy(dst, row + 1 + (j - y) * tile, (right - x) * 4);
            }
        }
        context->Unmap(cache, 0);
        return valid;
    }

public:
    bool create(ID3D11Device* device, UINT w, UINT h) noexcept {
        if (device->GetFeatureLevel() < D3D_FEATURE_LEVEL_11_0 || w * h < 1280 * 720) return false;
        width = w;
        height = h;
        columns = (w + tile - 1) / tile;
        rows = (h + tile - 1) / tile;
        if (FAILED(device->CreateComputeShader(g_CompareTiles, sizeof g_CompareTiles, nullptr, &shader))) return false;

        D3D11_TEXTURE2D_DESC desc{};
        desc.Width = w;
        desc.Height = h;
        desc.ArraySize = desc.MipLevels = desc.SampleDesc.Count = 1;
        desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        desc.BindFlags = D3D11_BIND_SHADER_RESOURCE;
        for (unsigned i = 0; i < 2; ++i) {
            if (FAILED(device->CreateTexture2D(&desc, nullptr, &image[i])) ||
                FAILED(device->CreateShaderResourceView(image[i].Get(), nullptr, &view[i]))) return false;
        }
        desc.Width = 1 + tile * tile;
        desc.Height = slots + 1;
        desc.Format = DXGI_FORMAT_R32_UINT;
        desc.BindFlags = D3D11_BIND_UNORDERED_ACCESS;
        if (FAILED(device->CreateTexture2D(&desc, nullptr, &flags)) ||
            FAILED(device->CreateUnorderedAccessView(flags.Get(), nullptr, &result))) return false;
        desc.BindFlags = 0;
        desc.Usage = D3D11_USAGE_STAGING;
        desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        return SUCCEEDED(device->CreateTexture2D(&desc, nullptr, &staging));
    }

    bool update(ID3D11DeviceContext* context, ID3D11Texture2D* input, ID3D11Texture2D* cache, bool compare,
        RECT* regions, UINT capacity, UINT& count) noexcept {
        const UINT old = index;
        index ^= 1;
        context->CopyResource(image[index].Get(), input);
        if (!initialized) { initialized = true; return false; }
        // При постоянной смене всей сцены выгоднее сразу читать целый кадр.
        if (cooldown) { --cooldown; return false; }
        if (!compare) return false;
        ID3D11ShaderResourceView* sources[]{ view[old].Get(), view[index].Get() };
        context->CSSetShader(shader.Get(), nullptr, 0);
        context->CSSetShaderResources(0, 2, sources);
        const UINT zero[4]{};
        context->ClearUnorderedAccessViewUint(result.Get(), zero);
        context->CSSetUnorderedAccessViews(0, 1, result.GetAddressOf(), nullptr);
        context->Dispatch(columns, rows, 1);
        ID3D11UnorderedAccessView* empty = nullptr;
        context->CSSetUnorderedAccessViews(0, 1, &empty, nullptr);
        sources[0] = sources[1] = nullptr;
        context->CSSetShaderResources(0, 2, sources);
        // При мелких изменениях нет смысла передавать сотни пустых строк.
        // Счётчик в первой строке всегда охватывает весь экран.
        D3D11_BOX box{ 0, 0, 0, 1 + tile * tile, batch + 1, 1 };
        context->CopySubresourceRegion(staging.Get(), 0, 0, 0, 0, flags.Get(), 0, &box);
        D3D11_MAPPED_SUBRESOURCE map{};
        if (FAILED(context->Map(staging.Get(), 0, D3D11_MAP_READ, 0, &map))) return false;
        const UINT total = *static_cast<const UINT*>(map.pData);
        if (total > batch && total <= slots && total <= capacity) {
            context->Unmap(staging.Get(), 0);
            box.top = batch + 1;
            box.bottom = total + 1;
            context->CopySubresourceRegion(staging.Get(), 0, 0, box.top, 0, flags.Get(), 0, &box);
            if (FAILED(context->Map(staging.Get(), 0, D3D11_MAP_READ, 0, &map))) return false;
        }
        batch = total > shortBatch && total <= slots ? slots : shortBatch;
        const bool sparse = collect(context, cache, map, regions, capacity, count);
        context->Unmap(staging.Get(), 0);
        if (!sparse) cooldown = 3;
        return sparse;
    }
};
}
