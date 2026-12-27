#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <d3d11_4.h>
#include <d3dcompiler.h>
#include <wrl/client.h>
#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <vector>

using namespace std::chrono;
using Microsoft::WRL::ComPtr;
using Clock = steady_clock;

static void check(HRESULT hr) {
    if (FAILED(hr)) throw hr;
}

// Кадр строится в отдельной текстуре. Нет окна, swap chain, ввода и доступа к экрану.
// В режиме FPS можно держать следующий кадр в очереди, пока GPU заканчивает текущий.
static constexpr char shader[] = R"(
float4 VS(uint id : SV_VertexID) : SV_Position {
    return float4(id == 2 ? 3 : -1, id == 1 ? 3 : -1, 0, 1);
}
cbuffer Params : register(b0) { float time; };
float4 PS(float4 position : SV_Position) : SV_Target {
    float2 uv = (position.xy - float2(1280, 720)) / 720;
    float3 ray = normalize(float3(uv, 1.6));
    float3 p = float3(sin(time), 1.5, time);
    float shade = 0;
    [loop] for (int k = 0; k < 48; ++k) {
        float3 q = frac(p * .3) - .5;
        float distance = max(.002, length(q) - .22);
        shade += saturate(.1 - distance) * .2;
        p += ray * distance;
    }
    return float4(frac(p * .1) * shade, 1);
}
)";

static ComPtr<ID3DBlob> compile(const char* entry, const char* profile) {
    ComPtr<ID3DBlob> code, error;
    HRESULT hr = D3DCompile(shader, sizeof(shader) - 1, nullptr, nullptr, nullptr, entry, profile,
        D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, &code, &error);
    if (error) std::fprintf(stderr, "%s\n", static_cast<const char*>(error->GetBufferPointer()));
    check(hr);
    return code;
}

