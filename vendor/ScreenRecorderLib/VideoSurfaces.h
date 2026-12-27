#pragma once
#include <atlbase.h>
#include <d3d11.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mftransform.h>
#include <mferror.h>

// Владелец текстуры – семпл Media Foundation. Аллокатор возвращает его
// в пул, когда асинхронный потребитель отпустит последнюю ссылку.
// По одному только номеру кадра момент повторного использования неизвестен.
class VideoSurfaces final {
    CComPtr<IMFVideoSampleAllocatorEx> allocator;
    CComPtr<IMFSample> pending;
    CComPtr<ID3D11Texture2D> texture;
    UINT width = 0, height = 0;

    HRESULT GetSurface() {
        CComPtr<IMFMediaBuffer> buffer;
        RETURN_ON_BAD_HR(pending->GetBufferByIndex(0, &buffer));
        CComQIPtr<IMFDXGIBuffer> surface(buffer);
        CComQIPtr<IMF2DBuffer> plane(buffer);
        if (!surface || !plane) return E_NOINTERFACE;
        DWORD length = 0;
        RETURN_ON_BAD_HR(plane->GetContiguousLength(&length));
        RETURN_ON_BAD_HR(buffer->SetCurrentLength(length));
        RETURN_ON_BAD_HR(surface->GetResource(IID_PPV_ARGS(&texture)));
        D3D11_TEXTURE2D_DESC desc{};
        texture->GetDesc(&desc);
        if (desc.Width != width || desc.Height != height || desc.Format != DXGI_FORMAT_B8G8R8A8_UNORM ||
            desc.SampleDesc.Count != 1 || desc.MipLevels != 1 || desc.ArraySize != 1 ||
            !(desc.BindFlags & D3D11_BIND_RENDER_TARGET)) return E_INVALIDARG;
        return S_OK;
    }

public:
    void Reset() {
        texture.Release();
        pending.Release();
        allocator.Release();
        width = height = 0;
    }

    HRESULT Open(IMFDXGIDeviceManager* manager, IMFMediaType* type, UINT w, UINT h) {
        Reset();
        CComPtr<IMFAttributes> attributes;
        RETURN_ON_BAD_HR(MFCreateAttributes(&attributes, 2));
        RETURN_ON_BAD_HR(attributes->SetUINT32(MF_SA_D3D11_USAGE, D3D11_USAGE_DEFAULT));
        RETURN_ON_BAD_HR(attributes->SetUINT32(MF_SA_D3D11_BINDFLAGS,
            D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE));
        CComPtr<IMFVideoSampleAllocatorEx> pool;
        RETURN_ON_BAD_HR(MFCreateVideoSampleAllocatorEx(IID_PPV_ARGS(&pool)));
        RETURN_ON_BAD_HR(pool->SetDirectXManager(manager));
        // Расширяемся только при очереди у кодировщика. Для 4K важно не выделять
        // весь запас поверхностей сразу при нажатии кнопки записи.
        RETURN_ON_BAD_HR(pool->InitializeSampleAllocatorEx(2, 8, attributes, type));
        allocator = pool;
        width = w;
        height = h;
        return S_OK;
    }

    ID3D11Texture2D* Acquire(UINT w, UINT h) {
        if (!allocator || w != width || h != height) return nullptr;
        if (pending) return texture;
        HRESULT hr = allocator->AllocateSample(&pending);
        if (hr == MF_E_SAMPLEALLOCATOR_EMPTY) return nullptr;
        if (SUCCEEDED(hr)) hr = GetSurface();
        if (FAILED(hr)) {
            LOG_WARN(L"Display pool unavailable 0x%08x, using private frame copies", hr);
            Reset();
        }
        return texture;
    }

    IMFSample* Take() {
        texture.Release();
        return pending.Detach();
    }
};
