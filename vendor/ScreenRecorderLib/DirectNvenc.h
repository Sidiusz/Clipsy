#pragma once
#include "nvEncodeAPI.h"

// NVENC owns each mapped D3D11 texture until its output event fires. Keep all
// calls on the capture thread; the hardware works ahead by up to six frames.
class DirectNvenc final {
    struct Slot {
        CComPtr<ID3D11Texture2D> texture;
        NV_ENC_REGISTERED_PTR registered = nullptr;
        NV_ENC_INPUT_PTR mapped = nullptr;
        NV_ENC_OUTPUT_PTR output = nullptr;
        NV_ENC_EVENT_PARAMS event{};
        HANDLE ready = nullptr;
    };
    static constexpr unsigned capacity = 6;
    Slot slots[capacity];
    HMODULE library = nullptr;
    NV_ENCODE_API_FUNCTION_LIST api{};
    void* session = nullptr;
    CComPtr<ID3D11DeviceContext> context;
    UINT width = 0, height = 0, fps = 0;
    INT64 submitted = 0, completed = 0, duplicates = 0, skipped = 0;
    bool initialized = false;

    HRESULT Check(NVENCSTATUS status, int line) {
        if (status == NV_ENC_SUCCESS) return S_OK;
        LOG_WARN(L"Direct NVENC status %d at line %d", int(status), line);
        return E_FAIL;
    }
    INT64 Time(INT64 index) const { return index * 10000000 / fps; }

