// AudioIO.c - Cross-platform audio playback & capture over miniaudio (PulseAudio / PipeWire / ALSA / WASAPI).
#define MINIAUDIO_IMPLEMENTATION
#define MA_NO_DECODING
#define MA_NO_ENCODING
#define MA_NO_RESOURCE_MANAGER
#define MA_NO_NODE_GRAPH
#define MA_NO_ENGINE
#include "miniaudio.h"
#include "AudioIO.h"

#include <stdatomic.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

static _Thread_local char g_aio_err[512];

static void set_err(const char* msg, ma_result res)
{
    if (res != MA_SUCCESS)
        snprintf(g_aio_err, sizeof(g_aio_err), "%s (%s)", msg, ma_result_description(res));
    else
        snprintf(g_aio_err, sizeof(g_aio_err), "%s", msg);
}

struct AioPlay
{
    ma_context    ctx;
    ma_device     dev;
    aio_render_cb cb;
    void*         user_data;
    _Atomic uint64_t played_frames;
    int           has_ctx;
};

struct AioCap
{
    ma_context     ctx;
    ma_device      dev;
    aio_capture_cb cb;
    void*          user_data;
    int            has_ctx;
};

static void on_play_data(ma_device* dev, void* output, const void* input, ma_uint32 frame_count)
{
    (void)input;
    AioPlay* s = (AioPlay*)dev->pUserData;
    float* dst = (float*)output;
    if (s && s->cb)
        s->cb(dst, (uint32_t)frame_count, s->user_data);
    else if (dst)
        memset(dst, 0, (size_t)frame_count * dev->playback.channels * sizeof(float));

    if (s)
        atomic_fetch_add_explicit(&s->played_frames, (uint64_t)frame_count, memory_order_relaxed);
}

static void on_cap_data(ma_device* dev, void* output, const void* input, ma_uint32 frame_count)
{
    (void)output;
    AioCap* c = (AioCap*)dev->pUserData;
    if (c && c->cb && input)
        c->cb((const float*)input, (uint32_t)frame_count, (uint32_t)dev->capture.channels, c->user_data);
}

static const ma_device_id* FindDeviceByNameOrIndex(const ma_device_info* infos, ma_uint32 count, const char* device_id)
{
    if (!infos || count == 0 || !device_id || !*device_id)
        return NULL;
    for (ma_uint32 i = 0; i < count; ++i)
    {
        if (strcmp(infos[i].name, device_id) == 0)
            return &infos[i].id;
    }
    char* end = NULL;
    unsigned long idx = strtoul(device_id, &end, 10);
    if (end != device_id && *end == '\0' && idx < count)
        return &infos[idx].id;
    return NULL;
}

AIO_API int aio_list_playback_devices(aio_device_cb cb, void* user_data)
{
    ma_context ctx;
    ma_result res = ma_context_init(NULL, 0, NULL, &ctx);
    if (res != MA_SUCCESS)
    {
        set_err("ma_context_init failed", res);
        return -1;
    }

    ma_device_info* playInfos = NULL;
    ma_uint32 playCount = 0;
    res = ma_context_get_devices(&ctx, &playInfos, &playCount, NULL, NULL);
    if (res != MA_SUCCESS)
    {
        set_err("ma_context_get_devices failed", res);
        ma_context_uninit(&ctx);
        return -1;
    }

    if (cb)
    {
        for (ma_uint32 i = 0; i < playCount; ++i)
        {
            char id[32];
            snprintf(id, sizeof(id), "%u", (unsigned)i);
            cb(id, playInfos[i].name, user_data);
        }
    }

    ma_context_uninit(&ctx);
    return (int)playCount;
}

AIO_API AioPlay* aio_play_create_ex(const char* device_id, int sample_rate, int channels, int latency_ms, aio_render_cb cb, void* user_data)
{
    AioPlay* s = (AioPlay*)calloc(1, sizeof(AioPlay));
    if (!s)
    {
        set_err("Out of memory", MA_SUCCESS);
        return NULL;
    }
    s->cb = cb;
    s->user_data = user_data;
    atomic_init(&s->played_frames, 0);

    ma_result res = ma_context_init(NULL, 0, NULL, &s->ctx);
    if (res != MA_SUCCESS)
    {
        set_err("ma_context_init failed", res);
        free(s);
        return NULL;
    }
    s->has_ctx = 1;

    ma_device_config cfg = ma_device_config_init(ma_device_type_playback);
    cfg.playback.format   = ma_format_f32;
    cfg.playback.channels = (ma_uint32)(channels > 0 ? channels : 2);
    cfg.sampleRate        = (ma_uint32)(sample_rate > 0 ? sample_rate : 48000);
    if (latency_ms > 0)
        cfg.periodSizeInMilliseconds = (ma_uint32)latency_ms;
    cfg.dataCallback = on_play_data;
    cfg.pUserData    = s;

    if (device_id && *device_id)
    {
        ma_device_info* playInfos = NULL;
        ma_uint32 playCount = 0;
        if (ma_context_get_devices(&s->ctx, &playInfos, &playCount, NULL, NULL) == MA_SUCCESS)
            cfg.playback.pDeviceID = FindDeviceByNameOrIndex(playInfos, playCount, device_id);
    }

    res = ma_device_init(&s->ctx, &cfg, &s->dev);
    if (res != MA_SUCCESS)
    {
        set_err("ma_device_init(playback) failed", res);
        ma_context_uninit(&s->ctx);
        free(s);
        return NULL;
    }
    return s;
}

