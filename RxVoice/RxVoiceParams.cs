using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace SonarGG.RxVoice;

public enum RxParamKind { Toggle, Choice, Value }

/// <summary>One rxvoice parameter (id / name / range come from rxvoice: rxv_param_*).</summary>
public sealed record RxParamInfo(
    uint Id, string Name, float Min, float Max, float Default,
    string Label, string Group, string Unit, RxParamKind Kind, string[]? Choices = null)
{
    public float Clamp(float v) => float.IsFinite(v) ? Math.Clamp(v, Min, Max) : Default;
}

/// <summary>
/// rxvoice parameter table. The built-in table below was generated from
/// <c>rxapo-ctl params</c> (rxvoice 0.1.0) and rxvoice\src\params.rs; at runtime,
/// if the bundled rxvoice_apo.dll can be loaded, ids/names/ranges are taken from
/// its rxv_param_count / rxv_param_name / rxv_param_range exports instead
/// (same functions rxapo-ctl uses; loading the DLL does not load the model).
/// tests\SonarGG.Tests checks the table against both.
/// </summary>
public static class RxVoiceParams
{
    // Stable ids (rxvoice.h RXV_P_*).
    public const uint Bypass = 0, Mute = 1, InputGainDb = 2, OutputGainDb = 3, InputChannel = 4,
        NsEnabled = 5, NsAttenLimDb = 6, NsPostfilter = 7, NsMinThreshDb = 8, NsMaxErbDb = 9, NsMaxDfDb = 10,
        HpfEnabled = 11, HpfFreqHz = 12,
        ExpEnabled = 13, ExpThreshDb = 14, ExpRatio = 15, ExpRangeDb = 16, ExpHystDb = 17,
        ExpAttackMs = 18, ExpHoldMs = 19, ExpReleaseMs = 20,
        DeessEnabled = 21, DeessFreqHz = 22, DeessThreshDb = 23, DeessRangeDb = 24,
        EqPreset = 25, EqAmount = 26,
        CompEnabled = 27, CompThreshDb = 28, CompRatio = 29, CompKneeDb = 30, CompAttackMs = 31,
        CompReleaseMs = 32, CompAutoMakeup = 33, CompMakeupDb = 34,
        AgcEnabled = 35, AgcTargetDb = 36, AgcMaxGainDb = 37,
        LimEnabled = 38, LimCeilingDb = 39, LimReleaseMs = 40;
    public const int Count = 41;

    public static readonly string[] PresetNames = { "Léger", "Normal", "Fort" };
    public static readonly string[] EqPresetNames = { "Neutre", "Clair", "Chaud", "Radio" };

    private const string GGen = "Général", GNs = "Suppression de bruit", GHpf = "Coupe-bas",
        GExp = "Expandeur", GDeess = "De-esser", GEq = "Égaliseur", GComp = "Compresseur",
        GAgc = "Gain automatique", GLim = "Limiteur";

