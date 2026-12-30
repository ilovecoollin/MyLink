// Optional Windows 10+ Media Foundation bridge. One transform per direction,
// used sequentially on MTA workers. No device or codec is installed.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <mfapi.h>
#include <mferror.h>
#include <mfidl.h>
#include <mftransform.h>
#include <codecapi.h>
#include <wmcodecdsp.h>
#include <d3d11_4.h>
#include <d3d9.h>
#include <wrl.h>
#include <memory>

using Microsoft::WRL::ComPtr;
#define API extern "C" __declspec(dllexport)
#define CHECK(x) do { HRESULT hr_ = (x); if (FAILED(hr_)) return hr_; } while (0)
constexpr LONGLONG Tick = 10000000 / 60;

static HRESULT mediaType(UINT W, UINT H, GUID format, UINT bitrate, IMFMediaType** result) {
    ComPtr<IMFMediaType> t;
    CHECK(MFCreateMediaType(&t));
    CHECK(t->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video));
    CHECK(t->SetGUID(MF_MT_SUBTYPE, format));
    CHECK(MFSetAttributeSize(t.Get(), MF_MT_FRAME_SIZE, W, H));
    CHECK(MFSetAttributeRatio(t.Get(), MF_MT_FRAME_RATE, 60, 1));
    CHECK(MFSetAttributeRatio(t.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1));
    CHECK(t->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive));
    if (bitrate) {
        CHECK(t->SetUINT32(MF_MT_AVG_BITRATE, bitrate));
    }
    if (format == MFVideoFormat_HEVC) {
        CHECK(t->SetUINT32(MF_MT_MPEG2_PROFILE, eAVEncH265VProfile_Main_420_8));
    } else if (bitrate) {
        CHECK(t->SetUINT32(MF_MT_MPEG2_PROFILE, eAVEncH264VProfile_Main));
    }
    *result = t.Detach();
    return S_OK;
}

static HRESULT memorySample(DWORD size, IMFSample** result, const BYTE* src = nullptr, bool hevc = false) {
    ComPtr<IMFSample> sample;
    ComPtr<IMFMediaBuffer> buf;
    CHECK(MFCreateSample(&sample));
    // A trailing access unit delimiter lets the decoder release the final
    // desktop update even if the capture source stops producing frames.
    static constexpr BYTE avcDelimiter[] = {0, 0, 0, 1, 9, 0xf0};
    static constexpr BYTE hevcDelimiter[] = {0, 0, 0, 1, 0x46, 1, 0x50};
    DWORD extra = hevc ? sizeof(hevcDelimiter) : sizeof(avcDelimiter);
    CHECK(MFCreateMemoryBuffer(src ? size + extra : size, &buf));
    if (src) {
        BYTE* addr = nullptr;
        CHECK(buf->Lock(&addr, nullptr, nullptr));
        memcpy(addr, src, size);
        memcpy(addr + size, hevc ? hevcDelimiter : avcDelimiter, extra);
        CHECK(buf->Unlock());
        CHECK(buf->SetCurrentLength(size + extra));
    }
    CHECK(sample->AddBuffer(buf.Get()));
    *result = sample.Detach();
    return S_OK;
}

// The encoder runs asynchronously. Block only the capture worker, never
// poll on a timer whose resolution varies with foreground/occlusion state.
struct Notification final : Microsoft::WRL::RuntimeClass<
        Microsoft::WRL::RuntimeClassFlags<Microsoft::WRL::ClassicCom>, IMFAsyncCallback> {
    HANDLE ready = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    ComPtr<IMFAsyncResult> result;
    ~Notification() { if (ready) CloseHandle(ready); }
    STDMETHODIMP GetParameters(DWORD*, DWORD*) override { return E_NOTIMPL; }
    STDMETHODIMP Invoke(IMFAsyncResult* eventResult) override {
        result = eventResult;
        SetEvent(ready);
        return S_OK;
    }
};

