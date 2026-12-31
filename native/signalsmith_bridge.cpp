// Signalsmith Stretch C bridge for P/Invoke.
// Upstream: https://github.com/Signalsmith-Audio/signalsmith-stretch
// Pinned commit 88061fd4eda56a2353c5d65c74aa3f4ccf76f9da (v1.3.2 header)
// Dependency: https://github.com/Signalsmith-Audio/linear
// Pinned commit 7bb1c8f36794d6980080ce817c91f8da8fe56a66
// Both MIT licensed; see THIRD-PARTY-NOTICES.txt.
#include "../third-party/signalsmith-stretch/signalsmith-stretch.h"
#include <vector>
#include <algorithm>

#ifdef _WIN32
#define EXPORT extern "C" __declspec(dllexport)
#else
#define EXPORT extern "C"
#endif

struct Bridge {
    signalsmith::stretch::SignalsmithStretch<float> stretch;
    int channels;
    std::vector<float> inPlanar;
    std::vector<float> outPlanar;
    Bridge(int ch, float sampleRate) : channels(ch) {
        stretch.presetDefault(ch, sampleRate);
    }
};

EXPORT void* ss_create(int channels, float sampleRate) {
    if (channels < 1 || channels > 8 || sampleRate <= 0) return nullptr;
    try { return new Bridge(channels, sampleRate); }
    catch (...) { return nullptr; }
}

EXPORT void ss_destroy(void* handle) {
    delete static_cast<Bridge*>(handle);
}

EXPORT void ss_reset(void* handle) {
    if (handle) static_cast<Bridge*>(handle)->stretch.reset();
}

EXPORT int ss_input_latency(void* handle) {
    return handle ? static_cast<Bridge*>(handle)->stretch.inputLatency() : 0;
}

EXPORT int ss_output_latency(void* handle) {
    return handle ? static_cast<Bridge*>(handle)->stretch.outputLatency() : 0;
}

// Interleaved float in/out. Returns 1 on success, 0 on bad args.
EXPORT int ss_process(void* handle, const float* input, int inputFrames,
                      float* output, int outputFrames) {
    if (!handle || !output || outputFrames < 0 || inputFrames < 0) return 0;
    if (inputFrames > 0 && !input) return 0;
    Bridge* b = static_cast<Bridge*>(handle);
    int ch = b->channels;
    b->inPlanar.assign((size_t)std::max(1, inputFrames) * ch, 0.f);
    b->outPlanar.assign((size_t)std::max(1, outputFrames) * ch, 0.f);
    for (int i = 0; i < inputFrames; i++)
        for (int c = 0; c < ch; c++)
            b->inPlanar[(size_t)c * std::max(1, inputFrames) + i] =
                input[(size_t)i * ch + c];
    struct IO {
        float* base; int stride;
        float* operator[](int c) { return base + (size_t)c * stride; }
    };
    IO in{b->inPlanar.data(), std::max(1, inputFrames)};
    IO out{b->outPlanar.data(), std::max(1, outputFrames)};
    try {
        b->stretch.process(in, inputFrames, out, outputFrames);
    } catch (...) { return 0; }
    for (int i = 0; i < outputFrames; i++)
        for (int c = 0; c < ch; c++)
            output[(size_t)i * ch + c] =
                b->outPlanar[(size_t)c * std::max(1, outputFrames) + i];
    return 1;
}
