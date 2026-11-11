using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Text;
using Microsoft.Win32;

namespace SonarGG.RxVoice;

/// <summary>Managed copy of RxApoSettings (enabled, preset, ordered overrides).</summary>
public sealed class RxVoiceSettings
{
    public bool Enabled { get; set; } = true;
    public int Preset { get; set; } = RxApo.PresetNormal;
    /// <summary>Overrides in application order (id -> value). Max <see cref="RxApo.MaxOverrides"/>.</summary>
    public List<KeyValuePair<uint, float>> Overrides { get; } = new();

    public RxVoiceSettings Clone()
    {
        var c = new RxVoiceSettings { Enabled = Enabled, Preset = Preset };
        c.Overrides.AddRange(Overrides);
        return c;
    }

    public Dictionary<uint, float> OverrideMap()
    {
        var d = new Dictionary<uint, float>();
        foreach (var kv in Overrides) d[kv.Key] = kv.Value; // last wins, like the APO
        return d;
    }

    public bool TryGetOverride(uint id, out float value)
    {
        for (int i = Overrides.Count - 1; i >= 0; i--)
            if (Overrides[i].Key == id) { value = Overrides[i].Value; return true; }
        value = 0;
        return false;
    }

    /// <summary>Same semantics as rxapo-ctl SetOverride (replace in place or append).</summary>
    public bool SetOverride(uint id, float value)
    {
        for (int i = 0; i < Overrides.Count; i++)
            if (Overrides[i].Key == id) { Overrides[i] = new(id, value); return true; }
        if (Overrides.Count >= RxApo.MaxOverrides) return false;
        Overrides.Add(new(id, value));
        return true;
    }

    public void RemoveOverride(uint id) => Overrides.RemoveAll(kv => kv.Key == id);

    public float Effective(uint id) => RxVoiceParams.Effective(id, Preset, OverrideMap());

    public bool SameAs(RxVoiceSettings o) =>
        Enabled == o.Enabled && Preset == o.Preset && Overrides.SequenceEqual(o.Overrides);

    internal static unsafe RxVoiceSettings FromRaw(in RxApoSettingsRaw raw)
    {
        var s = new RxVoiceSettings { Enabled = raw.Enabled != 0, Preset = raw.Preset <= 2 ? (int)raw.Preset : RxApo.PresetNormal };
        uint n = Math.Min(raw.OverrideCount, (uint)RxApo.MaxOverrides);
        for (int i = 0; i < n; i++)
        {
            var o = raw.GetOverride(i);
            s.Overrides.Add(new(o.Id, o.Value));
        }
        return s;
    }

    internal RxApoSettingsRaw ToRaw()
    {
        var raw = new RxApoSettingsRaw { Enabled = Enabled ? 1u : 0u, Preset = (uint)Math.Clamp(Preset, 0, 2) };
        int n = Math.Min(Overrides.Count, RxApo.MaxOverrides);
        for (int i = 0; i < n; i++) raw.SetOverride(i, Overrides[i].Key, Overrides[i].Value);
        raw.OverrideCount = (uint)n;
        return raw;
    }

    // ---------------------------------------------------------------- settings.txt (rxapo_shared.h format)