AIO_API AioPlay* aio_play_create(int sample_rate, int channels, int latency_ms, aio_render_cb cb, void* user_data)
{
    return aio_play_create_ex(NULL, sample_rate, channels, latency_ms, cb, user_data);
}

AIO_API int aio_play_start(AioPlay* s)
{
    if (!s) return -1;
    ma_result res = ma_device_start(&s->dev);
    if (res != MA_SUCCESS)
    {
        set_err("ma_device_start(playback) failed", res);
        return -1;
    }
    return 0;
}

AIO_API int aio_play_stop(AioPlay* s)
{
    if (!s) return -1;
    ma_result res = ma_device_stop(&s->dev);
    return res == MA_SUCCESS ? 0 : -1;
}

AIO_API void aio_play_destroy(AioPlay* s)
{
    if (!s) return;
    ma_device_uninit(&s->dev);
    if (s->has_ctx)
        ma_context_uninit(&s->ctx);
    free(s);
}

AIO_API uint64_t aio_play_played_frames(AioPlay* s)
{
    if (!s) return 0;
    return atomic_load_explicit(&s->played_frames, memory_order_relaxed);
}

AIO_API int aio_list_capture_devices(aio_device_cb cb, void* user_data)
{
    ma_context ctx;
    ma_result res = ma_context_init(NULL, 0, NULL, &ctx);
    if (res != MA_SUCCESS)
    {
        set_err("ma_context_init failed", res);
        return -1;
    }

    ma_device_info* capInfos = NULL;
    ma_uint32 capCount = 0;
    res = ma_context_get_devices(&ctx, NULL, NULL, &capInfos, &capCount);
    if (res != MA_SUCCESS)
    {
        set_err("ma_context_get_devices failed", res);
        ma_context_uninit(&ctx);
        return -1;
    }

    if (cb)
    {
        for (ma_uint32 i = 0; i < capCount; ++i)
        {
            char id[32];
            snprintf(id, sizeof(id), "%u", (unsigned)i);
            cb(id, capInfos[i].name, user_data);
        }
    }

    ma_context_uninit(&ctx);
    return (int)capCount;
}

AIO_API AioCap* aio_cap_create(const char* device_id, int sample_rate, int channels, aio_capture_cb cb, void* user_data, int* out_rate, int* out_channels)
{
    AioCap* c = (AioCap*)calloc(1, sizeof(AioCap));
    if (!c)
    {
        set_err("Out of memory", MA_SUCCESS);
        return NULL;
    }
    c->cb = cb;
    c->user_data = user_data;

    ma_result res = ma_context_init(NULL, 0, NULL, &c->ctx);
    if (res != MA_SUCCESS)
    {
        set_err("ma_context_init failed", res);
        free(c);
        return NULL;
    }
    c->has_ctx = 1;

    ma_device_config cfg = ma_device_config_init(ma_device_type_capture);
    cfg.capture.format   = ma_format_f32;
    cfg.capture.channels = (ma_uint32)(channels > 0 ? channels : 0);
    cfg.sampleRate       = (ma_uint32)(sample_rate > 0 ? sample_rate : 0);
    cfg.dataCallback     = on_cap_data;
    cfg.pUserData        = c;

    if (device_id && *device_id)
    {
        ma_device_info* capInfos = NULL;
        ma_uint32 capCount = 0;
        if (ma_context_get_devices(&c->ctx, NULL, NULL, &capInfos, &capCount) == MA_SUCCESS)
            cfg.capture.pDeviceID = FindDeviceByNameOrIndex(capInfos, capCount, device_id);
    }

    res = ma_device_init(&c->ctx, &cfg, &c->dev);
    if (res != MA_SUCCESS)
    {
        set_err("ma_device_init(capture) failed", res);
        ma_context_uninit(&c->ctx);
        free(c);
        return NULL;
    }

    if (out_rate)     *out_rate     = (int)c->dev.sampleRate;
    if (out_channels) *out_channels = (int)c->dev.capture.channels;
    return c;
}

AIO_API int aio_cap_start(AioCap* c)
{
    if (!c) return -1;
    ma_result res = ma_device_start(&c->dev);
    if (res != MA_SUCCESS)
    {
        set_err("ma_device_start(capture) failed", res);
        return -1;
    }
    return 0;
}

AIO_API int aio_cap_stop(AioCap* c)
{
    if (!c) return -1;
    ma_result res = ma_device_stop(&c->dev);
    return res == MA_SUCCESS ? 0 : -1;
}

AIO_API void aio_cap_destroy(AioCap* c)
{
    if (!c) return;
    ma_device_uninit(&c->dev);
    if (c->has_ctx)
        ma_context_uninit(&c->ctx);
    free(c);
}

AIO_API const char* aio_last_error(void)
{
    return g_aio_err;
}
