// AudioIO.h - Thin cross-platform audio playback & capture C API over miniaudio.
#ifndef SPARKY_AUDIOIO_H
#define SPARKY_AUDIOIO_H

#include <stdint.h>

#if defined(_WIN32)
#  define AIO_API __declspec(dllexport)
#else
#  define AIO_API __attribute__((visibility("default")))
#endif

#ifdef __cplusplus
extern "C" {
#endif

typedef struct AioPlay AioPlay;
typedef struct AioCap  AioCap;

typedef void (*aio_render_cb)(float* dst, uint32_t frames, void* user_data);
typedef void (*aio_capture_cb)(const float* src, uint32_t frames, uint32_t channels, void* user_data);
typedef void (*aio_device_cb)(const char* id, const char* name, void* user_data);

AIO_API int         aio_list_playback_devices(aio_device_cb cb, void* user_data);
AIO_API AioPlay*    aio_play_create(int sample_rate, int channels, int latency_ms, aio_render_cb cb, void* user_data);
AIO_API AioPlay*    aio_play_create_ex(const char* device_id, int sample_rate, int channels, int latency_ms, aio_render_cb cb, void* user_data);
AIO_API int         aio_play_start(AioPlay* s);
AIO_API int         aio_play_stop(AioPlay* s);
AIO_API void        aio_play_destroy(AioPlay* s);
AIO_API uint64_t    aio_play_played_frames(AioPlay* s);

AIO_API int         aio_list_capture_devices(aio_device_cb cb, void* user_data);
AIO_API AioCap*     aio_cap_create(const char* device_id, int sample_rate, int channels, aio_capture_cb cb, void* user_data, int* out_rate, int* out_channels);
AIO_API int         aio_cap_start(AioCap* c);
AIO_API int         aio_cap_stop(AioCap* c);
AIO_API void        aio_cap_destroy(AioCap* c);

AIO_API const char* aio_last_error(void);

#ifdef __cplusplus
}
#endif
#endif