struct Stream {
    UINT W = 0, H = 0, quality = 50;
    bool started = false, encode = false, hevc = false;
    UINT width = 0, height = 0, rate = 0, requests = 0;
    LONGLONG time = 0;
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> ctx;
    ComPtr<ID3D11VideoDevice> video;
    ComPtr<ID3D11VideoContext> vctx;
    ComPtr<ID3D11VideoProcessorEnumerator> formats;
    ComPtr<ID3D11VideoProcessor> processor;
    ComPtr<ID3D11Texture2D> rgb, readback, sharedImage;
    ComPtr<IDirect3DSurface9> presenter;
    bool attempted = false;
    ComPtr<IMFDXGIDeviceManager> manager;
    ComPtr<IMFActivate> activation;
    ComPtr<IMFTransform> mft;
    ComPtr<IMFMediaEventGenerator> events;
    ComPtr<ICodecAPI> settings;
    ComPtr<Notification> notify;
    ComPtr<ID3D11Texture2D> nv12;

    ~Stream() {
        if (mft) {
            mft->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0);
            mft->ProcessMessage(MFT_MESSAGE_NOTIFY_END_STREAMING, 0);
        }
        if (activation) activation->ShutdownObject();
        settings.Reset();
        events.Reset();
        mft.Reset();
        activation.Reset();
        manager.Reset();
        if (started) MFShutdown();
    }

    HRESULT option(const GUID& key, ULONG value, bool boolean = false) {
        if (!settings) return E_NOINTERFACE;
        VARIANT v = {};
        v.vt = static_cast<VARTYPE>(boolean ? VT_BOOL : VT_UI4);
        if (boolean) v.boolVal = value ? VARIANT_TRUE : VARIANT_FALSE;
        else v.ulVal = value;
        return settings->SetValue(&key, &v);
    }

    HRESULT texture(UINT w, UINT h, DXGI_FORMAT format, ID3D11Texture2D** dst, bool cpu = false) {
        D3D11_TEXTURE2D_DESC d = {};
        d.Width = w; d.Height = h; d.ArraySize = d.MipLevels = d.SampleDesc.Count = 1;
        d.Format = format;
        d.Usage = cpu ? D3D11_USAGE_STAGING : D3D11_USAGE_DEFAULT;
        d.BindFlags = cpu ? 0 : D3D11_BIND_RENDER_TARGET;
        d.CPUAccessFlags = cpu ? D3D11_CPU_ACCESS_READ : 0;
        return device->CreateTexture2D(&d, nullptr, dst);
    }

    HRESULT findTransform(bool encoder, const GUID& format) {
        MFT_REGISTER_TYPE_INFO raw = {MFMediaType_Video, MFVideoFormat_NV12};
        MFT_REGISTER_TYPE_INFO compressed = {MFMediaType_Video, format};
        IMFActivate** list = nullptr;
        UINT count = 0;
        // The system HEVC decoder is a synchronous DXVA transform. Require
        // D3D11 NV12 output surfaces, just like the AVC decoder.
        UINT flags = MFT_ENUM_FLAG_SORTANDFILTER;
        if (encoder) flags |= MFT_ENUM_FLAG_HARDWARE;
        else flags |= MFT_ENUM_FLAG_SYNCMFT | MFT_ENUM_FLAG_LOCALMFT;
        CHECK(MFTEnumEx(encoder ? MFT_CATEGORY_VIDEO_ENCODER : MFT_CATEGORY_VIDEO_DECODER,
            flags, encoder ? &raw : &compressed, encoder ? &compressed : &raw, &list, &count));
        for (UINT i = 0; i < count; ++i) {
            if (!mft && SUCCEEDED(list[i]->ActivateObject(IID_PPV_ARGS(&mft)))) activation = list[i];
            list[i]->Release();
        }
        CoTaskMemFree(list);
        return mft ? S_OK : MF_E_TOPO_CODEC_NOT_FOUND;
    }

    HRESULT open(bool encoding, UINT w, UINT h, UINT bps, ID3D11Device* shared) {
        const GUID& format = hevc ? MFVideoFormat_HEVC : MFVideoFormat_H264;
        encode = encoding;
        width = w; height = h; rate = bps;
        CHECK(MFStartup(MF_VERSION, MFSTARTUP_LITE));
        started = true;
        if (shared) {
            device = shared;
            device->GetImmediateContext(&ctx);
        } else {
            CHECK(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr,
                D3D11_CREATE_DEVICE_VIDEO_SUPPORT | D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                nullptr, 0, D3D11_SDK_VERSION, &device, nullptr, &ctx));
        }
        ComPtr<ID3D11Multithread> threads;
        CHECK(ctx.As(&threads));
        threads->SetMultithreadProtected(TRUE);
        CHECK(device.As(&video));
        CHECK(ctx.As(&vctx));
        UINT token = 0;
        CHECK(MFCreateDXGIDeviceManager(&token, &manager));
        CHECK(manager->ResetDevice(device.Get(), token));
        D3D11_VIDEO_PROCESSOR_CONTENT_DESC desc = {};
        desc.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
        desc.InputFrameRate = desc.OutputFrameRate = {60, 1};
        desc.InputWidth = width; desc.InputHeight = height;
        desc.OutputWidth = W; desc.OutputHeight = H;
        desc.Usage = D3D11_VIDEO_USAGE_OPTIMAL_SPEED;
        CHECK(video->CreateVideoProcessorEnumerator(&desc, &formats));
        CHECK(video->CreateVideoProcessor(formats.Get(), 0, &processor));
        vctx->VideoProcessorSetStreamAutoProcessingMode(processor.Get(), 0, FALSE);
        vctx->VideoProcessorSetStreamFrameFormat(processor.Get(), 0, D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE);
        RECT crop = {0, 0, LONG(width), LONG(height)};
        vctx->VideoProcessorSetStreamSourceRect(processor.Get(), 0, TRUE, &crop);
        D3D11_VIDEO_PROCESSOR_COLOR_SPACE yuv = {};
        yuv.YCbCr_Matrix = 1; // BT.709
        if (encoding) vctx->VideoProcessorSetOutputColorSpace(processor.Get(), &yuv);
        else vctx->VideoProcessorSetStreamColorSpace(processor.Get(), 0, &yuv);
        if (!shared) CHECK(texture(width, height, DXGI_FORMAT_B8G8R8A8_UNORM, &rgb));
        if (encode) {
            CHECK(findTransform(true, format));
            notify = Microsoft::WRL::Make<Notification>();
            if (!notify || !notify->ready) return E_OUTOFMEMORY;
            CHECK(texture(W, H, DXGI_FORMAT_NV12, &nv12));
            CHECK(mft.As(&events));
        } else {
            if (hevc) {
                CHECK(findTransform(false, format));
            } else {
                CHECK(CoCreateInstance(CLSID_CMSH264DecoderMFT, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&mft)));
            }
        }
        ComPtr<IMFAttributes> a;
        CHECK(mft->GetAttributes(&a));
        if (encode) CHECK(a->SetUINT32(MF_TRANSFORM_ASYNC_UNLOCK, TRUE));
        a->SetUINT32(MF_LOW_LATENCY, TRUE);
        CHECK(mft->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER, reinterpret_cast<ULONG_PTR>(manager.Get())));
        mft.As(&settings);
        option(CODECAPI_AVLowLatencyMode, TRUE, true);
        ComPtr<IMFMediaType> compressed, inputType;
        CHECK(mediaType(W, H, format, encode ? rate : 0, &compressed));
        if (encode) {
            option(CODECAPI_AVEncCommonRateControlMode, eAVEncCommonRateControlMode_LowDelayVBR);
            option(CODECAPI_AVEncCommonQualityVsSpeed, quality);
            option(CODECAPI_AVEncCommonLowLatency, TRUE, true);
            option(CODECAPI_AVEncMPVDefaultBPictureCount, 0);
            option(CODECAPI_AVEncMPVGOPSize, 120);
            option(CODECAPI_AVEncCommonRealTime, TRUE, true);
            CHECK(mediaType(W, H, MFVideoFormat_NV12, 0, &inputType));
            CHECK(mft->SetOutputType(0, compressed.Get(), 0));
            CHECK(mft->SetInputType(0, inputType.Get(), 0));
        } else {
            CHECK(mft->SetInputType(0, compressed.Get(), 0));
            CHECK(decoderOutput());
        }
        CHECK(mft->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0));
        return mft->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
    }
    // WPF D3DImage accepts a D3D9 surface. Its level-zero render target
    // shares storage with an ordinary D3D11 texture on the same adapter.
    // Keep the CPU path for different adapters or unsupported drivers.
    HRESULT createPresenter() {
        ComPtr<IDirect3D9Ex> api;
        CHECK(Direct3DCreate9Ex(D3D_SDK_VERSION, &api));
        D3DPRESENT_PARAMETERS pp = {};
        pp.Windowed = TRUE;
        pp.SwapEffect = D3DSWAPEFFECT_DISCARD;
        pp.hDeviceWindow = GetDesktopWindow();
        pp.BackBufferWidth = pp.BackBufferHeight = 1;
        ComPtr<IDirect3DDevice9Ex> renderer;
        CHECK(api->CreateDeviceEx(D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, pp.hDeviceWindow,
            D3DCREATE_HARDWARE_VERTEXPROCESSING | D3DCREATE_MULTITHREADED | D3DCREATE_FPU_PRESERVE |
            D3DCREATE_NOWINDOWCHANGES, &pp, nullptr, &renderer));
        HANDLE handle = nullptr;
        ComPtr<IDirect3DTexture9> target;
        CHECK(renderer->CreateTexture(W, H, 1, D3DUSAGE_RENDERTARGET, D3DFMT_A8R8G8B8,
            D3DPOOL_DEFAULT, &target, &handle));
        ComPtr<ID3D11Texture2D> shared;
        CHECK(device->OpenSharedResource(handle, IID_PPV_ARGS(&shared)));
        D3D11_TEXTURE2D_DESC desc;
        shared->GetDesc(&desc);
        if (desc.Width != W || desc.Height != H || desc.Format != DXGI_FORMAT_B8G8R8A8_UNORM)
            return E_NOTIMPL;
        CHECK(target->GetSurfaceLevel(0, &presenter));
        sharedImage = shared;
        return S_OK;
    }

    HRESULT decoderOutput() {
        for (DWORD i = 0; i < 32; ++i) {
            ComPtr<IMFMediaType> t;
            CHECK(mft->GetOutputAvailableType(0, i, &t));
            GUID format;
            CHECK(t->GetGUID(MF_MT_SUBTYPE, &format));
            if (format != MFVideoFormat_NV12) continue;
            UINT w = 0, h = 0;
            CHECK(MFGetAttributeSize(t.Get(), MF_MT_FRAME_SIZE, &w, &h));
            if (w != W || (h != H && h != ((H + 15u) & ~15u))) return MF_E_INVALIDMEDIATYPE;
            return mft->SetOutputType(0, t.Get(), 0);
        }
        return MF_E_INVALIDMEDIATYPE;
    }

    HRESULT convert(ID3D11Texture2D* from, UINT slice, ID3D11Texture2D* to) {
        D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC iv = {};
        iv.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D;
        iv.Texture2D.ArraySlice = slice;
        ComPtr<ID3D11VideoProcessorInputView> input;
        CHECK(video->CreateVideoProcessorInputView(from, formats.Get(), &iv, &input));
        D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC ov = {};
        ov.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
        ComPtr<ID3D11VideoProcessorOutputView> output;
        CHECK(video->CreateVideoProcessorOutputView(to, formats.Get(), &ov, &output));
        D3D11_VIDEO_PROCESSOR_STREAM stream = {};
        stream.Enable = TRUE;
        stream.pInputSurface = input.Get();
        return vctx->VideoProcessorBlt(processor.Get(), output.Get(), 0, 1, &stream);
    }

    HRESULT waitEvent(bool output) {
        const auto start = GetTickCount64();
        while (GetTickCount64() - start < 400) {
            if (!output && requests) { --requests; return S_OK; }
            ComPtr<IMFMediaEvent> ev;
            HRESULT hr = events->GetEvent(MF_EVENT_FLAG_NO_WAIT, &ev);
            if (hr == MF_E_NO_EVENTS_AVAILABLE) {
                CHECK(events->BeginGetEvent(notify.Get(), nullptr));
                if (WaitForSingleObject(notify->ready, 400) != WAIT_OBJECT_0)
                    return HRESULT_FROM_WIN32(ERROR_TIMEOUT);
                hr = events->EndGetEvent(notify->result.Get(), &ev);
                notify->result.Reset();
            }
            CHECK(hr);
            MediaEventType type;
            CHECK(ev->GetType(&type));
            CHECK(ev->GetStatus(&hr));
            CHECK(hr);
            if (type == METransformNeedInput) ++requests;
            if (type == METransformHaveOutput) return output ? S_OK : E_UNEXPECTED;
            if (type == MEError) return E_FAIL;
        }
        return HRESULT_FROM_WIN32(ERROR_TIMEOUT);
    }

    HRESULT transform(IMFSample* sample, IMFSample** result) {
        CHECK(sample->SetSampleTime(time));
        CHECK(sample->SetSampleDuration(Tick));
        time += Tick;
        if (encode) CHECK(waitEvent(false));
        CHECK(mft->ProcessInput(0, sample, 0));
        if (encode) CHECK(waitEvent(true));
        for (int i = 0; i < 3; ++i) {
            MFT_OUTPUT_STREAM_INFO info{};
            CHECK(mft->GetOutputStreamInfo(0, &info));
            ComPtr<IMFSample> target;
            if (!(info.dwFlags & MFT_OUTPUT_STREAM_PROVIDES_SAMPLES)) {
                if (!encode || !info.cbSize || info.cbSize > 16 * 1024 * 1024) return E_NOTIMPL;
                CHECK(memorySample(info.cbSize, &target));
            }
            MFT_OUTPUT_DATA_BUFFER output{};
            output.pSample = target.Get();
            DWORD status = 0;
            HRESULT hr = mft->ProcessOutput(0, 1, &output, &status);
            if (output.pEvents) output.pEvents->Release();
            if (output.pSample != target.Get()) target.Attach(output.pSample);
            if (hr == MF_E_TRANSFORM_STREAM_CHANGE && !encode) {
                CHECK(decoderOutput());
                continue;
            }
            CHECK(hr);
            if (!target) return E_UNEXPECTED;
            *result = target.Detach();
            return S_OK;
        }
        return E_FAIL;
    }
};