    /// <summary>Parser equivalent to rxapo_load_settings_file.</summary>
    public static RxVoiceSettings ParseSettingsText(string text)
    {
        var t = new RxVoiceSettings();
        if (text.Length > 8191) text = text[..8191];
        foreach (var rawLine in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var tok = rawLine.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (tok.Length == 0 || tok[0].StartsWith('#')) continue;
            if (tok[0] == "enabled" && tok.Length >= 2 && uint.TryParse(tok[1], out uint a)) t.Enabled = a != 0;
            else if (tok[0] == "preset" && tok.Length >= 2 && uint.TryParse(tok[1], out a) && a <= 2) t.Preset = (int)a;
            else if (tok[0] == "param" && tok.Length >= 3 && uint.TryParse(tok[1], out a) &&
                     float.TryParse(tok[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float v) &&
                     t.Overrides.Count < RxApo.MaxOverrides && a < RxVoiceParams.Count)
                t.Overrides.Add(new(a, v));
        }
        return t;
    }

    /// <summary>Same text rxapo-ctl writes (SaveSettingsFile).</summary>
    public string ToSettingsText()
    {
        var sb = new StringBuilder();
        sb.Append("# rxvoice APO settings (written by SonarGG)\r\n");
        sb.Append(CultureInfo.InvariantCulture, $"enabled {(Enabled ? 1 : 0)}\r\npreset {Math.Clamp(Preset, 0, 2)}\r\n");
        foreach (var kv in Overrides.Take(RxApo.MaxOverrides))
            sb.Append(CultureInfo.InvariantCulture,
                $"param {kv.Key} {kv.Value.ToString("G9", CultureInfo.InvariantCulture)} # {RxVoiceParams.Get(kv.Key)?.Name ?? "?"}\r\n");
        return sb.ToString();
    }
}

/// <summary>Snapshot of the APO status block + heartbeat.</summary>
public readonly record struct RxVoiceStatus(
    bool Mapped, bool Loaded, long HeartbeatAgeMs, long HeartbeatCount, int InstancesAlive, int InstancesLocked,
    bool HaveStatus, uint State, uint SampleRate, uint Channels, uint LastFrames, uint LatencySamples,
    float CpuPct, float CpuPeakPct, ulong ErrorCount, ulong ProcessCalls, RxvMeters Meters, string Where)
{
    public bool RxOk => (State & RxApo.StateRxOk) != 0;
    public bool Passthrough => (State & RxApo.StatePassthrough) != 0;
    public bool Bypassed => (State & RxApo.StateBypassed) != 0;
    public double LatencyMs => SampleRate == 0 ? 0 : LatencySamples * 1000.0 / SampleRate;
    public static RxVoiceStatus NotMapped => new() { Meters = SilentMeters() };

    public static RxvMeters SilentMeters() => new()
    {
        InPeakDb = -120, InRmsDb = -120, OutPeakDb = -120, OutRmsDb = -120, NoiseFloorDb = -120, NsLsnrDb = -120,
    };
}

/// <summary>
/// Controller for the rxvoice APO: reads/writes the shared memory
/// "Global\rxvoice_apo_v1" (fallback %ProgramData%\rxvoice-apo\shm_v1.bin) exactly like
/// rxapo-ctl, and persists settings to settings.txt (read by the APO when audiodg starts).
/// Never creates the named section (the APO does), never writes HKLM.
/// </summary>
public sealed unsafe class RxVoiceService : IDisposable
{
    public static Action<string>? Log { get; set; }

    public const string Clsid = "{9D47ECE5-1D24-4C2C-9B6C-A3AACB6FC62A}";
    /// <summary>A heartbeat older than this means no stream is being processed (same as rxapo-ctl).</summary>
    public const long HeartbeatFreshMs = 2000;

    private readonly string _shmName;
    private readonly string _dataDir;
    private MemoryMappedFile? _mmf;
    private MemoryMappedViewAccessor? _view;
    private FileStream? _file;
    private byte* _base;
    private RxApoSharedRaw* _sh;
    private string _where = "";
    private ulong _lastOpenAttempt;
    private RxVoiceSettings? _pendingFileSave;
    private System.Threading.Timer? _saveTimer;
    private readonly object _saveLock = new();

    public string InstallDir { get; }
    public string DataDir => _dataDir;
    public string SettingsPath => Path.Combine(_dataDir, RxApo.SettingsFileName);

    /// <summary>Test hook: replaces the files+registry install probe.</summary>
    public Func<bool>? InstalledProbe { get; set; }
    /// <summary>Test hook: replaces GetTickCount64.</summary>
    public Func<ulong> Clock { get; set; } = RxApo.GetTickCount64;
    /// <summary>Delay before settings.txt is rewritten after a change (debounce for sliders).</summary>
    public int FileSaveDelayMs { get; set; } = 400;

    public RxVoiceService(string? shmName = null, string? dataDir = null, string? installDir = null)
    {
        _shmName = shmName ?? RxApo.ShmName();
        _dataDir = dataDir ?? RxApo.DataDir();
        InstallDir = installDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "rxvoice-apo");
    }

    // ------------------------------------------------------------------ install state (read-only)