    HRESULT Receive(IMFSinkWriter* writer, DWORD stream) {
        auto& slot = slots[completed % capacity];
        if (WaitForSingleObject(slot.ready, 5000) != WAIT_OBJECT_0) return HRESULT_FROM_WIN32(ERROR_TIMEOUT);
        NV_ENC_LOCK_BITSTREAM bits{};
        bits.version = NV_ENC_LOCK_BITSTREAM_VER;
        bits.outputBitstream = slot.output;
        RETURN_ON_BAD_HR(Check(api.nvEncLockBitstream(session, &bits), __LINE__));
        CComPtr<IMFMediaBuffer> buffer;
        HRESULT hr = MFCreateMemoryBuffer(bits.bitstreamSizeInBytes, &buffer);
        BYTE* dst = nullptr;
        if (SUCCEEDED(hr)) hr = buffer->Lock(&dst, nullptr, nullptr);
        if (SUCCEEDED(hr)) {
            memcpy(dst, bits.bitstreamBufferPtr, bits.bitstreamSizeInBytes);
            hr = buffer->Unlock();
        }
        RETURN_ON_BAD_HR(Check(api.nvEncUnlockBitstream(session, slot.output), __LINE__));
        RETURN_ON_BAD_HR(Check(api.nvEncUnmapInputResource(session, slot.mapped), __LINE__));
        slot.mapped = nullptr;
        const auto index = completed++;
        RETURN_ON_BAD_HR(hr);
        RETURN_ON_BAD_HR(buffer->SetCurrentLength(bits.bitstreamSizeInBytes));
        CComPtr<IMFSample> sample;
        RETURN_ON_BAD_HR(MFCreateSample(&sample));
        RETURN_ON_BAD_HR(sample->AddBuffer(buffer));
        RETURN_ON_BAD_HR(sample->SetSampleTime(Time(index)));
        RETURN_ON_BAD_HR(sample->SetSampleDuration(Time(index + 1) - Time(index)));
        if (bits.pictureType == NV_ENC_PIC_TYPE_IDR) {
            RETURN_ON_BAD_HR(sample->SetUINT32(MFSampleExtension_CleanPoint, TRUE));
        }
        return writer->WriteSample(stream, sample);
    }
public:
    ~DirectNvenc() {
        if (session) {
            for (auto& s : slots) {
                if (s.mapped) api.nvEncUnmapInputResource(session, s.mapped);
                if (s.registered) api.nvEncUnregisterResource(session, s.registered);
                if (s.output) api.nvEncDestroyBitstreamBuffer(session, s.output);
                if (s.event.completionEvent) api.nvEncUnregisterAsyncEvent(session, &s.event);
                if (s.ready) CloseHandle(s.ready);
            }
            api.nvEncDestroyEncoder(session);
        }
        if (library) FreeLibrary(library);
    }
    HRESULT Open(ID3D11Device* device, UINT w, UINT h, UINT rate, UINT bitrate, IMFMediaType* type) {
        if (!rate || !w || !h) return E_INVALIDARG;
        GUID subtype{};
        RETURN_ON_BAD_HR(type->GetGUID(MF_MT_SUBTYPE, &subtype));
        const bool hevc = subtype == MFVideoFormat_HEVC;
        if (!hevc && subtype != MFVideoFormat_H264) return MF_E_INVALIDMEDIATYPE;
        width = w; height = h; fps = rate;
        device->GetImmediateContext(&context);
        library = LoadLibraryExW(L"nvEncodeAPI64.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
        if (!library) return HRESULT_FROM_WIN32(GetLastError());
        auto create = reinterpret_cast<decltype(&NvEncodeAPICreateInstance)>(GetProcAddress(library, "NvEncodeAPICreateInstance"));
        if (!create) return E_NOINTERFACE;
        api.version = NV_ENCODE_API_FUNCTION_LIST_VER;
        RETURN_ON_BAD_HR(Check(create(&api), __LINE__));
        NV_ENC_OPEN_ENCODE_SESSION_EX_PARAMS open{};
        open.version = NV_ENC_OPEN_ENCODE_SESSION_EX_PARAMS_VER;
        open.apiVersion = NVENCAPI_VERSION;
        open.deviceType = NV_ENC_DEVICE_TYPE_DIRECTX;
        open.device = device;
        RETURN_ON_BAD_HR(Check(api.nvEncOpenEncodeSessionEx(&open, &session), __LINE__));
        NV_ENC_INITIALIZE_PARAMS init{};
        init.version = NV_ENC_INITIALIZE_PARAMS_VER;
        init.encodeGUID = hevc ? NV_ENC_CODEC_HEVC_GUID : NV_ENC_CODEC_H264_GUID;
        init.presetGUID = NV_ENC_PRESET_P4_GUID;
        init.tuningInfo = NV_ENC_TUNING_INFO_LOW_LATENCY;
        init.encodeWidth = init.darWidth = w;
        init.encodeHeight = init.darHeight = h;
        init.frameRateNum = fps;
        init.frameRateDen = 1;
        init.enableEncodeAsync = init.enablePTD = 1;
        NV_ENC_PRESET_CONFIG preset{};
        preset.version = NV_ENC_PRESET_CONFIG_VER;
        preset.presetCfg.version = NV_ENC_CONFIG_VER;
        RETURN_ON_BAD_HR(Check(api.nvEncGetEncodePresetConfigEx(session, init.encodeGUID, init.presetGUID, init.tuningInfo, &preset), __LINE__));
        auto& config = preset.presetCfg;
        init.encodeConfig = &config;
        config.profileGUID = hevc ? NV_ENC_HEVC_PROFILE_MAIN_GUID : NV_ENC_H264_PROFILE_HIGH_GUID;
        config.gopLength = fps * 2;
        config.frameIntervalP = 1;
        auto& rc = config.rcParams;
        rc.rateControlMode = NV_ENC_PARAMS_RC_CBR;
        rc.averageBitRate = rc.maxBitRate = bitrate;
        rc.enableLookahead = rc.lookaheadDepth = 0;
        rc.zeroReorderDelay = 1;
        rc.multiPass = NV_ENC_MULTI_PASS_DISABLED;
        auto& codec = config.encodeCodecConfig;
        if (hevc) {
            codec.hevcConfig.idrPeriod = config.gopLength;
            codec.hevcConfig.chromaFormatIDC = 1;
            codec.hevcConfig.repeatSPSPPS = 1;
        } else {
            codec.h264Config.idrPeriod = config.gopLength;
            codec.h264Config.repeatSPSPPS = 1;
        }
        auto& vui = hevc ? codec.hevcConfig.hevcVUIParameters : codec.h264Config.h264VUIParameters;
        vui.videoSignalTypePresentFlag = vui.colourDescriptionPresentFlag = 1;
        vui.colourPrimaries = NV_ENC_VUI_COLOR_PRIMARIES_BT709;
        vui.transferCharacteristics = NV_ENC_VUI_TRANSFER_CHARACTERISTIC_BT709;
        vui.colourMatrix = NV_ENC_VUI_MATRIX_COEFFS_BT709;
        RETURN_ON_BAD_HR(Check(api.nvEncInitializeEncoder(session, &init), __LINE__));
        for (auto& s : slots) {
            D3D11_TEXTURE2D_DESC desc{};
            desc.Width = w; desc.Height = h;
            desc.ArraySize = desc.MipLevels = desc.SampleDesc.Count = 1;
            desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
            desc.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
            RETURN_ON_BAD_HR(device->CreateTexture2D(&desc, nullptr, &s.texture));
            NV_ENC_REGISTER_RESOURCE reg{};
            reg.version = NV_ENC_REGISTER_RESOURCE_VER;
            reg.resourceType = NV_ENC_INPUT_RESOURCE_TYPE_DIRECTX;
            reg.resourceToRegister = s.texture.p;
            reg.width = w; reg.height = h;
            reg.bufferFormat = NV_ENC_BUFFER_FORMAT_ARGB;
            RETURN_ON_BAD_HR(Check(api.nvEncRegisterResource(session, &reg), __LINE__));
            s.registered = reg.registeredResource;
            NV_ENC_CREATE_BITSTREAM_BUFFER out{};
            out.version = NV_ENC_CREATE_BITSTREAM_BUFFER_VER;
            RETURN_ON_BAD_HR(Check(api.nvEncCreateBitstreamBuffer(session, &out), __LINE__));
            s.output = out.bitstreamBuffer;
            s.ready = CreateEventW(nullptr, FALSE, FALSE, nullptr);
            if (!s.ready) return HRESULT_FROM_WIN32(GetLastError());
            NV_ENC_EVENT_PARAMS event{};
            event.version = NV_ENC_EVENT_PARAMS_VER;
            event.completionEvent = s.ready;
            RETURN_ON_BAD_HR(Check(api.nvEncRegisterAsyncEvent(session, &event), __LINE__));
            s.event = event;
        }
        BYTE header[4096]{};
        uint32_t length = 0;
        NV_ENC_SEQUENCE_PARAM_PAYLOAD seq{};
        seq.version = NV_ENC_SEQUENCE_PARAM_PAYLOAD_VER;
        seq.spsppsBuffer = header;
        seq.inBufferSize = sizeof(header);
        seq.outSPSPPSPayloadSize = &length;
        RETURN_ON_BAD_HR(Check(api.nvEncGetSequenceParams(session, &seq), __LINE__));
        RETURN_ON_BAD_HR(type->SetBlob(MF_MT_MPEG_SEQUENCE_HEADER, header, length));
        initialized = true;
        LOG_INFO(L"Direct NVENC %ls P4 CBR %u bps, %ux%u @ %u, six async textures", hevc ? L"H265" : L"H264", bitrate, w, h, fps);
        return S_OK;
    }
    HRESULT Write(IMFSinkWriter* writer, DWORD stream, ID3D11Texture2D* frame, INT64 end, VideoBadge* badge) {
        D3D11_TEXTURE2D_DESC desc{};
        frame->GetDesc(&desc);
        if (desc.Width != width || desc.Height != height || desc.Format != DXGI_FORMAT_B8G8R8A8_UNORM) return E_INVALIDARG;
        const INT64 target = (end * fps + 5000000) / 10000000;
        if (target <= submitted) ++skipped;
        if (target > submitted + 1) duplicates += target - submitted - 1;
        while (submitted < target) {
            if (submitted - completed == capacity) {
                RETURN_ON_BAD_HR(Receive(writer, stream));
            }
            auto& slot = slots[submitted % capacity];
            context->CopyResource(slot.texture, frame);
            if (badge) badge->Draw(slot.texture);
            NV_ENC_MAP_INPUT_RESOURCE map{};
            map.version = NV_ENC_MAP_INPUT_RESOURCE_VER;
            map.registeredResource = slot.registered;
            RETURN_ON_BAD_HR(Check(api.nvEncMapInputResource(session, &map), __LINE__));
            slot.mapped = map.mappedResource;
            NV_ENC_PIC_PARAMS pic{};
            pic.version = NV_ENC_PIC_PARAMS_VER;
            pic.inputWidth = width; pic.inputHeight = height;
            pic.inputBuffer = slot.mapped;
            pic.bufferFmt = map.mappedBufferFmt;
            pic.pictureStruct = NV_ENC_PIC_STRUCT_FRAME;
            pic.outputBitstream = slot.output;
            pic.completionEvent = slot.ready;
            pic.inputTimeStamp = Time(submitted);
            pic.inputDuration = Time(submitted + 1) - Time(submitted);
            RETURN_ON_BAD_HR(Check(api.nvEncEncodePicture(session, &pic), __LINE__));
            ++submitted;
        }
        return S_OK;
    }
    HRESULT Finish(IMFSinkWriter* writer, DWORD stream) {
        if (!initialized) return S_OK;
        // No B frames or lookahead: every submitted picture has its own
        // completion event. Drain before reusing a registered event for EOS.
        while (completed < submitted) {
            RETURN_ON_BAD_HR(Receive(writer, stream));
        }
        NV_ENC_PIC_PARAMS eos{};
        eos.version = NV_ENC_PIC_PARAMS_VER;
        eos.encodePicFlags = NV_ENC_PIC_FLAG_EOS;
        eos.completionEvent = slots[0].ready;
        RETURN_ON_BAD_HR(Check(api.nvEncEncodePicture(session, &eos), __LINE__));
        if (WaitForSingleObject(slots[0].ready, 5000) != WAIT_OBJECT_0) return HRESULT_FROM_WIN32(ERROR_TIMEOUT);
        LOG_INFO(L"Direct NVENC: %lld encoded, %lld CFR repeats, %lld skipped", completed, duplicates, skipped);
        return S_OK;
    }
};