API int VideoBridgeVersion() { return 3; }
API HRESULT VideoOpenSized(int encode, int hevc, UINT width, UINT height, UINT rate, ID3D11Device* device,
                           UINT w, UINT h, UINT quality, Stream** out) {
    if (!out || width < w || width > 7680 || height * UINT64(16) != width * UINT64(9) ||
        (!encode && (width != w || device)) || quality > 100 ||
        (w != 1280 && w != 1920 && w != 2560 && w != 3840) || h != w * 9 / 16) return E_INVALIDARG;
    auto state = std::unique_ptr<Stream>(new(std::nothrow) Stream());
    if (!state) return E_OUTOFMEMORY;
    state->W = w;
    state->H = h;
    state->quality = quality;
    state->hevc = hevc != 0;
    CHECK(state->open(encode != 0, width, height, rate, device));
    *out = state.release();
    return S_OK;
}
API void VideoClose(Stream* s) { delete s; }

API HRESULT VideoEncode(Stream* s, ID3D11Texture2D* source, const BYTE* pixels, UINT pitch, UINT bps,
                        BYTE* dest, DWORD capacity, DWORD* length) {
    if (!s || !s->encode || !dest || !length) return E_INVALIDARG;
    if (bps != s->rate && SUCCEEDED(s->option(CODECAPI_AVEncCommonMeanBitRate, bps))) s->rate = bps;
    if (source) {
        D3D11_TEXTURE2D_DESC desc;
        source->GetDesc(&desc);
        if (desc.Width != s->width || desc.Height != s->height ||
            desc.Format != DXGI_FORMAT_B8G8R8A8_UNORM) return E_INVALIDARG;
    } else {
        if (!s->rgb || !pixels || pitch < s->width * 4) return E_INVALIDARG;
        s->ctx->UpdateSubresource(s->rgb.Get(), 0, nullptr, pixels, pitch, 0);
    }
    CHECK(s->convert(source ? source : s->rgb.Get(), 0, s->nv12.Get()));
    // Submit the video processor work before waiting on the asynchronous
    // encoder. There might not be another draw on this context for a while.
    s->ctx->Flush();
    ComPtr<IMFSample> input, output;
    ComPtr<IMFMediaBuffer> buf;
    CHECK(MFCreateDXGISurfaceBuffer(__uuidof(ID3D11Texture2D), s->nv12.Get(), 0, FALSE, &buf));
    CHECK(buf->SetCurrentLength(s->W * s->H * 3 / 2));
    CHECK(MFCreateSample(&input));
    CHECK(input->AddBuffer(buf.Get()));
    CHECK(s->transform(input.Get(), &output));
    buf.Reset();
    CHECK(output->ConvertToContiguousBuffer(&buf));
    BYTE* addr = nullptr;
    DWORD count = 0;
    CHECK(buf->Lock(&addr, nullptr, &count));
    if (count && count <= capacity) memcpy(dest, addr, count);
    CHECK(buf->Unlock());
    if (!count || count > capacity) return MF_E_BUFFERTOOSMALL;
    *length = count;
    return S_OK;
}