    /// <summary>Files in Program Files + COM registration (HKLM, read only) present.</summary>
    public bool IsInstalled
    {
        get
        {
            if (InstalledProbe != null) return InstalledProbe();
            try
            {
                string dll = Path.Combine(InstallDir, "rxvoice_apo.dll");
                if (!File.Exists(dll)) return false;
                using var k = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Classes\CLSID\{Clsid}\InprocServer32", false);
                using var a = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Classes\AudioEngine\AudioProcessingObjects\{Clsid}", false);
                return k?.GetValue("") is string path && File.Exists(path) && a != null;
            }
            catch { return false; }
        }
    }

    /// <summary>
    /// Which FX slot of the capture endpoint holds the rxvoice CLSID ("MFX", "SFX") or null.
    /// Reads HKLM MMDevices (read only). <paramref name="endpointId"/> = MMDevice.ID.
    /// </summary>
    public static string? InstalledSlot(string endpointId)
    {
        try
        {
            var m = System.Text.RegularExpressions.Regex.Match(endpointId ?? "", @"\{([0-9a-fA-F-]{36})\}\s*$");
            if (!m.Success) return null;
            string sub = $@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Capture\{{{m.Groups[1].Value.ToLowerInvariant()}}}\FxProperties";
            using var k = Registry.LocalMachine.OpenSubKey(sub, false);
            if (k == null) return null;
            const string fx = "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d}";
            if (string.Equals(k.GetValue(fx + ",6") as string, Clsid, StringComparison.OrdinalIgnoreCase)) return "MFX";
            if (string.Equals(k.GetValue(fx + ",5") as string, Clsid, StringComparison.OrdinalIgnoreCase)) return "SFX";
            return null;
        }
        catch { return null; }
    }

    // ------------------------------------------------------------------ mapping

    public bool IsMapped => _sh != null;

    /// <summary>rxapo_map_open: open-only. Throttled to one attempt per second unless forced.</summary>
    public bool TryOpen(bool force = false)
    {
        if (_sh != null) return true;
        ulong now = Clock();
        if (!force && _lastOpenAttempt != 0 && now - _lastOpenAttempt < 1000) return false;
        _lastOpenAttempt = now;
        try
        {
            try
            {
                _mmf = MemoryMappedFile.OpenExisting(_shmName, MemoryMappedFileRights.ReadWrite);
                _where = _shmName;
            }
            catch (Exception ex) when (ex is FileNotFoundException or UnauthorizedAccessException or IOException)
            {
                // like rxapo_map_open: any failure on the named section -> file-backed fallback
                string path = Path.Combine(_dataDir, RxApo.ShmFileName);
                if (!File.Exists(path)) return false;
                _file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite,
                    FileShare.ReadWrite | FileShare.Delete);
                if (_file.Length < RxApo.SharedSize) { CloseMapping(); return false; }
                _mmf = MemoryMappedFile.CreateFromFile(_file, null, RxApo.SharedSize,
                    MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: true);
                _where = path;
            }
            _view = _mmf.CreateViewAccessor(0, RxApo.SharedSize, MemoryMappedFileAccess.ReadWrite);
            byte* p = null;
            _view.SafeMemoryMappedViewHandle.AcquirePointer(ref p);
            _base = p;
            _sh = (RxApoSharedRaw*)(p + _view.PointerOffset);
            if (!RxApo.ContentsValid(_sh))
            {
                Log?.Invoke($"rxvoice: memoire partagee {_where} invalide (version/taille differente)");
                CloseMapping();
                return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Log?.Invoke("rxvoice: ouverture SHM impossible: " + ex.Message);
            CloseMapping();
            return false;
        }
    }

    private void CloseMapping()
    {
        if (_base != null && _view != null)
        {
            try { _view.SafeMemoryMappedViewHandle.ReleasePointer(); } catch { }
        }
        _base = null;
        _sh = null;
        _view?.Dispose(); _view = null;
        _mmf?.Dispose(); _mmf = null;
        _file?.Dispose(); _file = null;
    }

    // ------------------------------------------------------------------ status