static void run(int secondsToRun, int percent, int passes, unsigned depth, HANDLE done) {
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    check(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, 0, nullptr, 0, D3D11_SDK_VERSION,
        &device, nullptr, &context));
    ComPtr<ID3D11Device5> dev;
    ComPtr<ID3D11DeviceContext4> ctx;
    ComPtr<ID3D11Fence> fence;
    check(device.As(&dev));
    check(context.As(&ctx));
    check(dev->CreateFence(0, D3D11_FENCE_FLAG_NONE, IID_PPV_ARGS(&fence)));
    ComPtr<IDXGIDevice> dxgi;
    check(device.As(&dxgi));
    // В тесте FPS сравниваем с обычным приоритетом игры, без искусственного простоя.
    const bool benchmark = passes != 0;
    check(dxgi->SetGPUThreadPriority(benchmark ? 0 : -1));
    ComPtr<ID3D11Texture2D> image;
    D3D11_TEXTURE2D_DESC desc{};
    desc.Width = 2560;
    desc.Height = 1440;
    desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
    desc.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
    desc.BindFlags = D3D11_BIND_RENDER_TARGET;
    check(device->CreateTexture2D(&desc, nullptr, &image));
    ComPtr<ID3D11RenderTargetView> rtv;
    check(device->CreateRenderTargetView(image.Get(), nullptr, &rtv));
    D3D11_VIEWPORT viewport{ 0, 0, 2560, 1440, 0, 1 };
    context->RSSetViewports(1, &viewport);
    context->OMSetRenderTargets(1, rtv.GetAddressOf(), nullptr);

    ComPtr<ID3D11VertexShader> vs;
    auto vertex = compile("VS", "vs_5_0");
    check(device->CreateVertexShader(vertex->GetBufferPointer(), vertex->GetBufferSize(), nullptr, &vs));
    ComPtr<ID3D11PixelShader> ps;
    auto pixel = compile("PS", "ps_5_0");
    check(device->CreatePixelShader(pixel->GetBufferPointer(), pixel->GetBufferSize(), nullptr, &ps));
    context->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
    context->VSSetShader(vs.Get(), nullptr, 0);
    context->PSSetShader(ps.Get(), nullptr, 0);
    D3D11_BUFFER_DESC cb{};
    cb.ByteWidth = 16;
    cb.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
    ComPtr<ID3D11Buffer> params;
    check(device->CreateBuffer(&cb, nullptr, &params));
    context->PSSetConstantBuffers(0, 1, params.GetAddressOf());

    // Отметка означает фактическое завершение всех проходов GPU. Запись журнала
    // после теста исключает задержки консоли и диска из медленного процента кадров.
    std::vector<LARGE_INTEGER> times;
    if (benchmark) times.resize(size_t(secondsToRun) * 4096);
    unsigned frames = 0;
    const auto start = Clock::now();
    const auto end = start + seconds(secondsToRun);
    auto report = start;
    double sleepMs = 0;
    std::printf("Running 2560x1440, limit=%ds, target duty=%d%%, passes=%d, depth=%u\n",
        secondsToRun, percent, benchmark ? passes : 3, depth);
    std::fflush(stdout);
    unsigned completed = 0;
    auto receive = [&] {
        check(fence->SetEventOnCompletion(++completed, done));
        if (WaitForSingleObject(done, 2000) != WAIT_OBJECT_0) throw E_FAIL;
        if (benchmark) {
            if (completed > times.size()) throw E_BOUNDS;
            QueryPerformanceCounter(&times[completed - 1]);
        }
    };
    while (Clock::now() < end) {
        auto batch = Clock::now();
        for (int pass = 0; pass < (benchmark ? passes : 3); ++pass) {
            // Одна и та же последовательность сцен при любом темпе отрисовки.
            const float time = benchmark ? (frames % 360) / 120.f : duration<float>(batch - start).count();
            const float paramsData[4]{ time + pass * .01f };
            context->UpdateSubresource(params.Get(), 0, nullptr, paramsData, 0, 0);
            context->Draw(3, 0);
        }
        check(ctx->Signal(fence.Get(), ++frames));
        context->Flush();
        if (frames - completed >= depth) receive();
        if (benchmark) continue;
        auto now = Clock::now();
        sleepMs += duration<double, std::milli>(now - batch).count() * (100 - percent) / percent;
        if (sleepMs >= 1) {
            Sleep(static_cast<DWORD>(sleepMs));
            sleepMs -= duration<double, std::milli>(Clock::now() - now).count();
        }
        if (now - report >= seconds(1)) {
            report = now;
            std::printf("t=%.2f frames=%u\n", duration<double>(now - start).count(), frames);
            std::fflush(stdout);
        }
    }
    while (completed < frames) receive();
    std::printf("Finished %u offscreen frames in %.2fs\n", frames, duration<double>(Clock::now() - start).count());
    for (unsigned i = 0; benchmark && i < frames; ++i)
        std::printf("%lld\n", times[i].QuadPart);
}

int main(int argc, char** argv) {
    if (argc < 3 || argc > 5) return 2;
    const int durationSec = std::atoi(argv[1]), duty = std::atoi(argv[2]);
    const int passes = argc >= 4 ? std::atoi(argv[3]) : 0;
    const unsigned depth = argc == 5 ? std::atoi(argv[4]) : 1;
    if (durationSec < 1 || durationSec > 180 || depth < 1 || depth > 2) return 2;
    if (argc >= 4 ? (duty != 100 || passes < 1 || passes > 32) : (duty < 10 || duty > 98)) return 2;
    HANDLE done = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    if (!done) return 3;
    HRESULT result = S_OK;
    try { run(durationSec, duty, passes, depth, done); }
    catch (HRESULT hr) { result = hr; }
    CloseHandle(done);
    if (FAILED(result)) std::fprintf(stderr, "D3D11 error 0x%08lx\n", result);
    return FAILED(result) ? 1 : 0;
}
