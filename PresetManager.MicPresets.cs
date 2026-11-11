using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using SonarGG.RxVoice;

namespace SonarGG;

/// <summary>rxvoice part of a SonarGG mic preset. Parameters are stored by NAME (stable across ids).</summary>
public sealed class RxVoicePresetData
{
    public bool Enabled { get; set; } = true;
    /// <summary>"leger" | "normal" | "fort" (same words as rxapo-ctl).</summary>
    public string Preset { get; set; } = "normal";
    public Dictionary<string, float> Params { get; set; } = new();
}

/// <summary>A SonarGG microphone preset: SonarGG's own DSP + rxvoice settings.</summary>
public sealed class MicPreset
{
    public string Name { get; set; } = "";
    public DateTime SavedAt { get; set; } = DateTime.Now;
    public bool NoiseGateEnabled { get; set; }
    public float NoiseGateDb { get; set; } = -44f;
    public bool CompressorEnabled { get; set; }
    public float CompressorDb { get; set; } = -18f;
    public bool HighPassEnabled { get; set; } = true;
    public RxVoicePresetData? RxVoice { get; set; }

    public override string ToString() => Name;
}

public static partial class PresetManager
{
    private static readonly string[] RxPresetWords = { "leger", "normal", "fort" };

    public static string MicPresetsPath { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SonarGG", "mic_presets.json");

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static List<MicPreset> LoadMicPresets()
    {
        try
        {
            if (!File.Exists(MicPresetsPath)) return new();
            return JsonSerializer.Deserialize<List<MicPreset>>(File.ReadAllText(MicPresetsPath), JsonOpts) ?? new();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("LoadMicPresets error: " + ex.Message);
            return new();
        }
    }

    private static void SaveAll(List<MicPreset> list)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(MicPresetsPath)!);
        string tmp = MicPresetsPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(list, JsonOpts));
        File.Move(tmp, MicPresetsPath, overwrite: true);
    }

    /// <summary>Adds or replaces (same name, case-insensitive).</summary>
    public static void SaveMicPreset(MicPreset preset)
    {
        var list = LoadMicPresets();
        list.RemoveAll(p => p.Name.Equals(preset.Name, StringComparison.OrdinalIgnoreCase));
        list.Add(preset);
        SaveAll(list.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList());
    }

    public static bool DeleteMicPreset(string name)
    {
        var list = LoadMicPresets();
        int n = list.RemoveAll(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (n > 0) SaveAll(list);
        return n > 0;
    }

    public static RxVoicePresetData ToPresetData(RxVoiceSettings s)
    {
        var d = new RxVoicePresetData { Enabled = s.Enabled, Preset = RxPresetWords[Math.Clamp(s.Preset, 0, 2)] };
        foreach (var kv in s.Overrides)
        {
            var info = RxVoiceParams.Get(kv.Key);
            if (info != null) d.Params[info.Name] = kv.Value;
        }
        return d;
    }

    /// <summary>Unknown parameter names are ignored, values clamped to the rxvoice range.</summary>
    public static RxVoiceSettings FromPresetData(RxVoicePresetData d)
    {
        int preset = Array.IndexOf(RxPresetWords, (d.Preset ?? "").ToLowerInvariant());
        var s = new RxVoiceSettings { Enabled = d.Enabled, Preset = preset < 0 ? RxApo.PresetNormal : preset };
        foreach (var kv in d.Params ?? new())
        {
            var info = RxVoiceParams.ByName(kv.Key);
            if (info != null) s.SetOverride(info.Id, info.Clamp(kv.Value));
        }
        return s;
    }
}