    public RxVoiceStatus ReadStatus()
    {
        if (_sh == null && !TryOpen()) return RxVoiceStatus.NotMapped;
        var sh = _sh;
        bool have = RxApo.SeqRead(&sh->StatusSeq, &sh->Status, out RxApoStatusRaw st, out _, attempts: 200);
        long hb = System.Threading.Volatile.Read(ref sh->HeartbeatTickMs);
        long age = hb != 0 ? (long)(Clock() - (ulong)hb) : -1;
        bool loaded = age >= 0 && age < HeartbeatFreshMs;
        return new RxVoiceStatus(
            Mapped: true, Loaded: loaded, HeartbeatAgeMs: age,
            HeartbeatCount: System.Threading.Volatile.Read(ref sh->HeartbeatCount),
            InstancesAlive: System.Threading.Volatile.Read(ref sh->InstancesAlive),
            InstancesLocked: System.Threading.Volatile.Read(ref sh->InstancesLocked),
            HaveStatus: have, State: st.State, SampleRate: st.SampleRate, Channels: st.Channels,
            LastFrames: st.LastFrames, LatencySamples: st.LatencySamples, CpuPct: st.CpuPct,
            CpuPeakPct: st.CpuPeakPct, ErrorCount: st.ErrorCount, ProcessCalls: st.ProcessCalls,
            Meters: have ? st.Meters : RxVoiceStatus.SilentMeters(), Where: _where);
    }

    /// <summary>APO streaming (heartbeat younger than 2 s).</summary>
    public bool IsLoaded => ReadStatus().Loaded;

    // ------------------------------------------------------------------ settings

