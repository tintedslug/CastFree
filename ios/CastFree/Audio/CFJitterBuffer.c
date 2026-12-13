//  CFJitterBuffer.c
//  See CFJitterBuffer.h. Pure C11, no allocations or locks on the render path.

#include "CFJitterBuffer.h"

#include <math.h>
#include <stdatomic.h>
#include <stdlib.h>
#include <string.h>

struct CFJitterBuffer {
    float *data;            // interleaved stereo, capacity * 2 floats
    uint32_t capacity;      // power of two (frames)
    uint64_t mask;

    // Shared between producer and consumer.
    _Atomic uint64_t writeIdx;      // total frames ever written (producer-owned)
    _Atomic uint64_t readIdx;       // total frames ever consumed (consumer-owned)
    _Atomic uint32_t targetFrames;
    _Atomic uint32_t sampleRate;
    _Atomic uint32_t resetRequested;

    // Consumer-only state.
    int playing;
    double frac;            // fractional read position for drift resampling
    double fillAvg;         // smoothed fill level (frames)
    double ratio;           // consumption rate (1.0 = nominal)
    float lastL, lastR;     // last emitted output sample
    float tailL, tailR;     // decaying remainder of pre-discontinuity signal
    float gain;             // fade-in gain for current signal
    uint32_t cachedRate;
    float tailDecay;        // per-sample tail multiplier
    float fadeStep;         // per-sample fade-in increment

    // Stats (written by consumer/producer, read by UI).
    _Atomic uint32_t statFill;
    _Atomic uint32_t statPlaying;
    _Atomic int32_t statRatioPpm;
    _Atomic uint64_t statUnderruns;
    _Atomic uint64_t statOverrunFrames;
    _Atomic uint64_t statDropped;
};

static uint32_t next_pow2(uint32_t v) {
    uint32_t p = 1024;
    while (p < v && p < (1u << 30)) p <<= 1;
    return p;
}

CFJitterBuffer *cfjb_create(uint32_t capacityFrames) {
    CFJitterBuffer *jb = (CFJitterBuffer *)calloc(1, sizeof(CFJitterBuffer));
    if (!jb) return NULL;
    jb->capacity = next_pow2(capacityFrames);
    jb->mask = (uint64_t)jb->capacity - 1;
    jb->data = (float *)calloc((size_t)jb->capacity * 2, sizeof(float));
    if (!jb->data) { free(jb); return NULL; }
    atomic_init(&jb->writeIdx, 0);
    atomic_init(&jb->readIdx, 0);
    atomic_init(&jb->targetFrames, 1440);
    atomic_init(&jb->sampleRate, 48000);
    atomic_init(&jb->resetRequested, 0);
    atomic_init(&jb->statFill, 0);
    atomic_init(&jb->statPlaying, 0);
    atomic_init(&jb->statRatioPpm, 0);
    atomic_init(&jb->statUnderruns, 0);
    atomic_init(&jb->statOverrunFrames, 0);
    atomic_init(&jb->statDropped, 0);
    jb->ratio = 1.0;
    jb->gain = 1.0f;
    return jb;
}

void cfjb_destroy(CFJitterBuffer *jb) {
    if (!jb) return;
    free(jb->data);
    free(jb);
}

void cfjb_set_sample_rate(CFJitterBuffer *jb, uint32_t sampleRate) {
    if (sampleRate < 8000) sampleRate = 8000;
    atomic_store_explicit(&jb->sampleRate, sampleRate, memory_order_relaxed);
    cfjb_request_reset(jb);
}

void cfjb_set_target_frames(CFJitterBuffer *jb, uint32_t targetFrames) {
    uint32_t maxTarget = jb->capacity / 4;
    if (targetFrames > maxTarget) targetFrames = maxTarget;
    if (targetFrames < 64) targetFrames = 64;
    atomic_store_explicit(&jb->targetFrames, targetFrames, memory_order_relaxed);
}

void cfjb_request_reset(CFJitterBuffer *jb) {
    atomic_store_explicit(&jb->resetRequested, 1, memory_order_release);
}

// MARK: - Producer

