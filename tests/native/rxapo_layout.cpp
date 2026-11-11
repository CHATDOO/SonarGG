// rxapo_layout.cpp - prints sizeof/offsetof of the rxvoice APO shared memory
// structs (rxapo_shared.h) so SonarGG's C# port can be checked against MSVC.
// Output: one "name value" pair per line. Built and run by SonarGG.Tests.
#include <stdio.h>
#include <stddef.h>
#include "rxapo_shared.h"

#define P(name, expr) printf("%s %u\n", name, (unsigned)(expr))

int main()
{
    P("magic", RXAPO_MAGIC);
    P("version", RXAPO_VERSION);
    P("max_overrides", RXAPO_MAX_OVERRIDES);
    P("param_count", RXV_P_COUNT);

    P("sizeof.RxApoOverride", sizeof(RxApoOverride));
    P("sizeof.RxApoSettings", sizeof(RxApoSettings));
    P("sizeof.RxvMeters", sizeof(RxvMeters));
    P("sizeof.RxApoStatus", sizeof(RxApoStatus));
    P("sizeof.RxApoShared", sizeof(RxApoShared));

    P("RxApoOverride.id", offsetof(RxApoOverride, id));
    P("RxApoOverride.value", offsetof(RxApoOverride, value));

    P("RxApoSettings.enabled", offsetof(RxApoSettings, enabled));
    P("RxApoSettings.preset", offsetof(RxApoSettings, preset));
    P("RxApoSettings.override_count", offsetof(RxApoSettings, override_count));
    P("RxApoSettings.overrides", offsetof(RxApoSettings, overrides));

    P("RxvMeters.in_peak_db", offsetof(RxvMeters, in_peak_db));
    P("RxvMeters.in_rms_db", offsetof(RxvMeters, in_rms_db));
    P("RxvMeters.out_peak_db", offsetof(RxvMeters, out_peak_db));
    P("RxvMeters.out_rms_db", offsetof(RxvMeters, out_rms_db));
    P("RxvMeters.gr_expander_db", offsetof(RxvMeters, gr_expander_db));
    P("RxvMeters.gr_deesser_db", offsetof(RxvMeters, gr_deesser_db));
    P("RxvMeters.gr_compressor_db", offsetof(RxvMeters, gr_compressor_db));
    P("RxvMeters.gr_limiter_db", offsetof(RxvMeters, gr_limiter_db));
    P("RxvMeters.gr_total_db", offsetof(RxvMeters, gr_total_db));
    P("RxvMeters.noise_floor_db", offsetof(RxvMeters, noise_floor_db));
    P("RxvMeters.ns_reduction_db", offsetof(RxvMeters, ns_reduction_db));
    P("RxvMeters.ns_lsnr_db", offsetof(RxvMeters, ns_lsnr_db));
    P("RxvMeters.agc_gain_db", offsetof(RxvMeters, agc_gain_db));
    P("RxvMeters.voice_active", offsetof(RxvMeters, voice_active));
    P("RxvMeters.underruns", offsetof(RxvMeters, underruns));
    P("RxvMeters.ns_errors", offsetof(RxvMeters, ns_errors));

    P("RxApoStatus.pid", offsetof(RxApoStatus, pid));
    P("RxApoStatus.state", offsetof(RxApoStatus, state));
    P("RxApoStatus.sample_rate", offsetof(RxApoStatus, sample_rate));
    P("RxApoStatus.channels", offsetof(RxApoStatus, channels));
    P("RxApoStatus.max_frames", offsetof(RxApoStatus, max_frames));
    P("RxApoStatus.last_frames", offsetof(RxApoStatus, last_frames));
    P("RxApoStatus.latency_samples", offsetof(RxApoStatus, latency_samples));
    P("RxApoStatus.process_calls", offsetof(RxApoStatus, process_calls));
    P("RxApoStatus.error_count", offsetof(RxApoStatus, error_count));
    P("RxApoStatus.cpu_pct", offsetof(RxApoStatus, cpu_pct));
    P("RxApoStatus.cpu_peak_pct", offsetof(RxApoStatus, cpu_peak_pct));
    P("RxApoStatus.applied_settings_seq", offsetof(RxApoStatus, applied_settings_seq));
    P("RxApoStatus.meters", offsetof(RxApoStatus, meters));

    P("RxApoShared.magic", offsetof(RxApoShared, magic));
    P("RxApoShared.version", offsetof(RxApoShared, version));
    P("RxApoShared.size", offsetof(RxApoShared, size));
    P("RxApoShared.settings_seq", offsetof(RxApoShared, settings_seq));
    P("RxApoShared.settings", offsetof(RxApoShared, settings));
    P("RxApoShared.status_seq", offsetof(RxApoShared, status_seq));
    P("RxApoShared.status", offsetof(RxApoShared, status));
    P("RxApoShared.heartbeat_tick_ms", offsetof(RxApoShared, heartbeat_tick_ms));
    P("RxApoShared.heartbeat_count", offsetof(RxApoShared, heartbeat_count));
    P("RxApoShared.lock_tick_ms", offsetof(RxApoShared, lock_tick_ms));
    P("RxApoShared.instances_alive", offsetof(RxApoShared, instances_alive));
    P("RxApoShared.instances_locked", offsetof(RxApoShared, instances_locked));
    return 0;
}
