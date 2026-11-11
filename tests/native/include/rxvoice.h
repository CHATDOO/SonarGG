/* rxvoice C API - real-time voice processing (DeepFilterNet3 + voice chain).
 *
 * Threading: rxv_process / rxv_prepare from ONE audio thread at a time.
 * rxv_set_param, rxv_set_preset, rxv_get_param, rxv_get_meters,
 * rxv_get_latency_* are lock-free (atomics) and callable from any thread.
 * rxv_create / rxv_destroy are NOT real-time safe (model load ~0.3 s, ~30 MB).
 *
 * Audio: interleaved float32, any channel count (1..32), any rate (8k..384k).
 * Input channels are downmixed (param input_channel), processed mono at
 * 48 kHz internally, and the result is written to every output channel.
 * In-place processing (input == output) is allowed.
 *
 * Return codes: 0 OK, -1 invalid argument/null, -2 unknown id, -3 internal error
 * (on -3 the output buffer is zeroed).
 */
#ifndef RXVOICE_H
#define RXVOICE_H

#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

typedef struct RxVoice RxVoice;

typedef struct RxvMeters {
    float in_peak_db;        /* input peak (dBFS, decaying)                 */
    float in_rms_db;         /* input RMS of last 10 ms (dBFS)              */
    float out_peak_db;       /* output peak (dBFS, decaying)                */
    float out_rms_db;        /* output RMS of last 10 ms (dBFS)             */
    float gr_expander_db;    /* <= 0                                        */
    float gr_deesser_db;     /* <= 0                                        */
    float gr_compressor_db;  /* <= 0 (before make-up)                       */
    float gr_limiter_db;     /* <= 0                                        */
    float gr_total_db;       /* expander + compressor + limiter             */
    float noise_floor_db;    /* estimated input noise floor (dBFS)          */
    float ns_reduction_db;   /* energy removed by noise suppression (>= 0)  */
    float ns_lsnr_db;        /* DeepFilterNet local SNR estimate            */
    float agc_gain_db;
    float voice_active;      /* 1 = speech detected (expander open)         */
    float underruns;         /* count of internal output underruns          */
    float ns_errors;         /* count of model errors (dry fallback)        */
} RxvMeters;

/* Presets for rxv_set_preset */
enum { RXV_PRESET_LEGER = 0, RXV_PRESET_NORMAL = 1, RXV_PRESET_FORT = 2 };

/* Parameter ids for rxv_set_param (ranges: see rxv_param_range) */
enum {
    RXV_P_BYPASS = 0,          /* 0/1, latency-matched crossfade            */
    RXV_P_MUTE = 1,            /* 0/1                                       */
    RXV_P_INPUT_GAIN_DB = 2,   /* -24..24                                   */
    RXV_P_OUTPUT_GAIN_DB = 3,  /* -24..24                                   */
    RXV_P_INPUT_CHANNEL = 4,   /* 0 average, 1 left, 2 right                */
    RXV_P_NS_ENABLED = 5,      /* 0/1 (crossfaded, model never reset)       */
    RXV_P_NS_ATTEN_LIM_DB = 6, /* 0..100, max noise attenuation; 100 = none */
    RXV_P_NS_POSTFILTER = 7,   /* 0..0.05, DeepFilterNet post-filter beta   */
    RXV_P_NS_MIN_THRESH_DB = 8,
    RXV_P_NS_MAX_ERB_DB = 9,
    RXV_P_NS_MAX_DF_DB = 10,
    RXV_P_HPF_ENABLED = 11,
    RXV_P_HPF_FREQ_HZ = 12,    /* 40..200, 24 dB/oct                        */
    RXV_P_EXP_ENABLED = 13,
    RXV_P_EXP_THRESH_DB = 14,
    RXV_P_EXP_RATIO = 15,
    RXV_P_EXP_RANGE_DB = 16,
    RXV_P_EXP_HYST_DB = 17,
    RXV_P_EXP_ATTACK_MS = 18,
    RXV_P_EXP_HOLD_MS = 19,
    RXV_P_EXP_RELEASE_MS = 20,
    RXV_P_DEESS_ENABLED = 21,
    RXV_P_DEESS_FREQ_HZ = 22,
    RXV_P_DEESS_THRESH_DB = 23, /* HF level relative to full band           */
    RXV_P_DEESS_RANGE_DB = 24,
    RXV_P_EQ_PRESET = 25,      /* 0 Neutre, 1 Clair, 2 Chaud, 3 Radio       */
    RXV_P_EQ_AMOUNT = 26,      /* 0..1.5                                    */
    RXV_P_COMP_ENABLED = 27,
    RXV_P_COMP_THRESH_DB = 28,
    RXV_P_COMP_RATIO = 29,
    RXV_P_COMP_KNEE_DB = 30,
    RXV_P_COMP_ATTACK_MS = 31,
    RXV_P_COMP_RELEASE_MS = 32,
    RXV_P_COMP_AUTO_MAKEUP = 33,
    RXV_P_COMP_MAKEUP_DB = 34,
    RXV_P_AGC_ENABLED = 35,
    RXV_P_AGC_TARGET_DB = 36,
    RXV_P_AGC_MAX_GAIN_DB = 37,
    RXV_P_LIM_ENABLED = 38,
    RXV_P_LIM_CEILING_DB = 39, /* default -1 dBFS                           */
    RXV_P_LIM_RELEASE_MS = 40,
    RXV_P_COUNT = 41
};

RxVoice*    rxv_create(void);
void        rxv_destroy(RxVoice* h);
int32_t     rxv_prepare(RxVoice* h, uint32_t sample_rate);
int32_t     rxv_process(RxVoice* h, const float* input, float* output,
                        uint32_t frames, uint32_t channels, uint32_t sample_rate);
int32_t     rxv_set_param(RxVoice* h, uint32_t id, float value);
float       rxv_get_param(const RxVoice* h, uint32_t id);
int32_t     rxv_set_preset(RxVoice* h, uint32_t preset);
int32_t     rxv_get_meters(const RxVoice* h, RxvMeters* out);
uint32_t    rxv_get_latency_samples(const RxVoice* h);
float       rxv_get_latency_ms(const RxVoice* h);
uint32_t    rxv_param_count(void);
const char* rxv_param_name(uint32_t id);
int32_t     rxv_param_range(uint32_t id, float* min, float* max, float* def);
const char* rxv_version(void);

#ifdef __cplusplus
}
#endif
#endif /* RXVOICE_H */
