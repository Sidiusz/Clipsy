#pragma once
#include <d3d11.h>
#include <wrl/client.h>
#include <cstring>
#include <vector>
#include "ClipsyCapture.h"
#include "VideoVS.h"
#include "VideoPS.h"

namespace clipsy {
// Один проход для обрезки, наложения указателя и масштаба. Вызывается
// на устройстве рекордера. Результат остаётся в памяти GPU до следующего кадра.
class VideoPass {
    template<typename T> using Ptr = Microsoft::WRL::ComPtr<T>;
    struct Layout {
        POINT origin, size, cursor, shape;
        UINT width, height, mask, reserved;
    };
    static_assert(sizeof(Layout) == 48);
    Ptr<ID3D11Device> device;
    Ptr<ID3D11DeviceContext> context;
    Ptr<ID3D11VertexShader> vs;
    Ptr<ID3D11PixelShader> ps;
    Ptr<ID3D11SamplerState> sampler;
    Ptr<ID3D11Buffer> params;
    Ptr<ID3D11ShaderResourceView> background, pointer;
    Ptr<ID3D11Texture2D> result;
    Ptr<ID3D11RenderTargetView> target;
    UINT width = 0, height = 0;
    uint64_t uploaded = 0;
    Layout rendered{}, parameters{};
    uint64_t renderedImage = 0, renderedCursor = 0;

    static void require(HRESULT hr) {
        if (FAILED(hr)) throw hr;
    }

    void resize(UINT w, UINT h) {
        if (target && width == w && height == h) return;
        renderedImage = 0;
        target.Reset();
        result.Reset();
        D3D11_TEXTURE2D_DESC desc{};
        desc.Width = w;
        desc.Height = h;
        desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
        desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        desc.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
        require(device->CreateTexture2D(&desc, nullptr, &result));
        require(device->CreateRenderTargetView(result.Get(), nullptr, &target));
        width = w;
        height = h;
    }

    void updatePointer(const ClipsyVideoFrame& frame, uint64_t version, Layout& layout) {
        const auto& s = frame.shape;
        const bool mono = s.Type == DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MONOCHROME;
        const UINT rows = mono ? s.Height / 2 : s.Height;
        layout.cursor = frame.position;
        layout.shape = { LONG(s.Width), LONG(rows) };
        layout.mask = s.Type != DXGI_OUTDUPL_POINTER_SHAPE_TYPE_COLOR;
        if (pointer && uploaded == version) return;
        std::vector<uint32_t> expanded;
        D3D11_SUBRESOURCE_DATA data{ frame.pixels, s.Pitch, 0 };
        if (mono) {
            // Приводим две однобитные маски к тому же формату, что MASKED_COLOR.
            expanded.resize(size_t(s.Width) * rows);
            for (UINT y = 0; y < rows; ++y) {
                for (UINT x = 0; x < s.Width; ++x) {
                    const BYTE bit = BYTE(0x80 >> (x % 8));
                    auto column = frame.pixels + size_t(y) * s.Pitch + x / 8;
                    expanded[size_t(y) * s.Width + x] =
                        ((*column & bit) ? 0xff000000u : 0u) |
                        ((column[size_t(rows) * s.Pitch] & bit) ? 0x00ffffffu : 0u);
                }
            }
            data = { expanded.data(), s.Width * 4, 0 };
        }
        D3D11_TEXTURE2D_DESC desc{};
        desc.Width = s.Width;
        desc.Height = rows;
        desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
        desc.Format = DXGI_FORMAT_R32_UINT;
        desc.Usage = D3D11_USAGE_IMMUTABLE;
        desc.BindFlags = D3D11_BIND_SHADER_RESOURCE;
        Ptr<ID3D11Texture2D> texture;
        require(device->CreateTexture2D(&desc, &data, &texture));
        require(device->CreateShaderResourceView(texture.Get(), nullptr, pointer.ReleaseAndGetAddressOf()));
        uploaded = version;
    }

public:
    void setSource(ID3D11Texture2D* input) {
        require(device->CreateShaderResourceView(input, nullptr, background.ReleaseAndGetAddressOf()));
    }