    /// <summary>Generated from `rxapo-ctl params` (rxvoice 0.1.0 DeepFilterNet3).</summary>
    public static readonly RxParamInfo[] BuiltIn =
    {
        new(0,  "bypass",           0f,    1f,     0f,    "Contournement (bypass)",       GGen,   "",   RxParamKind.Toggle),
        new(1,  "mute",             0f,    1f,     0f,    "Muet",                         GGen,   "",   RxParamKind.Toggle),
        new(2,  "input_gain_db",    -24f,  24f,    0f,    "Gain d'entrée",                GGen,   "dB", RxParamKind.Value),
        new(3,  "output_gain_db",   -24f,  24f,    0f,    "Gain de sortie",               GGen,   "dB", RxParamKind.Value),
        new(4,  "input_channel",    0f,    2f,     0f,    "Canal d'entrée",               GGen,   "",   RxParamKind.Choice, new[] { "Moyenne", "Gauche", "Droite" }),
        new(5,  "ns_enabled",       0f,    1f,     1f,    "Suppression de bruit IA",      GNs,    "",   RxParamKind.Toggle),
        new(6,  "ns_atten_lim_db",  0f,    100f,   40f,   "Atténuation max du bruit",     GNs,    "dB", RxParamKind.Value),
        new(7,  "ns_postfilter",    0f,    0.05f,  0.02f, "Post-filtre (bêta)",           GNs,    "",   RxParamKind.Value),
        new(8,  "ns_min_thresh_db", -15f,  35f,    -15f,  "Seuil SNR minimal",            GNs,    "dB", RxParamKind.Value),
        new(9,  "ns_max_erb_db",    -15f,  35f,    35f,   "Seuil ERB maximal",            GNs,    "dB", RxParamKind.Value),
        new(10, "ns_max_df_db",     -15f,  35f,    35f,   "Seuil DF maximal",             GNs,    "dB", RxParamKind.Value),
        new(11, "hpf_enabled",      0f,    1f,     1f,    "Filtre coupe-bas",             GHpf,   "",   RxParamKind.Toggle),
        new(12, "hpf_freq_hz",      40f,   200f,   90f,   "Fréquence de coupure",         GHpf,   "Hz", RxParamKind.Value),
        new(13, "exp_enabled",      0f,    1f,     1f,    "Expandeur (porte douce)",      GExp,   "",   RxParamKind.Toggle),
        new(14, "exp_thresh_db",    -80f,  -20f,   -50f,  "Seuil",                        GExp,   "dB", RxParamKind.Value),
        new(15, "exp_ratio",        1f,    4f,     2f,    "Ratio",                        GExp,   ":1", RxParamKind.Value),
        new(16, "exp_range_db",     0f,    40f,    12f,   "Atténuation max",              GExp,   "dB", RxParamKind.Value),
        new(17, "exp_hyst_db",      0f,    12f,    4f,    "Hystérésis",                   GExp,   "dB", RxParamKind.Value),
        new(18, "exp_attack_ms",    0.5f,  50f,    3f,    "Attaque",                      GExp,   "ms", RxParamKind.Value),
        new(19, "exp_hold_ms",      0f,    500f,   150f,  "Maintien",                     GExp,   "ms", RxParamKind.Value),
        new(20, "exp_release_ms",   20f,   2000f,  250f,  "Relâchement",                  GExp,   "ms", RxParamKind.Value),
        new(21, "deess_enabled",    0f,    1f,     1f,    "De-esser",                     GDeess, "",   RxParamKind.Toggle),
        new(22, "deess_freq_hz",    4000f, 10000f, 6500f, "Fréquence",                    GDeess, "Hz", RxParamKind.Value),
        new(23, "deess_thresh_db",  -30f,  0f,     -14f,  "Seuil (relatif)",              GDeess, "dB", RxParamKind.Value),
        new(24, "deess_range_db",   0f,    20f,    6f,    "Réduction max",                GDeess, "dB", RxParamKind.Value),
        new(25, "eq_preset",        0f,    3f,     0f,    "Couleur de voix",              GEq,    "",   RxParamKind.Choice, EqPresetNames),
        new(26, "eq_amount",        0f,    1.5f,   1f,    "Intensité",                    GEq,    "",   RxParamKind.Value),
        new(27, "comp_enabled",     0f,    1f,     1f,    "Compresseur",                  GComp,  "",   RxParamKind.Toggle),
        new(28, "comp_thresh_db",   -50f,  0f,     -22f,  "Seuil",                        GComp,  "dB", RxParamKind.Value),
        new(29, "comp_ratio",       1f,    20f,    3f,    "Ratio",                        GComp,  ":1", RxParamKind.Value),
        new(30, "comp_knee_db",     0f,    24f,    6f,    "Genou",                        GComp,  "dB", RxParamKind.Value),
        new(31, "comp_attack_ms",   0.5f,  100f,   8f,    "Attaque",                      GComp,  "ms", RxParamKind.Value),
        new(32, "comp_release_ms",  20f,   1000f,  150f,  "Relâchement",                  GComp,  "ms", RxParamKind.Value),
        new(33, "comp_auto_makeup", 0f,    1f,     1f,    "Compensation automatique",     GComp,  "",   RxParamKind.Toggle),
        new(34, "comp_makeup_db",   0f,    24f,    0f,    "Gain de compensation",         GComp,  "dB", RxParamKind.Value),
        new(35, "agc_enabled",      0f,    1f,     0f,    "Gain automatique (AGC)",       GAgc,   "",   RxParamKind.Toggle),
        new(36, "agc_target_db",    -40f,  -10f,   -20f,  "Niveau cible",                 GAgc,   "dB", RxParamKind.Value),
        new(37, "agc_max_gain_db",  0f,    30f,    12f,   "Gain max",                     GAgc,   "dB", RxParamKind.Value),
        new(38, "lim_enabled",      0f,    1f,     1f,    "Limiteur",                     GLim,   "",   RxParamKind.Toggle),
        new(39, "lim_ceiling_db",   -12f,  0f,     -1f,   "Plafond",                      GLim,   "dB", RxParamKind.Value),
        new(40, "lim_release_ms",   5f,    500f,   60f,   "Relâchement",                  GLim,   "ms", RxParamKind.Value),
    };