// Borrowed until VideoClose. D3DImage holds its own reference after binding.
API IDirect3DSurface9* VideoSurface(Stream* s) {
    if (!s || s->encode) return nullptr;
    if (!s->attempted) {
        s->attempted = true;
        if (FAILED(s->createPresenter())) return nullptr;
    }
    return s->presenter.Get();
}

API HRESULT VideoDecode(Stream* s, const BYTE* src, DWORD size, int present) {
    if (!s || s->encode || !src || !size || size > 2097152 || (present && !s->sharedImage)) return E_INVALIDARG;
    ComPtr<IMFSample> input, output;
    CHECK(memorySample(size, &input, src, s->hevc));
    CHECK(s->transform(input.Get(), &output));
    ComPtr<IMFMediaBuffer> buf;
    CHECK(output->GetBufferByIndex(0, &buf));
    ComPtr<IMFDXGIBuffer> surface;
    CHECK(buf.As(&surface));
    ComPtr<ID3D11Texture2D> texture;
    CHECK(surface->GetResource(IID_PPV_ARGS(&texture)));
    UINT slice = 0;
    CHECK(surface->GetSubresourceIndex(&slice));
    CHECK(s->convert(texture.Get(), slice, s->rgb.Get()));
    if (present) {
        s->ctx->CopyResource(s->sharedImage.Get(), s->rgb.Get());
        s->ctx->Flush();
    }
    return S_OK;
}