    explicit VideoPass(ID3D11Texture2D* input) {
        input->GetDevice(&device);
        device->GetImmediateContext(&context);
        setSource(input);
        require(device->CreateVertexShader(g_VideoVS, sizeof g_VideoVS, nullptr, &vs));
        require(device->CreatePixelShader(g_VideoPS, sizeof g_VideoPS, nullptr, &ps));
        D3D11_SAMPLER_DESC desc{};
        desc.Filter = D3D11_FILTER_MIN_MAG_MIP_LINEAR;
        desc.AddressU = desc.AddressV = desc.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP;
        desc.ComparisonFunc = D3D11_COMPARISON_NEVER;
        require(device->CreateSamplerState(&desc, &sampler));
        D3D11_BUFFER_DESC buffer{};
        buffer.ByteWidth = sizeof(Layout);
        buffer.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
        require(device->CreateBuffer(&buffer, nullptr, &params));
    }

    ID3D11Texture2D* draw(RECT area, UINT w, UINT h, const ClipsyVideoFrame* cursor,
        uint64_t version, uint64_t image, ID3D11Texture2D* destination = nullptr) {
        Ptr<ID3D11RenderTargetView> external;
        if (destination) {
            D3D11_TEXTURE2D_DESC desc{};
            destination->GetDesc(&desc);
            Ptr<ID3D11Device> owner;
            destination->GetDevice(&owner);
            if (owner.Get() != device.Get() || desc.Width != w || desc.Height != h ||
                desc.Format != DXGI_FORMAT_B8G8R8A8_UNORM || desc.ArraySize != 1 ||
                desc.MipLevels != 1 || desc.SampleDesc.Count != 1 ||
                !(desc.BindFlags & D3D11_BIND_RENDER_TARGET)) throw E_INVALIDARG;
            require(device->CreateRenderTargetView(destination, nullptr, &external));
        } else {
            resize(w, h);
        }
        Layout layout{ {area.left, area.top}, {area.right - area.left, area.bottom - area.top}, {}, {}, w, h, 0, 0 };
        if (cursor) updatePointer(*cursor, version, layout);
        // На паузе в игре кодировщику нужны повторы для постоянного FPS.
        // Проверка DXGI уже выполнена. Движение, смена курсора или области требуют нового прохода.
        // Содержимое буфера кодировщика меняет и оверлей. Только собственный
        // результат можно вернуть повторно без отрисовки.
        if (!destination && image && image == renderedImage && (!cursor || version == renderedCursor) &&
            std::memcmp(&rendered, &layout, sizeof layout) == 0) return result.Get();
        if (std::memcmp(&parameters, &layout, sizeof layout) != 0) {
            context->UpdateSubresource(params.Get(), 0, nullptr, &layout, 0, 0);
            parameters = layout;
        }
        D3D11_VIEWPORT vp{ 0, 0, float(w), float(h), 0, 1 };
        D3D11_VIEWPORT saved[D3D11_VIEWPORT_AND_SCISSORRECT_OBJECT_COUNT_PER_PIPELINE]{};
        UINT count = ARRAYSIZE(saved);
        context->RSGetViewports(&count, saved);
        Ptr<ID3D11InputLayout> input;
        context->IAGetInputLayout(&input);
        context->IASetInputLayout(nullptr);
        context->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        context->RSSetViewports(1, &vp);
        context->OMSetBlendState(nullptr, nullptr, 0xffffffffu);
        auto output = destination ? external.Get() : target.Get();
        context->OMSetRenderTargets(1, &output, nullptr);
        context->VSSetShader(vs.Get(), nullptr, 0);
        context->PSSetShader(ps.Get(), nullptr, 0);
        context->PSSetSamplers(0, 1, sampler.GetAddressOf());
        context->PSSetConstantBuffers(0, 1, params.GetAddressOf());
        ID3D11ShaderResourceView* resources[]{ background.Get(), cursor ? pointer.Get() : nullptr };
        context->PSSetShaderResources(0, 2, resources);
        context->Draw(3, 0);
        resources[0] = resources[1] = nullptr;
        context->PSSetShaderResources(0, 2, resources);
        context->OMSetRenderTargets(0, nullptr, nullptr);
        context->RSSetViewports(count, saved);
        context->IASetInputLayout(input.Get());
        if (destination) return destination;
        rendered = layout;
        renderedCursor = version;
        renderedImage = image;
        return result.Get();
    }
};
}
