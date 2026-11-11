using System;
using System.Globalization;

namespace SonarGG.RxVoice;

public enum RxPhase
{
    BundleMissing,     // drivers\rxvoice absent from the SonarGG folder
    NotInstalled,
    Installing,
    WaitingForStream,  // installed, no mic stream open yet
    NeedsCompat,       // installed, mic open for a while, APO still not loaded -> offer SFX
    Active,            // loaded + processing
    Bypassed,          // loaded, toggle off
    Fallback,          // loaded but rxvoice failed (passthrough)
}

public sealed record RxUiState(
    RxPhase Phase, string StatusText, string StatusColor, bool ShowInstall, bool ShowUninstall,
    bool ShowCompatOffer, bool ControlsEnabled, bool SuppressMicEngineDsp);

/// <summary>Pure decision logic of the rxvoice panel (unit-tested against a fake SHM).</summary>
public static class RxVoiceUiLogic
{
    /// <summary>Mic stream must have been open this long without a heartbeat before offering SFX.</summary>
    public static readonly TimeSpan CompatDelay = TimeSpan.FromSeconds(8);

    public const string Green = "#10B981", Orange = "#F59E0B", Red = "#EF4444", Grey = "#64748B", Blue = "#6366F1";

    public static RxUiState Compute(bool bundlePresent, bool installed, bool installing, RxVoiceStatus st,
        bool settingsEnabled, bool micOpen, TimeSpan micOpenFor, string? currentSlot)
    {
        var ci = CultureInfo.GetCultureInfo("fr-FR");
        if (installing)
            return new(RxPhase.Installing, "Installation en cours… (fenêtre administrateur Windows)", Blue,
                false, false, false, false, false);

        if (!installed && !st.Loaded)
        {
            if (!bundlePresent)
                return new(RxPhase.BundleMissing, "Non installé · fichiers rxvoice absents du dossier SonarGG (drivers\\rxvoice)", Red,
                    false, false, false, false, false);
            return new(RxPhase.NotInstalled, "Non installé", Grey, true, false, false, false, false);
        }

        if (st.Loaded)
        {
            string fmt = st.SampleRate > 0
                ? string.Format(ci, " · {0:0.#} kHz · latence {1:0} ms", st.SampleRate / 1000.0, st.LatencyMs)
                : "";
            string cpu = string.Format(ci, "CPU {0:0.0} %", st.CpuPct);
            if (st.Passthrough || (st.HaveStatus && !st.RxOk))
                return new(RxPhase.Fallback, $"Installé · ERREUR moteur (signal brut transmis) · {cpu}", Red,
                    false, true, false, true, false);
            if (!settingsEnabled || st.Bypassed)
                return new(RxPhase.Bypassed, $"Installé · Désactivé (bypass){fmt}", Orange,
                    false, true, false, true, false);
            return new(RxPhase.Active, $"Installé · Actif · {cpu}{fmt}", Green,
                false, true, false, true, true);
        }

        // installed, not processing. SonarGG's own DSP stays suppressed while the APO is configured
        // on the endpoint and enabled (stable: does not flap when no stream is open).
        bool suppress = settingsEnabled && currentSlot != null;
        string slot = currentSlot != null ? $" ({currentSlot})" : "";
        if (micOpen && micOpenFor >= CompatDelay && !string.Equals(currentSlot, "SFX", StringComparison.OrdinalIgnoreCase))
            return new(RxPhase.NeedsCompat,
                $"Installé{slot} · non chargé alors que le micro est ouvert depuis {micOpenFor.TotalSeconds:0} s", Orange,
                false, true, true, true, suppress);
        string hint = micOpen
            ? "Installé" + slot + " · démarrage… (micro ouvert)"
            : "Installé" + slot + " · en attente d'un flux micro (ouvrez Discord ou « Ouvrir le micro »)";
        return new(RxPhase.WaitingForStream, hint, Orange, false, true, false, true, suppress);
    }

    /// <summary>dBFS -> 0..1 for a bar meter (floor..0 dB).</summary>
    public static double DbToMeter(float db, float floorDb = -60f)
    {
        if (!float.IsFinite(db) || db <= floorDb) return 0;
        if (db >= 0) return 1;
        return (db - floorDb) / -floorDb;
    }

    /// <summary>Reduction amount (dB, positive) -> 0..1 over <paramref name="fullScaleDb"/>.</summary>
    public static double ReductionToMeter(float db, float fullScaleDb)
    {
        if (!float.IsFinite(db)) return 0;
        return Math.Clamp(Math.Abs(db) / fullScaleDb, 0, 1);
    }

    /// <summary>Exponential smoothing step for 60 fps meters fed at ~30 Hz (fast attack, slow release).</summary>
    public static double Smooth(double current, double target, double attack = 0.6, double release = 0.15) =>
        current + (target - current) * (target > current ? attack : release);

    public static string AttenuationText(float db) =>
        db >= 99.5f ? "Maximale" : string.Format(CultureInfo.GetCultureInfo("fr-FR"), "{0:0} dB", db);

    public static string FormatValue(RxParamInfo p, float v)
    {
        var ci = CultureInfo.GetCultureInfo("fr-FR");
        return p.Kind switch
        {
            RxParamKind.Toggle => v >= 0.5f ? "Oui" : "Non",
            RxParamKind.Choice when p.Choices != null => p.Choices[Math.Clamp((int)MathF.Round(v), 0, p.Choices.Length - 1)],
            _ => (p.Max - p.Min) <= 0.1f
                ? v.ToString("0.000", ci) + (p.Unit.Length > 0 ? " " + p.Unit : "")
                : v.ToString(Math.Abs(p.Max - p.Min) >= 100 ? "0" : "0.0", ci) + (p.Unit.Length > 0 ? " " + p.Unit : ""),
        };
    }
}