    /// <summary>Preset values (rxvoice\src\params.rs preset_values). Applied after defaults, before overrides.</summary>
    public static readonly IReadOnlyDictionary<uint, float>[] PresetValues =
    {
        new Dictionary<uint, float> // LEGER
        {
            [NsEnabled] = 1f, [NsAttenLimDb] = 20f, [NsPostfilter] = 0f,
            [ExpEnabled] = 1f, [ExpThreshDb] = -55f, [ExpRatio] = 1.5f, [ExpRangeDb] = 6f,
            [DeessEnabled] = 1f, [DeessThreshDb] = -12f, [DeessRangeDb] = 4f,
            [CompEnabled] = 1f, [CompThreshDb] = -20f, [CompRatio] = 2f, [CompKneeDb] = 8f,
            [CompAttackMs] = 10f, [CompReleaseMs] = 180f,
        },
        new Dictionary<uint, float> // NORMAL
        {
            [NsEnabled] = 1f, [NsAttenLimDb] = 40f, [NsPostfilter] = 0.02f,
            [ExpEnabled] = 1f, [ExpThreshDb] = -50f, [ExpRatio] = 2f, [ExpRangeDb] = 12f,
            [DeessEnabled] = 1f, [DeessThreshDb] = -14f, [DeessRangeDb] = 6f,
            [CompEnabled] = 1f, [CompThreshDb] = -22f, [CompRatio] = 3f, [CompKneeDb] = 6f,
            [CompAttackMs] = 8f, [CompReleaseMs] = 150f,
        },
        new Dictionary<uint, float> // FORT
        {
            [NsEnabled] = 1f, [NsAttenLimDb] = 100f, [NsPostfilter] = 0.02f,
            [ExpEnabled] = 1f, [ExpThreshDb] = -45f, [ExpRatio] = 2.5f, [ExpRangeDb] = 20f,
            [DeessEnabled] = 1f, [DeessThreshDb] = -16f, [DeessRangeDb] = 8f,
            [CompEnabled] = 1f, [CompThreshDb] = -24f, [CompRatio] = 4f, [CompKneeDb] = 6f,
            [CompAttackMs] = 6f, [CompReleaseMs] = 120f,
        },
    };

    private static RxParamInfo[]? _table;
    public static string Source { get; private set; } = "table intégrée";

    /// <summary>Active table: from rxvoice_apo.dll when available, else <see cref="BuiltIn"/>.</summary>
    public static IReadOnlyList<RxParamInfo> All => _table ??= BuiltIn;

    public static RxParamInfo? Get(uint id) => id < All.Count ? All[(int)id] : null;

    public static RxParamInfo? ByName(string name)
    {
        foreach (var p in All)
            if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return p;
        return null;
    }

    /// <summary>Value rxvoice applies: override, else preset value, else library default.</summary>
    public static float Effective(uint id, int preset, IReadOnlyDictionary<uint, float> overrides)
    {
        if (overrides.TryGetValue(id, out float v)) return v;
        if (preset >= 0 && preset < PresetValues.Length && PresetValues[preset].TryGetValue(id, out v)) return v;
        return Get(id)?.Default ?? 0f;
    }

    // ------------------------------------------------------------------ P/Invoke on rxvoice_apo.dll

    /// <summary>
    /// Reads rxv_param_* from rxvoice_apo.dll (exports the rxvoice C API). Labels/groups
    /// stay from the built-in table (matched by name). Returns the table or null.
    /// </summary>
    public static unsafe RxParamInfo[]? ReadFromDll(string dllPath, out string? version)
    {
        version = null;
        if (!File.Exists(dllPath)) return null;
        if (!NativeLibrary.TryLoad(dllPath, out IntPtr h)) return null;
        // Keep the module loaded: rxv_param_name returns pointers into it.
        if (!NativeLibrary.TryGetExport(h, "rxv_param_count", out IntPtr pCount) ||
            !NativeLibrary.TryGetExport(h, "rxv_param_name", out IntPtr pName) ||
            !NativeLibrary.TryGetExport(h, "rxv_param_range", out IntPtr pRange))
            return null;
        var count = (delegate* unmanaged[Cdecl]<uint>)pCount;
        var name = (delegate* unmanaged[Cdecl]<uint, IntPtr>)pName;
        var range = (delegate* unmanaged[Cdecl]<uint, float*, float*, float*, int>)pRange;
        if (NativeLibrary.TryGetExport(h, "rxv_version", out IntPtr pVer))
            version = Marshal.PtrToStringAnsi(((delegate* unmanaged[Cdecl]<IntPtr>)pVer)());

        uint n = count();
        if (n == 0 || n > 1024) return null;
        var list = new RxParamInfo[n];
        for (uint i = 0; i < n; i++)
        {
            string nm = Marshal.PtrToStringAnsi(name(i)) ?? $"param_{i}";
            float mn = 0, mx = 0, def = 0;
            if (range(i, &mn, &mx, &def) != 0) return null;
            RxParamInfo? known = null;
            foreach (var b in BuiltIn) if (b.Name == nm) { known = b; break; }
            list[i] = known is null
                ? new RxParamInfo(i, nm, mn, mx, def, nm, "Autres", "", mx - mn == 1f && mn == 0f ? RxParamKind.Toggle : RxParamKind.Value)
                : known with { Id = i, Min = mn, Max = mx, Default = def };
        }
        return list;
    }

    /// <summary>Loads the table from the first rxvoice_apo.dll found (bundled copy first).</summary>
    public static void LoadFromDll(IEnumerable<string> candidates)
    {
        foreach (var path in candidates)
        {
            try
            {
                var t = ReadFromDll(path, out string? ver);
                if (t is { Length: Count })
                {
                    _table = t;
                    Source = $"{ver ?? "rxvoice"} ({Path.GetFileName(path)})";
                    return;
                }
            }
            catch (Exception ex)
            {
                RxVoiceService.Log?.Invoke("rxvoice params: " + ex.Message);
            }
        }
    }
}