static inline float sanitize(float v) {
    if (!isfinite(v)) return 0.0f;
    if (v > 4.0f) return 4.0f;
    if (v < -4.0f) return -4.0f;
    return v;
}

static uint32_t write_common(CFJitterBuffer *jb, const uint8_t *src, uint32_t frames, int isFloat) {
    uint64_t w = atomic_load_explicit(&jb->writeIdx, memory_order_relaxed);
    uint64_t r = atomic_load_explicit(&jb->readIdx, memory_order_acquire);
    uint64_t used = w - r;
    uint64_t space = (used < jb->capacity) ? (jb->capacity - used) : 0;
    uint32_t n = (frames <= space) ? frames : (uint32_t)space;
    if (n < frames) {
        atomic_fetch_add_explicit(&jb->statDropped, (uint64_t)(frames - n), memory_order_relaxed);
    }
    float *data = jb->data;
    const uint64_t mask = jb->mask;
    if (isFloat) {
        for (uint32_t i = 0; i < n; i++) {
            float l, rr;
            memcpy(&l, src + (size_t)i * 8, 4);
            memcpy(&rr, src + (size_t)i * 8 + 4, 4);
            uint64_t idx = ((w + i) & mask) * 2;
            data[idx] = sanitize(l);
            data[idx + 1] = sanitize(rr);
        }
    } else {
        const float scale = 1.0f / 32768.0f;
        for (uint32_t i = 0; i < n; i++) {
            int16_t l, rr;
            memcpy(&l, src + (size_t)i * 4, 2);
            memcpy(&rr, src + (size_t)i * 4 + 2, 2);
            uint64_t idx = ((w + i) & mask) * 2;
            data[idx] = (float)l * scale;
            data[idx + 1] = (float)rr * scale;
        }
    }
    atomic_store_explicit(&jb->writeIdx, w + n, memory_order_release);
    return n;
}

uint32_t cfjb_write_s16(CFJitterBuffer *jb, const void *src, uint32_t frames) {
    return write_common(jb, (const uint8_t *)src, frames, 0);
}

uint32_t cfjb_write_f32(CFJitterBuffer *jb, const void *src, uint32_t frames) {
    return write_common(jb, (const uint8_t *)src, frames, 1);
}

// MARK: - Consumer

// Start a declicked transition: whatever was last played decays away while the
// new signal (if any) fades in from zero.
static inline void begin_discontinuity(CFJitterBuffer *jb) {
    jb->tailL = jb->lastL;
    jb->tailR = jb->lastR;
    jb->gain = 0.0f;
}

