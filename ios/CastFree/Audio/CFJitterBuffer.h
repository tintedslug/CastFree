//  CFJitterBuffer.h
//  Lock-free SPSC jitter buffer with drift-compensating, declicked playback.
//  Producer: UDP receive thread (cfjb_write_*). Consumer: audio render thread (cfjb_render).

#ifndef CFJitterBuffer_h
#define CFJitterBuffer_h

#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

typedef struct CFJitterBuffer CFJitterBuffer;

typedef struct {
    uint32_t fillFrames;      // frames currently buffered
    uint32_t targetFrames;    // configured target depth
    uint32_t sampleRate;      // stream sample rate
    uint32_t playing;         // 1 = playing, 0 = prebuffering / idle
    int32_t  ratioPpm;        // current drift correction in ppm (+ = consuming faster)
    uint64_t underruns;       // times the buffer ran dry while playing
    uint64_t overrunFrames;   // frames skipped to recover from overrun
    uint64_t droppedFrames;   // incoming frames dropped because the ring was full
} CFJitterStats;

/// capacityFrames is rounded up to a power of two. Stereo Float32 storage.
CFJitterBuffer *cfjb_create(uint32_t capacityFrames);
void cfjb_destroy(CFJitterBuffer *jb);

/// Sets the stream sample rate (used for timing constants) and requests a reset.
void cfjb_set_sample_rate(CFJitterBuffer *jb, uint32_t sampleRate);
void cfjb_set_target_frames(CFJitterBuffer *jb, uint32_t targetFrames);
/// Asks the consumer to flush everything and re-prebuffer on its next callback.
void cfjb_request_reset(CFJitterBuffer *jb);

/// Producer side: interleaved stereo input. Returns frames accepted.
uint32_t cfjb_write_s16(CFJitterBuffer *jb, const void *interleavedS16LE, uint32_t frames);
uint32_t cfjb_write_f32(CFJitterBuffer *jb, const void *interleavedF32LE, uint32_t frames);

/// Consumer side (real-time safe): renders deinterleaved stereo output.
void cfjb_render(CFJitterBuffer *jb, float *left, float *right, uint32_t frames);

void cfjb_get_stats(CFJitterBuffer *jb, CFJitterStats *out);

#ifdef __cplusplus
}
#endif

#endif /* CFJitterBuffer_h */