    /// <summary>rxapo-ctl LoadCurrent: SHM if mapped, else settings.txt, else defaults.</summary>
    public RxVoiceSettings GetSettings()
    {
        if (_sh != null || TryOpen())
        {
            var sh = _sh;
            if (RxApo.SeqRead(&sh->SettingsSeq, &sh->Settings, out RxApoSettingsRaw raw, out _))
                return RxVoiceSettings.FromRaw(raw);
        }
        try
        {
            if (File.Exists(SettingsPath))
            {
                using var fs = new FileStream(SettingsPath, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                var buf = new byte[8191];
                int n = fs.Read(buf, 0, buf.Length);
                return RxVoiceSettings.ParseSettingsText(Encoding.ASCII.GetString(buf, 0, n));
            }
        }
        catch (Exception ex) { Log?.Invoke("rxvoice: lecture settings.txt: " + ex.Message); }
        return new RxVoiceSettings();
    }

    /// <summary>
    /// rxapo-ctl Commit: writes the settings block under the seqlock (applied live by the
    /// APO on its next 10 ms call) and schedules settings.txt. Returns true if applied live.
    /// </summary>
    public bool Apply(RxVoiceSettings s, bool saveFile = true)
    {
        bool live = false;
        if (_sh != null || TryOpen(force: true))
        {
            var sh = _sh;
            var raw = s.ToRaw();
            long tok = RxApo.SeqBeginBlocking(&sh->SettingsSeq, 200);
            sh->Settings = raw;
            RxApo.SeqEnd(&sh->SettingsSeq, tok);
            live = true;
        }
        if (saveFile) ScheduleFileSave(s.Clone());
        return live;
    }

    /// <summary>Read-modify-write helper.</summary>
    public RxVoiceSettings Update(Action<RxVoiceSettings> change)
    {
        var s = GetSettings();
        change(s);
        Apply(s);
        return s;
    }

    public bool Enabled
    {
        get => GetSettings().Enabled;
        set => Update(s => s.Enabled = value);
    }

    /// <summary>0 Léger, 1 Normal, 2 Fort.</summary>
    public int Preset
    {
        get => GetSettings().Preset;
        set => Update(s => s.Preset = Math.Clamp(value, 0, 2));
    }

    /// <summary>Effective value (override, else preset, else default).</summary>
    public float GetParam(uint id) => GetSettings().Effective(id);

    /// <summary>Sets an override, clamped to the rxvoice range.</summary>
    public void SetParam(uint id, float value)
    {
        var info = RxVoiceParams.Get(id) ?? throw new ArgumentOutOfRangeException(nameof(id));
        Update(s => s.SetOverride(id, info.Clamp(value)));
    }

    public void ResetParam(uint id) => Update(s => s.RemoveOverride(id));
    public void ResetAll() => Update(s => s.Overrides.Clear());

    // Key parameters exposed to the UI ------------------------------------------------

    /// <summary>ns_atten_lim_db: max noise attenuation (100 = unlimited).</summary>
    public float AttenuationLimitDb { get => GetParam(RxVoiceParams.NsAttenLimDb); set => SetParam(RxVoiceParams.NsAttenLimDb, value); }
    public bool AgcEnabled { get => GetParam(RxVoiceParams.AgcEnabled) >= 0.5f; set => SetParam(RxVoiceParams.AgcEnabled, value ? 1 : 0); }
    public float AgcTargetDb { get => GetParam(RxVoiceParams.AgcTargetDb); set => SetParam(RxVoiceParams.AgcTargetDb, value); }
    /// <summary>0 Neutre, 1 Clair, 2 Chaud, 3 Radio.</summary>
    public int EqPreset { get => (int)MathF.Round(GetParam(RxVoiceParams.EqPreset)); set => SetParam(RxVoiceParams.EqPreset, value); }
    public bool ExpanderEnabled { get => GetParam(RxVoiceParams.ExpEnabled) >= 0.5f; set => SetParam(RxVoiceParams.ExpEnabled, value ? 1 : 0); }
    public bool DeesserEnabled { get => GetParam(RxVoiceParams.DeessEnabled) >= 0.5f; set => SetParam(RxVoiceParams.DeessEnabled, value ? 1 : 0); }
    public float OutputGainDb { get => GetParam(RxVoiceParams.OutputGainDb); set => SetParam(RxVoiceParams.OutputGainDb, value); }

    /// <summary>Compressor amount 0..1 (0 = off). Maps to comp_enabled / comp_ratio / comp_thresh_db.</summary>
    public float CompressorAmount
    {
        get => CompressorAmountOf(GetSettings());
        set => Update(s => SetCompressorAmount(s, value));
    }

    public static float CompressorAmountOf(RxVoiceSettings s)
    {
        if (s.Effective(RxVoiceParams.CompEnabled) < 0.5f) return 0f;
        return Math.Clamp((s.Effective(RxVoiceParams.CompRatio) - 1.5f) / 4.5f, 0.01f, 1f);
    }

    public static void SetCompressorAmount(RxVoiceSettings s, float amount)
    {
        amount = Math.Clamp(amount, 0f, 1f);
        if (amount <= 0.005f) { s.SetOverride(RxVoiceParams.CompEnabled, 0); return; }
        s.SetOverride(RxVoiceParams.CompEnabled, 1);
        s.SetOverride(RxVoiceParams.CompRatio, MathF.Round((1.5f + 4.5f * amount) * 100f) / 100f);
        s.SetOverride(RxVoiceParams.CompThreshDb, MathF.Round(-14f - 16f * amount));
    }

    // ------------------------------------------------------------------ settings.txt

    private void ScheduleFileSave(RxVoiceSettings s)
    {
        lock (_saveLock)
        {
            _pendingFileSave = s;
            if (FileSaveDelayMs <= 0) { FlushFileSave(); return; }
            _saveTimer ??= new System.Threading.Timer(_ => FlushFileSave());
            _saveTimer.Change(FileSaveDelayMs, System.Threading.Timeout.Infinite);
        }
    }

    /// <summary>Writes the pending settings.txt now (tmp + replace, like rxapo-ctl). Only when the data dir exists (APO installed).</summary>
    public bool FlushFileSave()
    {
        RxVoiceSettings? s;
        lock (_saveLock) { s = _pendingFileSave; _pendingFileSave = null; }
        if (s == null) return true;
        try
        {
            if (!Directory.Exists(_dataDir)) return false; // created by install.ps1 with the right ACL
            string tmp = SettingsPath + ".tmp";
            File.WriteAllText(tmp, s.ToSettingsText(), Encoding.ASCII);
            File.Move(tmp, SettingsPath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            Log?.Invoke("rxvoice: ecriture settings.txt impossible: " + ex.Message);
            return false;
        }
    }

    public void Dispose()
    {
        lock (_saveLock) { _saveTimer?.Dispose(); _saveTimer = null; }
        FlushFileSave();
        CloseMapping();
    }
}