// Only the software presentation fallback needs the full frame. Automated
// verification can read a single row from the shared texture after decode.
API HRESULT VideoRead(Stream* s, BYTE* dest, UINT pitch, UINT row, UINT lines, int shared) {
    if (!s || s->encode || !dest || pitch < s->W * 4 || row >= s->H ||
        !lines || lines > s->H - row || (shared && !s->sharedImage)) return E_INVALIDARG;
    if (!s->readback) CHECK(s->texture(s->W, s->H, DXGI_FORMAT_B8G8R8A8_UNORM, &s->readback, true));
    D3D11_BOX rect = {0, row, 0, s->W, row + lines, 1};
    s->ctx->CopySubresourceRegion(s->readback.Get(), 0, 0, 0, 0,
        shared ? s->sharedImage.Get() : s->rgb.Get(), 0, &rect);
    D3D11_MAPPED_SUBRESOURCE map = {};
    CHECK(s->ctx->Map(s->readback.Get(), 0, D3D11_MAP_READ, 0, &map));
    for (UINT y = 0; y < lines; ++y)
        memcpy(dest + y * pitch, static_cast<const BYTE*>(map.pData) + y * map.RowPitch, s->W * 4);
    s->ctx->Unmap(s->readback.Get(), 0);
    return S_OK;
}
