#pragma once
#include "TextureManager.h"

// The producer publishes a small premultiplied BGRA image. The capture
// thread blends it only into the encoder's private copy, never a WGC surface.
class VideoBadge final {
    struct Image {
        std::vector<BYTE> data;
        UINT width, height, corner;
    };
    SRWLOCK gate = SRWLOCK_INIT;
    std::shared_ptr<Image> latest, uploaded;
    CComPtr<ID3D11Device> device;
    CComPtr<ID3D11DeviceContext> context;
    CComPtr<ID3D11Texture2D> texture;
    std::unique_ptr<TextureManager> painter;
    bool failed = false;

    HRESULT Blend(ID3D11Texture2D* frame, const std::shared_ptr<Image>& image) {
        CComPtr<ID3D11Device> current;
        frame->GetDevice(&current);
        if (device.p != current.p) {
            texture.Release();
            uploaded.reset();
            painter.reset();
            context.Release();
            device = current;
            device->GetImmediateContext(&context);
            painter = std::make_unique<TextureManager>();
            RETURN_ON_BAD_HR(painter->Initialize(context, device, true));
        }
        if (uploaded != image) {
            if (!uploaded || image->width != uploaded->width || image->height != uploaded->height) {
                texture.Release();
                RETURN_ON_BAD_HR(painter->CreateTextureFromBuffer(image->data.data(), image->width * 4,
                    image->width, image->height, &texture, 0, D3D11_BIND_SHADER_RESOURCE));
            } else {
                context->UpdateSubresource(texture, 0, nullptr, image->data.data(), image->width * 4, 0);
            }
            uploaded = image;
        }
        D3D11_TEXTURE2D_DESC desc{};
        frame->GetDesc(&desc);
        const LONG margin = min(16L, LONG(min(desc.Width, desc.Height) / 16));
        const double scale = min(1.0, min(double(desc.Width - 2 * margin) / image->width,
                                         double(desc.Height - 2 * margin) / image->height));
        const LONG w = max(1L, LONG(image->width * scale)), h = max(1L, LONG(image->height * scale));
        const LONG x = image->corner & 1 ? desc.Width - margin - w : margin;
        const LONG y = image->corner & 2 ? margin : desc.Height - margin - h;
        HRESULT hr = painter->DrawTexture(frame, texture, RECT{x,y,x+w,y+h});
        context->OMSetRenderTargets(0, nullptr, nullptr);
        context->OMSetBlendState(nullptr, nullptr, 0xffffffff);
        return hr;
    }
public:
    bool Active() {
        AcquireSRWLockShared(&gate);
        const bool active = latest != nullptr;
        ReleaseSRWLockShared(&gate);
        return active;
    }
    void Publish(const BYTE* data, UINT width, UINT height, UINT corner) {
        std::shared_ptr<Image> next;
        if (data) {
            next = std::make_shared<Image>();
            next->data.assign(data, data + width * height * 4);
            next->width = width;
            next->height = height;
            next->corner = corner;
        }
        AcquireSRWLockExclusive(&gate);
        latest.swap(next);
        ReleaseSRWLockExclusive(&gate);
    }
    void Draw(ID3D11Texture2D* frame) {
        if (failed) return;
        AcquireSRWLockShared(&gate);
        auto image = latest;
        ReleaseSRWLockShared(&gate);
        if (!image) {
            uploaded.reset();
            return;
        }
        const HRESULT hr = Blend(frame, image);
        if (FAILED(hr)) {
            LOG_WARN(L"Video overlay unavailable (0x%08x)", hr);
            failed = true;
        }
    }
};
