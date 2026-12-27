#pragma once
#include <atlbase.h>
#include <atomic>
#include <d3d11.h>
#include <mfapi.h>
#include <mfidl.h>
#include <new>
#include "FramePacing.h"

// The system sample allocator can block the capture thread for hundreds of
// milliseconds under GPU contention. Keep our own render targets and return
// each one only when Media Foundation releases its tracked sample.
class VideoSurfaces final {
    struct Slot : IMFAsyncCallback {
        std::atomic<ULONG> refs{ 1 };

        HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** result) override {
            if (!result) return E_POINTER;
            *result = nullptr;
            if (iid != __uuidof(IUnknown) && iid != __uuidof(IMFAsyncCallback)) return E_NOINTERFACE;
            *result = static_cast<IMFAsyncCallback*>(this);
            AddRef();
            return S_OK;
        }
        ULONG STDMETHODCALLTYPE AddRef() override { return ++refs; }
        ULONG STDMETHODCALLTYPE Release() override {
            const ULONG count = --refs;
            if (!count) delete this;
            return count;
        }

        CComPtr<ID3D11Texture2D> texture;
        std::atomic<bool> busy{ false };

        HRESULT STDMETHODCALLTYPE GetParameters(DWORD*, DWORD*) override { return E_NOTIMPL; }
        HRESULT STDMETHODCALLTYPE Invoke(IMFAsyncResult*) override {
            // A late callback owns only this slot, never the recorder or its next session.
            busy.store(false, std::memory_order_release);
            return S_OK;
        }
    };

    CComPtr<Slot> slots[FramePacing::MaxVideoSurfaces];
    unsigned capacity = 0;
    CComPtr<ID3D11Device> device;
    CComPtr<IMFSample> pending;
    ID3D11Texture2D* target = nullptr;
    D3D11_TEXTURE2D_DESC desc{};

    unsigned overflow = 0;
    bool transient = false;

    // When MF still owns every slot, render into the new texture directly.
    // Its sample owns the buffer until the last asynchronous reader is done.
    HRESULT Prepare(Slot* slot) {
        CComPtr<ID3D11Texture2D> texture;
        if (slot) texture = slot->texture;
        if (!texture) {
            RETURN_ON_BAD_HR(device->CreateTexture2D(&desc, nullptr, &texture));
            if (slot) slot->texture = texture;
        }
        CComPtr<IMFMediaBuffer> buffer;
        RETURN_ON_BAD_HR(MFCreateDXGISurfaceBuffer(__uuidof(ID3D11Texture2D), texture, 0, FALSE, &buffer));
        RETURN_ON_BAD_HR(buffer->SetCurrentLength(desc.Width * desc.Height * 4));
        CComPtr<IMFSample> sample;
        if (slot) {
            CComPtr<IMFTrackedSample> tracked;
            RETURN_ON_BAD_HR(MFCreateTrackedSample(&tracked));
            RETURN_ON_BAD_HR(tracked->QueryInterface(IID_PPV_ARGS(&sample)));
            RETURN_ON_BAD_HR(sample->AddBuffer(buffer));
            RETURN_ON_BAD_HR(tracked->SetAllocator(slot, nullptr));
            slot->busy.store(true, std::memory_order_relaxed);
        } else {
            RETURN_ON_BAD_HR(MFCreateSample(&sample));
            RETURN_ON_BAD_HR(sample->AddBuffer(buffer));
            ++overflow;
        }
        transient = !slot;
        target = texture;
        pending.Attach(sample.Detach());
        return S_OK;
    }

public:
    bool UsedTransient() const { return device && transient; }

    void Reset() {
        if (overflow) LOG_INFO(L"Display MF overflow: %u direct allocations", overflow);
        overflow = 0;
        transient = false;
        target = nullptr;
        pending.Release();
        for (auto& slot : slots) slot.Release();
        device.Release();
    }

    HRESULT Open(ID3D11Device* owner, UINT w, UINT h, UINT fps) {
        Reset();
        capacity = FramePacing::SurfaceCount(w, h, fps);
        device = owner;
        desc.Width = w;
        desc.Height = h;
        desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
        desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        desc.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
        return Acquire(w, h) ? S_OK : E_FAIL;
    }

    ID3D11Texture2D* Acquire(UINT w, UINT h) {
        if (!device || w != desc.Width || h != desc.Height) return nullptr;
        if (pending) return target;
        for (unsigned i = 0; i < capacity; ++i) {
            auto& slot = slots[i];
            if (!slot) slot.Attach(new (std::nothrow) Slot());
            if (slot && slot->busy.load(std::memory_order_acquire)) continue;
            const HRESULT hr = slot ? Prepare(slot) : E_OUTOFMEMORY;
            if (FAILED(hr)) {
                LOG_WARN(L"Display pool unavailable 0x%08x, using private frame copies", hr);
                Reset();
            }
            return target;
        }
        if (capacity > 8 && SUCCEEDED(Prepare(nullptr))) return target;
        return nullptr;
    }

    IMFSample* Take() {
        target = nullptr;
        return pending.Detach();
    }
};