void cfjb_render(CFJitterBuffer *jb, float *outL, float *outR, uint32_t frames) {
    const uint32_t rate = atomic_load_explicit(&jb->sampleRate, memory_order_relaxed);
    if (rate != jb->cachedRate) {
        jb->cachedRate = rate;
        jb->tailDecay = expf(-1.0f / (0.004f * (float)rate)); // ~4 ms time constant
        jb->fadeStep = 1.0f / (0.003f * (float)rate);          // ~3 ms fade-in
    }

    const uint64_t w = atomic_load_explicit(&jb->writeIdx, memory_order_acquire);
    uint64_t r = atomic_load_explicit(&jb->readIdx, memory_order_relaxed);

    if (atomic_exchange_explicit(&jb->resetRequested, 0, memory_order_acq_rel)) {
        r = w;
        jb->playing = 0;
        begin_discontinuity(jb);
    }

    uint32_t target = atomic_load_explicit(&jb->targetFrames, memory_order_relaxed);
    if (target < 64) target = 64;
    uint64_t fill = w - r;

    if (!jb->playing) {
        if (fill >= target) {
            jb->playing = 1;
            jb->frac = 0.0;
            jb->fillAvg = (double)fill;
            jb->ratio = 1.0;
            begin_discontinuity(jb);
        }
    } else {
        const uint64_t maxFill = (uint64_t)target * 2 + (uint64_t)rate * 40 / 1000;
        if (fill > maxFill) {
            const uint64_t skip = fill - target;
            r += skip;
            fill = target;
            jb->fillAvg = (double)target;
            atomic_fetch_add_explicit(&jb->statOverrunFrames, skip, memory_order_relaxed);
            begin_discontinuity(jb);
        }
    }

    uint32_t i = 0;
    float tailL = jb->tailL, tailR = jb->tailR;
    float lastL = jb->lastL, lastR = jb->lastR;
    const float decay = jb->tailDecay;

    if (jb->playing) {
        // Proportional drift control: 10 ms above target -> consume 0.1% faster.
        jb->fillAvg += 0.02 * ((double)fill - jb->fillAvg);
        double errMs = (jb->fillAvg - (double)target) * 1000.0 / (double)rate;
        double adj = errMs * 0.0001;
        if (adj > 0.005) adj = 0.005;
        if (adj < -0.005) adj = -0.005;
        jb->ratio = 1.0 + adj;

        const float *data = jb->data;
        const uint64_t mask = jb->mask;
        const double ratio = jb->ratio;
        double frac = jb->frac;
        float gain = jb->gain;
        const float fadeStep = jb->fadeStep;

        for (; i < frames; i++) {
            if (w - r < 2) {
                // Underrun: fall back to prebuffering, let the tail decay out.
                jb->playing = 0;
                atomic_fetch_add_explicit(&jb->statUnderruns, 1, memory_order_relaxed);
                tailL = lastL;
                tailR = lastR;
                gain = 0.0f;
                break;
            }
            const uint64_t i0 = (r & mask) * 2;
            const uint64_t i1 = ((r + 1) & mask) * 2;
            const float f = (float)frac;
            float l = data[i0] + (data[i1] - data[i0]) * f;
            float rr = data[i0 + 1] + (data[i1 + 1] - data[i0 + 1]) * f;
            if (gain < 1.0f) {
                gain += fadeStep;
                if (gain > 1.0f) gain = 1.0f;
            }
            l = l * gain + tailL;
            rr = rr * gain + tailR;
            tailL *= decay;
            tailR *= decay;
            outL[i] = l;
            outR[i] = rr;
            lastL = l;
            lastR = rr;
            frac += ratio;
            while (frac >= 1.0) {
                frac -= 1.0;
                r++;
            }
        }
        jb->frac = frac;
        jb->gain = gain;
    }

    // Not playing (prebuffering / idle / underrun): emit only the decaying tail.
    for (; i < frames; i++) {
        outL[i] = tailL;
        outR[i] = tailR;
        lastL = tailL;
        lastR = tailR;
        tailL *= decay;
        tailR *= decay;
    }

    if (fabsf(tailL) < 1e-9f) tailL = 0.0f;
    if (fabsf(tailR) < 1e-9f) tailR = 0.0f;
    jb->tailL = tailL;
    jb->tailR = tailR;
    jb->lastL = lastL;
    jb->lastR = lastR;

    atomic_store_explicit(&jb->readIdx, r, memory_order_release);
    atomic_store_explicit(&jb->statFill, (uint32_t)(w - r), memory_order_relaxed);
    atomic_store_explicit(&jb->statPlaying, (uint32_t)jb->playing, memory_order_relaxed);
    atomic_store_explicit(&jb->statRatioPpm,
                          jb->playing ? (int32_t)lround((jb->ratio - 1.0) * 1e6) : 0,
                          memory_order_relaxed);
}

void cfjb_get_stats(CFJitterBuffer *jb, CFJitterStats *out) {
    if (!out) return;
    out->fillFrames = atomic_load_explicit(&jb->statFill, memory_order_relaxed);
    out->targetFrames = atomic_load_explicit(&jb->targetFrames, memory_order_relaxed);
    out->sampleRate = atomic_load_explicit(&jb->sampleRate, memory_order_relaxed);
    out->playing = atomic_load_explicit(&jb->statPlaying, memory_order_relaxed);
    out->ratioPpm = atomic_load_explicit(&jb->statRatioPpm, memory_order_relaxed);
    out->underruns = atomic_load_explicit(&jb->statUnderruns, memory_order_relaxed);
    out->overrunFrames = atomic_load_explicit(&jb->statOverrunFrames, memory_order_relaxed);
    out->droppedFrames = atomic_load_explicit(&jb->statDropped, memory_order_relaxed);
}
