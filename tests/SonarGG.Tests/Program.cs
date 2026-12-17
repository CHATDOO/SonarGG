using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using SonarGG;
using SonarGG.RxVoice;

namespace SonarGG.Tests;

internal sealed class SkipException : Exception
{
    public SkipException(string m) : base(m) { }
}

internal static unsafe class Program
{
    private delegate void StatusFill(RxApoStatusRaw* st);
    private static int _fail, _ok, _skip;
    private static string RepoRoot = "";
    private static string? RxVoiceRoot;

    private static int Main()
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        RepoRoot = FindRepoRoot();
        string? env = Environment.GetEnvironmentVariable("RXVOICE_DIR");
        string sibling = Path.GetFullPath(Path.Combine(RepoRoot, "..", "rxvoice"));
        RxVoiceRoot = !string.IsNullOrEmpty(env) && Directory.Exists(env) ? env : Directory.Exists(sibling) ? sibling : null;
        Console.WriteLine($"SonarGG tests - repo {RepoRoot}, rxvoice {RxVoiceRoot ?? "(absent)"}");

        // ---- layout / table checks against the C side
        Run("layout: C# structs == MSVC offsetof (rxapo_shared.h)", LayoutMatchesMsvc);
        Run("layout: C# sizes / pointer offsets", LayoutSelfConsistent);
        Run("layout: vendored C headers == rxvoice sources", VendoredHeadersUpToDate);
        Run("params: table == `rxapo-ctl params`", ParamsMatchCtl);
        Run("params: table == rxv_param_* (P/Invoke rxvoice_apo.dll)", ParamsMatchPInvoke);
        Run("params: preset values == rxvoice params.rs", PresetValuesMatchRust);

        // ---- shared memory against a fake APO section
        Run("shm: open fake section, heartbeat freshness -> IsLoaded", FakeShmHeartbeat);
        Run("shm: status + meters read through the seqlock", FakeShmStatus);
        Run("shm: settings write = rxapo-ctl layout, seq even +2, settings.txt", FakeShmSettingsWrite);
        Run("shm: seqlock torn read refused, dead writer lock stolen", SeqlockBehaviour);
        Run("shm: wrong version refused", FakeShmWrongVersion);
        Run("shm: file-backed fallback (shm_v1.bin)", FileFallback);
        Run("shm: no APO -> settings.txt / defaults, nothing created", NoApo);
        Run("settings.txt: parse/format round trip (rxapo_load_settings_file rules)", SettingsTextRoundTrip);

        // ---- UI logic
        Run("ui: phases from fake SHM (installed/active/bypass/fallback/compat)", UiPhases);
        Run("ui: compressor amount mapping, effective values", CompressorAmount);
        Run("ui: meter scaling", Meters);
        Run("mic engine: own gate/compressor off while rxvoice active, restored after", MicEngineDoubleProcessing);

        Run("ui: MainWindow rxvoice card on a fake SHM (not shown, no Loaded side effects), PNG", MainWindowSmoke);

        // ---- presets
        Run("presets: rxvoice settings saved/loaded in SonarGG mic presets", Presets);

        // ---- installer (dry-run only)
        Run("installer: arguments / wrapper command", InstallerArgs);
        Run("installer: bundled install.ps1 -DryRun from SonarGG output", InstallerDryRun);
        Run("installer: bundled uninstall.ps1 -DryRun", UninstallerDryRun);

        Console.WriteLine($"\n{_ok} OK, {_fail} FAIL, {_skip} SKIP");
        return _fail;
    }

    // ===================================================================== harness

    private static void Run(string name, Action t)
    {
        try
        {
            t();
            _ok++;
            Console.WriteLine($"  [OK]   {name}");
        }
        catch (SkipException s)
        {
            _skip++;
            Console.WriteLine($"  [SKIP] {name} - {s.Message}");
        }
        catch (Exception ex)
        {
            _fail++;
            Console.WriteLine($"  [FAIL] {name}\n         {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void Eq<T>(T expected, T actual, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"{what}: attendu {expected}, obtenu {actual}");
    }

    private static void True(bool c, string what)
    {
        if (!c) throw new Exception(what);
    }

    private static string FindRepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !File.Exists(Path.Combine(d.FullName, "SonarGG.csproj"))) d = d.Parent;
        return d?.FullName ?? throw new Exception("SonarGG.csproj introuvable");
    }

    private static string NativeDir => Path.Combine(RepoRoot, "tests", "native");

    // ===================================================================== layout

    private static Dictionary<string, long> CsLayout()
    {
        var d = new Dictionary<string, long>();
        RxApoSharedRaw sh = default;
        byte* b = (byte*)&sh;
        d["magic"] = RxApo.Magic;
        d["version"] = RxApo.Version;
        d["max_overrides"] = RxApo.MaxOverrides;
        d["param_count"] = RxVoiceParams.Count;
        d["sizeof.RxApoOverride"] = sizeof(RxApoOverride);
        d["sizeof.RxApoSettings"] = sizeof(RxApoSettingsRaw);
        d["sizeof.RxvMeters"] = sizeof(RxvMeters);
        d["sizeof.RxApoStatus"] = sizeof(RxApoStatusRaw);
        d["sizeof.RxApoShared"] = sizeof(RxApoSharedRaw);

        RxApoOverride o = default;
        d["RxApoOverride.id"] = (byte*)&o.Id - (byte*)&o;
        d["RxApoOverride.value"] = (byte*)&o.Value - (byte*)&o;

        RxApoSettingsRaw s = default;
        byte* sb = (byte*)&s;
        d["RxApoSettings.enabled"] = (byte*)&s.Enabled - sb;
        d["RxApoSettings.preset"] = (byte*)&s.Preset - sb;
        d["RxApoSettings.override_count"] = (byte*)&s.OverrideCount - sb;
        d["RxApoSettings.overrides"] = (byte*)s.Overrides - sb;

        RxvMeters m = default;
        byte* mb = (byte*)&m;
        string[] mn = { "in_peak_db", "in_rms_db", "out_peak_db", "out_rms_db", "gr_expander_db", "gr_deesser_db",
            "gr_compressor_db", "gr_limiter_db", "gr_total_db", "noise_floor_db", "ns_reduction_db", "ns_lsnr_db",
            "agc_gain_db", "voice_active", "underruns", "ns_errors" };
        float*[] mp = { &m.InPeakDb, &m.InRmsDb, &m.OutPeakDb, &m.OutRmsDb, &m.GrExpanderDb, &m.GrDeesserDb,
            &m.GrCompressorDb, &m.GrLimiterDb, &m.GrTotalDb, &m.NoiseFloorDb, &m.NsReductionDb, &m.NsLsnrDb,
            &m.AgcGainDb, &m.VoiceActive, &m.Underruns, &m.NsErrors };
        for (int i = 0; i < mn.Length; i++) d["RxvMeters." + mn[i]] = (byte*)mp[i] - mb;

        RxApoStatusRaw st = default;
        byte* tb = (byte*)&st;
        d["RxApoStatus.pid"] = (byte*)&st.Pid - tb;
        d["RxApoStatus.state"] = (byte*)&st.State - tb;
        d["RxApoStatus.sample_rate"] = (byte*)&st.SampleRate - tb;
        d["RxApoStatus.channels"] = (byte*)&st.Channels - tb;
        d["RxApoStatus.max_frames"] = (byte*)&st.MaxFrames - tb;
        d["RxApoStatus.last_frames"] = (byte*)&st.LastFrames - tb;
        d["RxApoStatus.latency_samples"] = (byte*)&st.LatencySamples - tb;
        d["RxApoStatus.process_calls"] = (byte*)&st.ProcessCalls - tb;
        d["RxApoStatus.error_count"] = (byte*)&st.ErrorCount - tb;
        d["RxApoStatus.cpu_pct"] = (byte*)&st.CpuPct - tb;
        d["RxApoStatus.cpu_peak_pct"] = (byte*)&st.CpuPeakPct - tb;
        d["RxApoStatus.applied_settings_seq"] = (byte*)&st.AppliedSettingsSeq - tb;
        d["RxApoStatus.meters"] = (byte*)&st.Meters - tb;

        d["RxApoShared.magic"] = (byte*)&sh.Magic - b;
        d["RxApoShared.version"] = (byte*)&sh.Version - b;
        d["RxApoShared.size"] = (byte*)&sh.Size - b;
        d["RxApoShared.settings_seq"] = (byte*)&sh.SettingsSeq - b;
        d["RxApoShared.settings"] = (byte*)&sh.Settings - b;
        d["RxApoShared.status_seq"] = (byte*)&sh.StatusSeq - b;
        d["RxApoShared.status"] = (byte*)&sh.Status - b;
        d["RxApoShared.heartbeat_tick_ms"] = (byte*)&sh.HeartbeatTickMs - b;
        d["RxApoShared.heartbeat_count"] = (byte*)&sh.HeartbeatCount - b;
        d["RxApoShared.lock_tick_ms"] = (byte*)&sh.LockTickMs - b;
        d["RxApoShared.instances_alive"] = (byte*)&sh.InstancesAlive - b;
        d["RxApoShared.instances_locked"] = (byte*)&sh.InstancesLocked - b;
        return d;
    }

    private static string? FindVcVars()
    {
        string vswhere = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            @"Microsoft Visual Studio\Installer\vswhere.exe");
        if (!File.Exists(vswhere)) return null;
        var psi = new ProcessStartInfo(vswhere, "-latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath")
        { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        using var p = Process.Start(psi)!;
        string vs = p.StandardOutput.ReadToEnd().Trim().Split('\n').FirstOrDefault()?.Trim() ?? "";
        p.WaitForExit();
        string bat = Path.Combine(vs, @"VC\Auxiliary\Build\vcvars64.bat");
        return File.Exists(bat) ? bat : null;
    }

    private static void LayoutMatchesMsvc()
    {
        string? vcvars = FindVcVars();
        if (vcvars == null)
        {
            if (Environment.GetEnvironmentVariable("RXVOICE_REQUIRE_MSVC") == "1") throw new Exception("MSVC introuvable");
            throw new SkipException("MSVC (vswhere/vcvars64) introuvable");
        }
        string outDir = Path.Combine(Path.GetTempPath(), "sonargg_rxlayout_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(outDir);
        try
        {
            string src = Path.Combine(NativeDir, "rxapo_layout.cpp");
            string inc = Path.Combine(NativeDir, "include");
            string exe = Path.Combine(outDir, "rxapo_layout.exe");
            string cmd = $"/c \"\"{vcvars}\" >nul 2>&1 && cl /nologo /EHsc /std:c++17 /DUNICODE /D_UNICODE /DWIN32_LEAN_AND_MEAN /DNOMINMAX " +
                         $"/I\"{inc}\" \"{src}\" /Fo\"{outDir}\\\\\" /Fe\"{exe}\"\"";
            var psi = new ProcessStartInfo("cmd.exe", cmd) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            using (var p = Process.Start(psi)!)
            {
                string o = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
                p.WaitForExit();
                if (p.ExitCode != 0 || !File.Exists(exe)) throw new Exception("compilation MSVC echouee:\n" + o);
            }
            var run = new ProcessStartInfo(exe) { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
            var c = new Dictionary<string, long>();
            using (var p = Process.Start(run)!)
            {
                foreach (var line in p.StandardOutput.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    var parts = line.Trim().Split(' ');
                    c[parts[0]] = long.Parse(parts[1], CultureInfo.InvariantCulture);
                }
                p.WaitForExit();
            }
            var cs = CsLayout();
            True(c.Count >= 50, $"sortie MSVC incomplete ({c.Count} lignes)");
            var diffs = c.Where(kv => !cs.TryGetValue(kv.Key, out long v) || v != kv.Value)
                         .Select(kv => $"{kv.Key}: C={kv.Value} C#={(cs.TryGetValue(kv.Key, out long v) ? v.ToString() : "absent")}").ToList();
            if (diffs.Count > 0) throw new Exception("differences:\n         " + string.Join("\n         ", diffs));
            Console.WriteLine($"         {c.Count} valeurs identiques (sizeof(RxApoShared) = {c["sizeof.RxApoShared"]})");
        }
        finally
        {
            try { Directory.Delete(outDir, true); } catch { }
        }
    }

    private static void LayoutSelfConsistent()
    {
        Eq(960, sizeof(RxApoSharedRaw), "sizeof RxApoShared");
        Eq(RxApo.SharedSize, sizeof(RxApoSharedRaw), "RxApo.SharedSize");
        Eq(528, sizeof(RxApoSettingsRaw), "sizeof RxApoSettings");
        Eq(128, sizeof(RxApoStatusRaw), "sizeof RxApoStatus");
        Eq(64, sizeof(RxvMeters), "sizeof RxvMeters");
        var d = CsLayout();
        Eq(0L, d["RxApoShared.settings_seq"] % 64, "settings_seq alignee 64");
        Eq(0L, d["RxApoShared.status_seq"] % 64, "status_seq alignee 64");
        Eq(0L, d["RxApoShared.heartbeat_tick_ms"] % 64, "heartbeat alignee 64");
    }

    private static void VendoredHeadersUpToDate()
    {
        if (RxVoiceRoot == null) throw new SkipException("depot rxvoice absent (RXVOICE_DIR)");
        foreach (var (vendored, live) in new[]
        {
            ("rxapo_shared.h", Path.Combine(RxVoiceRoot, "apo", "src", "rxapo_shared.h")),
            ("rxvoice.h", Path.Combine(RxVoiceRoot, "include", "rxvoice.h")),
        })
        {
            string a = File.ReadAllText(Path.Combine(NativeDir, "include", vendored)).Replace("\r\n", "\n");
            string b = File.ReadAllText(live).Replace("\r\n", "\n");
            True(a == b, $"{vendored} differe de {live} : recopier le header puis relancer");
        }
    }

    // ===================================================================== params

    private static string? BundledFile(string rel)
    {
        string p = Path.Combine(AppContext.BaseDirectory, "drivers", "rxvoice", rel);
        if (File.Exists(p)) return p;
        if (RxVoiceRoot != null)
        {
            p = Path.Combine(RxVoiceRoot, "apo", rel);
            if (File.Exists(p)) return p;
        }
        return null;
    }

    private static void ParamsMatchCtl()
    {
        string ctl = BundledFile(@"bin\rxapo-ctl.exe") ?? throw new SkipException("rxapo-ctl.exe absent");
        var psi = new ProcessStartInfo(ctl, "params") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        string output;
        using (var p = Process.Start(psi)!)
        {
            output = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            Eq(0, p.ExitCode, "code de sortie rxapo-ctl params");
        }
        var rx = new Regex(@"^\s*(\d+)\s+(\S+)\s+\[(\S+) \.\. (\S+)\] defaut (\S+)\s*$", RegexOptions.Multiline);
        var rows = rx.Matches(output).Cast<Match>().ToList();
        Eq(RxVoiceParams.Count, rows.Count, "nombre de parametres");
        foreach (var r in rows)
        {
            uint id = uint.Parse(r.Groups[1].Value);
            var b = RxVoiceParams.BuiltIn[id];
            Eq(id, b.Id, "id");
            Eq(r.Groups[2].Value, b.Name, $"nom #{id}");
            Eq(float.Parse(r.Groups[3].Value), b.Min, $"{b.Name} min");
            Eq(float.Parse(r.Groups[4].Value), b.Max, $"{b.Name} max");
            Eq(float.Parse(r.Groups[5].Value), b.Default, $"{b.Name} defaut");
        }
    }

    private static void ParamsMatchPInvoke()
    {
        string dll = BundledFile(@"bin\rxvoice_apo.dll") ?? throw new SkipException("rxvoice_apo.dll absent");
        var t = RxVoiceParams.ReadFromDll(dll, out string? ver) ?? throw new Exception("rxv_param_* non lisibles");
        Eq(RxVoiceParams.Count, t.Length, "rxv_param_count");
        for (int i = 0; i < t.Length; i++)
        {
            var b = RxVoiceParams.BuiltIn[i];
            Eq(b.Name, t[i].Name, $"nom #{i}");
            Eq(b.Min, t[i].Min, $"{b.Name} min");
            Eq(b.Max, t[i].Max, $"{b.Name} max");
            Eq(b.Default, t[i].Default, $"{b.Name} defaut");
            Eq(b.Label, t[i].Label, $"{b.Name} libelle conserve");
        }
        Console.WriteLine($"         {ver}");
    }

    private static void PresetValuesMatchRust()
    {
        if (RxVoiceRoot == null) throw new SkipException("depot rxvoice absent");
        string rs = File.ReadAllText(Path.Combine(RxVoiceRoot, "rxvoice", "src", "params.rs"));
        var names = new Dictionary<string, uint>();
        foreach (Match m in Regex.Matches(rs, @"^\s*([A-Z_]+)\s*=\s*(\d+),\s*""([a-z_]+)""", RegexOptions.Multiline))
            names[m.Groups[1].Value] = uint.Parse(m.Groups[2].Value);
        string[] blocks = { "LEGER", "NORMAL", "FORT" };
        for (int pi = 0; pi < 3; pi++)
        {
            var bm = Regex.Match(rs, $@"const {blocks[pi]}: &\[\(P, f32\)\] = &\[(.*?)\];", RegexOptions.Singleline);
            True(bm.Success, $"bloc {blocks[pi]} introuvable dans params.rs");
            var pairs = Regex.Matches(bm.Groups[1].Value, @"\(([A-Z_]+),\s*(-?[\d.]+)\)").Cast<Match>().ToList();
            Eq(pairs.Count, RxVoiceParams.PresetValues[pi].Count, $"{blocks[pi]}: nombre de valeurs");
            foreach (var pr in pairs)
            {
                uint id = names[pr.Groups[1].Value];
                True(RxVoiceParams.PresetValues[pi].TryGetValue(id, out float v), $"{blocks[pi]}: {pr.Groups[1].Value} absent");
                Eq(float.Parse(pr.Groups[2].Value), v, $"{blocks[pi]}.{pr.Groups[1].Value}");
            }
        }
    }

    // ===================================================================== fake APO

    /// <summary>Plays the APO side: creates + initialises the section (rxapo_map_create in a test namespace).</summary>
    private sealed class FakeApo : IDisposable
    {
        public readonly string Name = @"Local\rxapo_sonargg_test_" + Guid.NewGuid().ToString("N")[..12];
        public readonly string DataDir = Path.Combine(Path.GetTempPath(), "sonargg_rxapo_" + Guid.NewGuid().ToString("N")[..12]);
        private readonly MemoryMappedFile _mmf;
        private readonly MemoryMappedViewAccessor _view;
        public readonly RxApoSharedRaw* Sh;

        public FakeApo(Action<IntPtr>? init = null)
        {
            Directory.CreateDirectory(DataDir);
            _mmf = MemoryMappedFile.CreateNew(Name, RxApo.SharedSize, MemoryMappedFileAccess.ReadWrite);
            _view = _mmf.CreateViewAccessor(0, RxApo.SharedSize);
            byte* p = null;
            _view.SafeMemoryMappedViewHandle.AcquirePointer(ref p);
            Sh = (RxApoSharedRaw*)(p + _view.PointerOffset);
            RxApo.InitContents(Sh, RxApo.DefaultSettings());
            init?.Invoke((IntPtr)Sh);
        }

        public RxVoiceService Service(bool installed = true) =>
            new(Name, DataDir) { InstalledProbe = () => installed, FileSaveDelayMs = 0 };

        public void Beat(ulong ageMs = 5)
        {
            Sh->HeartbeatTickMs = (long)(RxApo.GetTickCount64() - ageMs);
            Sh->HeartbeatCount++;
        }

        public void WriteStatus(StatusFill fill)
        {
            long tok = RxApo.SeqBeginBlocking(&Sh->StatusSeq, 100);
            fill(&Sh->Status);
            RxApo.SeqEnd(&Sh->StatusSeq, tok);
        }

        public void Dispose()
        {
            _view.SafeMemoryMappedViewHandle.ReleasePointer();
            _view.Dispose();
            _mmf.Dispose();
            try { Directory.Delete(DataDir, true); } catch { }
        }
    }

    private static void FakeShmHeartbeat()
    {
        using var apo = new FakeApo();
        using var svc = apo.Service();
        True(svc.TryOpen(force: true), "ouverture de la section");
        True(svc.IsMapped, "IsMapped");
        True(!svc.IsLoaded, "pas de battement -> non charge");
        apo.Beat(5);
        True(svc.IsLoaded, "battement frais -> charge");
        apo.Beat(5000);
        True(!svc.IsLoaded, "battement de 5 s -> non charge");
        Eq(apo.Name, svc.ReadStatus().Where, "Where");
    }

    private static void FakeShmStatus()
    {
        using var apo = new FakeApo();
        apo.Beat();
        apo.WriteStatus(st =>
        {
            st->Pid = 1234;
            st->State = RxApo.StateLocked | RxApo.StateRxOk;
            st->SampleRate = 48000;
            st->Channels = 1;
            st->LatencySamples = 480;
            st->CpuPct = 1.25f;
            st->ErrorCount = 3;
            st->Meters.InPeakDb = -12f;
            st->Meters.OutPeakDb = -18f;
            st->Meters.NsReductionDb = 22.5f;
            st->Meters.GrTotalDb = -4f;
            st->Meters.VoiceActive = 1f;
            st->Meters.NsErrors = 0f;
        });
        using var svc = apo.Service();
        var s = svc.ReadStatus();
        True(s.Loaded && s.HaveStatus, "statut lu");
        Eq(48000u, s.SampleRate, "sample_rate");
        Eq(10.0, s.LatencyMs, "latence ms");
        Eq(1.25f, s.CpuPct, "cpu");
        Eq(3UL, s.ErrorCount, "errors");
        True(s.RxOk && !s.Passthrough && !s.Bypassed, "etat");
        Eq(-12f, s.Meters.InPeakDb, "in_peak");
        Eq(-18f, s.Meters.OutPeakDb, "out_peak");
        Eq(22.5f, s.Meters.NsReductionDb, "ns_reduction");
        Eq(-4f, s.Meters.GrTotalDb, "gr_total");
        Eq(1f, s.Meters.VoiceActive, "voice_active");
        // also check raw bytes at the C offsets (status @768, meters @768+64)
        byte* raw = (byte*)apo.Sh;
        Eq(1234u, *(uint*)(raw + 768), "pid @768");
        Eq(22.5f, *(float*)(raw + 768 + 64 + 40), "ns_reduction_db @872");
    }

    private static void FakeShmSettingsWrite()
    {
        using var apo = new FakeApo();
        using var svc = apo.Service();
        long seq0 = apo.Sh->SettingsSeq;
        Eq(2L, seq0, "settings_seq initial (rxapo_init_contents)");

        svc.Preset = RxApo.PresetFort;
        svc.SetParam(RxVoiceParams.NsAttenLimDb, 30f);
        svc.SetParam(RxVoiceParams.OutputGainDb, 99f); // clamped to 24
        svc.AgcEnabled = true;
        svc.EqPreset = 2;
        svc.Enabled = false;
        Eq(seq0 + 12, apo.Sh->SettingsSeq, "6 ecritures -> seq +12");
        Eq(0L, apo.Sh->SettingsSeq & 1, "seq pair");

        byte* raw = (byte*)apo.Sh;
        Eq(0u, *(uint*)(raw + 128), "enabled @128");
        Eq(2u, *(uint*)(raw + 132), "preset @132");
        Eq(4u, *(uint*)(raw + 136), "override_count @136");
        Eq(RxVoiceParams.NsAttenLimDb, *(uint*)(raw + 144), "override[0].id @144");
        Eq(30f, *(float*)(raw + 148), "override[0].value @148");
        Eq(RxVoiceParams.OutputGainDb, *(uint*)(raw + 152), "override[1].id");
        Eq(24f, *(float*)(raw + 156), "override[1].value bornee");

        // update in place (rxapo-ctl SetOverride semantics), then remove
        svc.SetParam(RxVoiceParams.NsAttenLimDb, 50f);
        Eq(4u, apo.Sh->Settings.OverrideCount, "pas de doublon");
        Eq(50f, svc.AttenuationLimitDb, "valeur effective");
        svc.ResetParam(RxVoiceParams.NsAttenLimDb);
        Eq(100f, svc.AttenuationLimitDb, "retour a la valeur du preset Fort");

        var back = svc.GetSettings();
        Eq(false, back.Enabled, "enabled relu");
        Eq(2, back.Preset, "preset relu");
        Eq(1f, back.Effective(RxVoiceParams.AgcEnabled), "agc relu");

        // settings.txt persisted like rxapo-ctl (APO reads it at audiodg start)
        svc.FlushFileSave();
        string txt = File.ReadAllText(Path.Combine(apo.DataDir, "settings.txt"));
        True(txt.Contains("enabled 0") && txt.Contains("preset 2") && txt.Contains("param 3 24 # output_gain_db"), "settings.txt:\n" + txt);
        var parsed = RxVoiceSettings.ParseSettingsText(txt);
        True(parsed.SameAs(back), "settings.txt relu == SHM");
    }

    private static void SeqlockBehaviour()
    {
        using var apo = new FakeApo();
        long* seq = &apo.Sh->SettingsSeq;
        // a writer in progress (odd) -> try_read refuses
        Interlocked.Increment(ref *seq);
        True(!RxApo.SeqTryRead(seq, &apo.Sh->Settings, out _, out _), "lecture refusee pendant une ecriture");
        True(!RxApo.SeqTryBegin(seq, out _), "second ecrivain refuse");
        // writer died mid-write: blocking begin steals after the timeout
        var sw = Stopwatch.StartNew();
        long tok = RxApo.SeqBeginBlocking(seq, 50);
        True(sw.ElapsedMilliseconds >= 40, "vol apres expiration");
        Eq(1L, tok & 1, "jeton impair");
        RxApo.SeqEnd(seq, tok);
        Eq(0L, *seq & 1, "pair apres SeqEnd");
        True(RxApo.SeqTryRead(seq, &apo.Sh->Settings, out RxApoSettingsRaw s, out long seen), "lecture OK");
        Eq(*seq, seen, "seq vue");
        Eq(1u, s.Enabled, "contenu");

        // concurrent writers + reader never see a torn block
        using var svc = apo.Service();
        bool stop = false, torn = false;
        var w = new Thread(() =>
        {
            for (int i = 0; i < 2000; i++)
            {
                var st = new RxVoiceSettings { Preset = i % 3 };
                for (int k = 0; k < 64; k++) st.SetOverride((uint)(k % 41), i);
                // only 41 distinct ids -> 41 overrides, all = i
                svc.Apply(st, saveFile: false);
            }
            stop = true;
        });
        w.Start();
        while (!stop)
        {
            if (RxApo.SeqRead(seq, &apo.Sh->Settings, out RxApoSettingsRaw r, out _, 50))
            {
                float v0 = r.GetOverride(0).Value;
                for (int k = 1; k < r.OverrideCount; k++) if (r.GetOverride(k).Value != v0) torn = true;
            }
        }
        w.Join();
        True(!torn, "bloc dechire observe");
    }

    private static void FakeShmWrongVersion()
    {
        using var apo = new FakeApo();
        apo.Sh->Version = 2;
        using var svc = apo.Service();
        True(!svc.TryOpen(force: true), "version 2 refusee");
        apo.Sh->Version = 1;
        apo.Sh->Size = 900;
        True(!svc.TryOpen(force: true), "taille differente refusee");
    }

    private static void FileFallback()
    {
        string dir = Path.Combine(Path.GetTempPath(), "sonargg_rxapo_file_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            var buf = new byte[RxApo.SharedSize];
            fixed (byte* p = buf) RxApo.InitContents((RxApoSharedRaw*)p, new RxApoSettingsRaw { Enabled = 1, Preset = 0 });
            File.WriteAllBytes(Path.Combine(dir, RxApo.ShmFileName), buf);
            using (var svc = new RxVoiceService(@"Local\rxapo_absent_" + Guid.NewGuid().ToString("N"), dir) { FileSaveDelayMs = 0 })
            {
                True(svc.TryOpen(force: true), "repli fichier");
                Eq(0, svc.Preset, "preset lu dans le fichier");
                svc.Preset = 2;
                True(svc.ReadStatus().Where.EndsWith(RxApo.ShmFileName), "Where = fichier");
            }
            var bytes = File.ReadAllBytes(Path.Combine(dir, RxApo.ShmFileName));
            Eq(2u, BitConverter.ToUInt32(bytes, 132), "preset ecrit dans shm_v1.bin @132");
        }
        finally { Directory.Delete(dir, true); }
    }

    private static void NoApo()
    {
        string dir = Path.Combine(Path.GetTempPath(), "sonargg_rxapo_none_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            string name = @"Local\rxapo_absent_" + Guid.NewGuid().ToString("N");
            using var svc = new RxVoiceService(name, dir) { FileSaveDelayMs = 0, InstalledProbe = () => false };
            True(!svc.TryOpen(force: true), "pas de section");
            var st = svc.ReadStatus();
            True(!st.Mapped && !st.Loaded, "statut non mappe");
            Eq(1, svc.GetSettings().Preset, "defauts (normal)");
            File.WriteAllText(Path.Combine(dir, "settings.txt"), "enabled 1\r\npreset 0\r\nparam 6 25\r\n");
            Eq(25f, svc.AttenuationLimitDb, "settings.txt lu si pas d'APO");
            svc.SetParam(RxVoiceParams.OutputGainDb, -3f); // not live: only the file
            True(File.ReadAllText(Path.Combine(dir, "settings.txt")).Contains("param 3 -3"), "settings.txt mis a jour");
            True(!svc.IsMapped, "le controleur ne cree jamais la section");
            bool exists;
            try { using var m = MemoryMappedFile.OpenExisting(name); exists = true; } catch (FileNotFoundException) { exists = false; }
            True(!exists, "section non creee");
        }
        finally { Directory.Delete(dir, true); }
    }

    private static void SettingsTextRoundTrip()
    {
        var s = RxVoiceSettings.ParseSettingsText(
            "# commentaire\r\nenabled 0\npreset 2\nparam 6 30 # ns_atten_lim_db\nparam 99 1\nparam 3 -2.5\npreset 7\n  \nfoo 1\n");
        Eq(false, s.Enabled, "enabled");
        Eq(2, s.Preset, "preset (7 ignore)");
        Eq(2, s.Overrides.Count, "id 99 ignore");
        Eq(-2.5f, s.Effective(RxVoiceParams.OutputGainDb), "valeur negative");
        var again = RxVoiceSettings.ParseSettingsText(s.ToSettingsText());
        True(again.SameAs(s), "aller-retour");
        var many = new RxVoiceSettings();
        for (uint i = 0; i < 80; i++) many.Overrides.Add(new(i % 41, i));
        Eq(64, RxVoiceSettings.ParseSettingsText(many.ToSettingsText()).Overrides.Count, "max 64 surcharges");
    }

    // ===================================================================== UI logic

    private static void UiPhases()
    {
        using var apo = new FakeApo();
        using var svc = apo.Service();
        var none = RxVoiceStatus.NotMapped;
        TimeSpan z = TimeSpan.Zero;

        var u = RxVoiceUiLogic.Compute(false, false, false, none, true, false, z, null);
        Eq(RxPhase.BundleMissing, u.Phase, "fichiers absents");
        u = RxVoiceUiLogic.Compute(true, false, false, none, true, false, z, null);
        Eq(RxPhase.NotInstalled, u.Phase, "non installe");
        True(u.ShowInstall && !u.ShowUninstall && !u.ControlsEnabled && !u.SuppressMicEngineDsp, "boutons non installe");
        u = RxVoiceUiLogic.Compute(true, false, true, none, true, false, z, null);
        Eq(RxPhase.Installing, u.Phase, "installation");

        // installed, section mapped but no heartbeat
        var st = svc.ReadStatus();
        u = RxVoiceUiLogic.Compute(true, true, false, st, true, false, z, "MFX");
        Eq(RxPhase.WaitingForStream, u.Phase, "attente flux");
        True(u.SuppressMicEngineDsp, "APO configure + active -> DSP SonarGG coupe");
        True(!u.ShowCompatOffer, "pas encore de mode compat");
        u = RxVoiceUiLogic.Compute(true, true, false, st, true, true, TimeSpan.FromSeconds(3), "MFX");
        True(!u.ShowCompatOffer, "micro ouvert depuis 3 s : on attend");
        u = RxVoiceUiLogic.Compute(true, true, false, st, true, true, TimeSpan.FromSeconds(9), "MFX");
        Eq(RxPhase.NeedsCompat, u.Phase, "micro ouvert 9 s sans battement");
        True(u.ShowCompatOffer && u.ShowUninstall, "offre mode compatibilite");
        u = RxVoiceUiLogic.Compute(true, true, false, st, true, true, TimeSpan.FromSeconds(30), "SFX");
        True(!u.ShowCompatOffer, "deja en SFX : pas de nouvelle offre");

        // heartbeat + rx ok -> active, with CPU in the status line
        apo.Beat();
        apo.WriteStatus(s => { s->State = RxApo.StateLocked | RxApo.StateRxOk; s->SampleRate = 48000; s->LatencySamples = 480; s->CpuPct = 2.5f; });
        st = svc.ReadStatus();
        u = RxVoiceUiLogic.Compute(true, true, false, st, true, true, TimeSpan.FromSeconds(30), "MFX");
        Eq(RxPhase.Active, u.Phase, "actif");
        True(u.StatusText.StartsWith("Installé · Actif · CPU 2,5 %"), "texte : " + u.StatusText);
        True(u.StatusText.Contains("48 kHz") && u.StatusText.Contains("latence 10 ms"), "format : " + u.StatusText);
        True(u.SuppressMicEngineDsp && !u.ShowCompatOffer && u.ControlsEnabled, "actif : flags");

        // toggle off -> APO reports bypass
        svc.Enabled = false;
        apo.WriteStatus(s => s->State |= RxApo.StateBypassed);
        st = svc.ReadStatus();
        u = RxVoiceUiLogic.Compute(true, true, false, st, svc.GetSettings().Enabled, true, z, "MFX");
        Eq(RxPhase.Bypassed, u.Phase, "bypass");
        True(!u.SuppressMicEngineDsp, "bypass : DSP SonarGG rendu");

        // rxvoice failed inside the APO -> passthrough
        svc.Enabled = true;
        apo.WriteStatus(s => s->State = RxApo.StateLocked | RxApo.StatePassthrough);
        u = RxVoiceUiLogic.Compute(true, true, false, svc.ReadStatus(), true, true, z, "MFX");
        Eq(RxPhase.Fallback, u.Phase, "passthrough");
        True(!u.SuppressMicEngineDsp, "passthrough : DSP SonarGG rendu");

        // heartbeat stops (stream closed) -> waiting again
        apo.Beat(10_000);
        u = RxVoiceUiLogic.Compute(true, true, false, svc.ReadStatus(), true, false, z, "MFX");
        Eq(RxPhase.WaitingForStream, u.Phase, "flux ferme");
    }

    private static void CompressorAmount()
    {
        var s = new RxVoiceSettings { Preset = 1 };
        Eq(-22f, s.Effective(RxVoiceParams.CompThreshDb), "seuil preset normal");
        Eq(40f, s.Effective(RxVoiceParams.NsAttenLimDb), "attenuation normal");
        Eq(0f, s.Effective(RxVoiceParams.AgcEnabled), "AGC defaut");
        Eq(-1f, s.Effective(RxVoiceParams.LimCeilingDb), "plafond defaut");
        float a0 = RxVoiceService.CompressorAmountOf(s);
        True(a0 > 0.3f && a0 < 0.4f, $"ratio 3 -> ~33 % ({a0})");
        RxVoiceService.SetCompressorAmount(s, 0f);
        Eq(0f, RxVoiceService.CompressorAmountOf(s), "0 % = desactive");
        Eq(0f, s.Effective(RxVoiceParams.CompEnabled), "comp_enabled 0");
        RxVoiceService.SetCompressorAmount(s, 1f);
        Eq(6f, s.Effective(RxVoiceParams.CompRatio), "100 % -> ratio 6");
        Eq(-30f, s.Effective(RxVoiceParams.CompThreshDb), "100 % -> seuil -30");
        Eq(1f, RxVoiceService.CompressorAmountOf(s), "aller-retour 100 %");
        RxVoiceService.SetCompressorAmount(s, 0.5f);
        float a = RxVoiceService.CompressorAmountOf(s);
        True(Math.Abs(a - 0.5f) < 0.01f, $"aller-retour 50 % ({a})");
        foreach (var p in RxVoiceParams.All)
            True(p.Min <= p.Default && p.Default <= p.Max, $"{p.Name} defaut hors plage");
        Eq("Maximale", RxVoiceUiLogic.AttenuationText(100f), "100 dB = illimite");
    }

    private static void Meters()
    {
        Eq(0.0, RxVoiceUiLogic.DbToMeter(-120f), "plancher");
        Eq(1.0, RxVoiceUiLogic.DbToMeter(0f), "0 dBFS");
        Eq(0.5, RxVoiceUiLogic.DbToMeter(-30f), "-30 dB = moitie");
        Eq(0.0, RxVoiceUiLogic.DbToMeter(float.NaN), "NaN");
        Eq(0.5, RxVoiceUiLogic.ReductionToMeter(-15f, 30f), "GR -15/30");
        Eq(1.0, RxVoiceUiLogic.ReductionToMeter(80f, 40f), "borne");
        double v = 0;
        for (int i = 0; i < 20; i++) v = RxVoiceUiLogic.Smooth(v, 1.0);
        True(v > 0.99, "attaque rapide");
    }

    private static void MicEngineDoubleProcessing()
    {
        using var eng = new MicrophoneEngine { IsNoiseGateEnabled = true, IsCompressorEnabled = true, IsHighPassEnabled = true };
        True(eng.SetRxVoiceActive(true), "transition -> actif");
        True(!eng.IsNoiseGateEnabled && !eng.IsCompressorEnabled, "porte + compresseur coupes");
        True(eng.IsHighPassEnabled, "coupe-bas laisse au choix");
        True(!eng.SetRxVoiceActive(true), "pas de changement si deja actif");
        True(eng.SetRxVoiceActive(false), "transition -> inactif");
        True(eng.IsNoiseGateEnabled && eng.IsCompressorEnabled, "etat precedent restaure");
    }

    // ===================================================================== MainWindow smoke test

    private static object? Call(object o, string method, params object[] args) =>
        o.GetType().GetMethod(method, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)!
            .Invoke(o, args);

    private static T Field<T>(object o, string name) =>
        (T)o.GetType().GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(o)!;

    private static void SetField(object o, string name, object? v) =>
        o.GetType().GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(o, v);

    /// <summary>
    /// Builds the real MainWindow (BAML, styles, names) WITHOUT showing it, so MainWindow_Loaded
    /// (SteelSeries APO init, GG purge, mic streams) never runs. The rxvoice part is pointed at a
    /// fake section through RXAPO_SHM_NAME / RXAPO_DATA_DIR (same overrides as rxapo_shared.h).
    /// </summary>
    private static void MainWindowSmoke()
    {
        Exception? err = null;
        string png = Path.Combine(Path.GetTempPath(), "sonargg_rxvoice_card.png");
        var t = new Thread(() =>
        {
            try
            {
                using var apo = new FakeApo();
                Environment.SetEnvironmentVariable("RXAPO_SHM_NAME", apo.Name);
                Environment.SetEnvironmentVariable("RXAPO_DATA_DIR", apo.DataDir);
                string oldPresets = PresetManager.MicPresetsPath;
                PresetManager.MicPresetsPath = Path.Combine(apo.DataDir, "mic_presets.json");
                try
                {
                    // APO "streaming": heartbeat, status, meters, a few overrides
                    apo.Beat();
                    apo.WriteStatus(s =>
                    {
                        s->State = RxApo.StateLocked | RxApo.StateRxOk; s->SampleRate = 48000; s->LatencySamples = 480; s->CpuPct = 1.4f;
                        s->Meters.InPeakDb = -14; s->Meters.OutPeakDb = -20; s->Meters.NsReductionDb = 18; s->Meters.GrTotalDb = -5; s->Meters.VoiceActive = 1;
                    });
                    var w = new MainWindow();
                    Call(w, "InitRxVoice");
                    var rx = Field<RxVoiceService>(w, "_rx");
                    True(rx.ReadStatus().Where == apo.Name, "le service de la fenetre lit la fausse SHM");
                    rx.InstalledProbe = () => true;
                    rx.Apply(new RxVoiceSettings { Preset = 2 });
                    rx.SetParam(RxVoiceParams.EqPreset, 1);
                    // MainWindow layout can take seconds on CI runners: refresh the APO heartbeat
                    // and pin the clock so the 2 s freshness window cannot expire mid-test.
                    apo.Beat();
                    ulong frozen = (ulong)RxApo.GetTickCount64();
                    rx.Clock = () => frozen;
                    Call(w, "RxSlowPoll");
                    SetField(w, "_rxStatus", rx.ReadStatus());
                    Call(w, "RxSyncControls", true);
                    Call(w, "RxUpdateStatusUi");

                    var status = (System.Windows.Controls.TextBlock)w.FindName("TxtRxStatus");
                    True(status.Text.StartsWith("Installé · Actif · CPU 1,4 %"), "statut : " + status.Text);
                    True(((System.Windows.Controls.RadioButton)w.FindName("RbRxFort")).IsChecked == true, "segment Fort coche");
                    True(((System.Windows.Controls.RadioButton)w.FindName("RbRxEq1")).IsChecked == true, "EQ Clair coche");
                    True(((System.Windows.Controls.Slider)w.FindName("SliderRxAtten")).Value == 100, "attenuation Fort = 100");
                    True(((System.Windows.Controls.Primitives.ToggleButton)w.FindName("TglRxVoice")).IsChecked == true, "interrupteur");
                    True(((System.Windows.FrameworkElement)w.FindName("BannerRxDoubleProcessing")).Visibility == System.Windows.Visibility.Visible, "bandeau double traitement");
                    True(((System.Windows.FrameworkElement)w.FindName("BtnRxUninstall")).Visibility == System.Windows.Visibility.Visible, "bouton desinstaller");
                    True(((System.Windows.FrameworkElement)w.FindName("BtnRxInstall")).Visibility != System.Windows.Visibility.Visible, "bouton installer cache");
                    var mic = Field<MicrophoneEngine>(w, "_micEngine");
                    True(mic.IsRxVoiceActive && !mic.IsNoiseGateEnabled && !mic.IsCompressorEnabled, "DSP SonarGG coupe");

                    // expert mode lists every parameter but bypass
                    var exp = (System.Windows.Controls.Expander)w.FindName("ExpRxExpert");
                    exp.IsExpanded = true;
                    Eq(RxVoiceParams.Count - 1, Field<System.Collections.IDictionary>(w, "_rxExpertRows").Count, "lignes du mode expert");

                    // live meters
                    var tabs = (System.Windows.Controls.TabControl)w.FindName("MainTabControl");
                    tabs.SelectedItem = w.FindName("TabMic");
                    var m = rx.ReadStatus().Meters;
                    SetField(w, "_rxTIn", RxVoiceUiLogic.DbToMeter(m.InPeakDb));
                    SetField(w, "_rxTOut", RxVoiceUiLogic.DbToMeter(m.OutPeakDb));
                    SetField(w, "_rxTNs", RxVoiceUiLogic.ReductionToMeter(m.NsReductionDb, 40));
                    SetField(w, "_rxTGr", RxVoiceUiLogic.ReductionToMeter(m.GrTotalDb, 30));
                    for (int i = 0; i < 60; i++) Call(w, "RxRenderMeters");
                    Call(w, "RxUpdateMeterTexts", true, m);
                    var sIn = (System.Windows.Media.ScaleTransform)w.FindName("RxScaleIn");
                    True(Math.Abs(sIn.ScaleX - RxVoiceUiLogic.DbToMeter(-14)) < 0.01, "vumetre entree " + sIn.ScaleX);

                    // a UI change goes to the SHM (IsLoaded is false for a hidden window -> call the service path)
                    rx.Update(s => RxVoiceService.SetCompressorAmount(s, 0));
                    Call(w, "RxSyncControls", true);
                    Eq(0.0, ((System.Windows.Controls.Slider)w.FindName("SliderRxComp")).Value, "compression 0 relue");

                    // render the card to a PNG for a visual check
                    var root = (System.Windows.FrameworkElement)w.Content;
                    root.Measure(new System.Windows.Size(1220, 3000));
                    root.Arrange(new System.Windows.Rect(0, 0, 1220, 3000));
                    root.UpdateLayout();
                    var card = (System.Windows.FrameworkElement)w.FindName("RxVoiceCard");
                    True(card.ActualHeight > 300, "carte mise en page (" + card.ActualHeight + ")");
                    var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)card.ActualWidth + 40, (int)card.ActualHeight + 40, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                    var dv = new System.Windows.Media.DrawingVisual();
                    using (var dc = dv.RenderOpen())
                    {
                        dc.DrawRectangle(new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x0B, 0x0E, 0x14)), null, new System.Windows.Rect(0, 0, bmp.Width, bmp.Height));
                        dc.DrawRectangle(new System.Windows.Media.VisualBrush(card), null, new System.Windows.Rect(20, 20, card.ActualWidth, card.ActualHeight));
                    }
                    bmp.Render(dv);
                    var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                    enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
                    using (var fs = File.Create(png)) enc.Save(fs);
                    Call(w, "DisposeRxVoice");
                    Console.WriteLine($"         capture : {png}");
                }
                finally
                {
                    PresetManager.MicPresetsPath = oldPresets;
                    Environment.SetEnvironmentVariable("RXAPO_SHM_NAME", null);
                    Environment.SetEnvironmentVariable("RXAPO_DATA_DIR", null);
                }
            }
            catch (Exception ex) { err = ex is System.Reflection.TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (err != null) throw err;
    }

    // ===================================================================== presets

    private static void Presets()
    {
        string old = PresetManager.MicPresetsPath;
        string dir = Path.Combine(Path.GetTempPath(), "sonargg_presets_" + Guid.NewGuid().ToString("N")[..8]);
        PresetManager.MicPresetsPath = Path.Combine(dir, "mic_presets.json");
        try
        {
            var s = new RxVoiceSettings { Enabled = true, Preset = 2 };
            s.SetOverride(RxVoiceParams.NsAttenLimDb, 35f);
            s.SetOverride(RxVoiceParams.EqPreset, 3f);
            s.SetOverride(RxVoiceParams.AgcEnabled, 1f);
            var data = PresetManager.ToPresetData(s);
            Eq("fort", data.Preset, "preset par nom");
            Eq(35f, data.Params["ns_atten_lim_db"], "parametre par nom");

            PresetManager.SaveMicPreset(new MicPreset { Name = "Stream", NoiseGateEnabled = false, HighPassEnabled = true, RxVoice = data });
            PresetManager.SaveMicPreset(new MicPreset { Name = "Discord", RxVoice = new RxVoicePresetData { Preset = "leger" } });
            PresetManager.SaveMicPreset(new MicPreset { Name = "stream", RxVoice = data }); // replaces (case-insensitive)
            var list = PresetManager.LoadMicPresets();
            Eq(2, list.Count, "2 presets");
            var back = PresetManager.FromPresetData(list.First(p => p.Name == "stream").RxVoice!);
            True(back.SameAs(s), "reglages rxvoice identiques apres JSON");

            // unknown names ignored, values clamped
            var weird = PresetManager.FromPresetData(new RxVoicePresetData
            {
                Preset = "???", Params = new() { ["inconnu"] = 1f, ["output_gain_db"] = 100f },
            });
            Eq(1, weird.Preset, "preset inconnu -> normal");
            Eq(1, weird.Overrides.Count, "nom inconnu ignore");
            Eq(24f, weird.Effective(RxVoiceParams.OutputGainDb), "valeur bornee");

            // applied to a (fake) APO
            using var apo = new FakeApo();
            using var svc = apo.Service();
            svc.Apply(back);
            Eq(2u, apo.Sh->Settings.Preset, "preset applique dans la SHM");
            Eq(3u, apo.Sh->Settings.OverrideCount, "surcharges appliquees");

            True(PresetManager.DeleteMicPreset("DISCORD"), "suppression");
            Eq(1, PresetManager.LoadMicPresets().Count, "1 preset restant");
        }
        finally
        {
            PresetManager.MicPresetsPath = old;
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    // ===================================================================== installer

    private static void InstallerArgs()
    {
        var a = RxVoiceInstaller.BuildInstallArgs(new RxInstallOptions { EndpointId = "{0.0.1.00000000}.{abc'd}", RemoveVendorFx = true, Slot = "sfx" });
        Eq("-EndpointId '{0.0.1.00000000}.{abc''d}' -Slot SFX -RemoveVendorFx", string.Join(" ", a), "arguments");
        a = RxVoiceInstaller.BuildInstallArgs(new RxInstallOptions { DryRun = true });
        Eq("-Slot MFX -DryRun", string.Join(" ", a), "defauts");
        string cmd = RxVoiceInstaller.BuildWrapperCommand(@"C:\x y\install.ps1", a, @"C:\t\l.log");
        True(cmd.Contains("& 'C:\\x y\\install.ps1' -Slot MFX -DryRun *>&1"), cmd);
        True(cmd.Contains("RXVOICE_RESULT=OK") && cmd.Contains("exit 1"), "resultat + code");
        Eq(cmd, System.Text.Encoding.Unicode.GetString(Convert.FromBase64String(RxVoiceInstaller.EncodeCommand(cmd))), "EncodedCommand");
    }

    /// <summary>Active capture endpoint (read-only HKLM) to pass to -EndpointId.</summary>
    private static string? FirstActiveCaptureEndpoint()
    {
        using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Capture", false);
        if (k == null) return null;
        foreach (var name in k.GetSubKeyNames())
        {
            using var sub = k.OpenSubKey(name, false);
            if (sub?.GetValue("DeviceState") is int st && st == 1) return "{0.0.1.00000000}." + name;
        }
        return null;
    }

    private static void InstallerDryRun()
    {
        string bundle = Path.Combine(AppContext.BaseDirectory, "drivers", "rxvoice");
        if (!File.Exists(Path.Combine(bundle, "install.ps1"))) throw new SkipException("bundle rxvoice absent de la sortie");
        RxVoiceInstaller.BundleDir = bundle;
        Eq(0, RxVoiceInstaller.MissingBundleFiles().Count, "bundle complet");
        string? ep = FirstActiveCaptureEndpoint() ?? throw new SkipException("aucun micro actif");
        var res = RxVoiceInstaller.InstallAsync(new RxInstallOptions { EndpointId = ep, RemoveVendorFx = true, DryRun = true })
            .GetAwaiter().GetResult();
        True(res.Success, $"dry-run echoue (code {res.ExitCode}):\n{res.Log}");
        True(res.Log.Contains("[DRY-RUN] Aucune modification effectuee."), "message dry-run:\n" + res.Log);
        True(res.Log.Contains(Path.Combine(bundle, "bin")) || res.Log.Contains("rxvoice_apo.dll"), "fichiers resolus depuis le bundle");
        Console.WriteLine($"         endpoint {ep} ; journal {res.LogPath}");
        // compat mode arguments run too
        res = RxVoiceInstaller.InstallAsync(new RxInstallOptions { EndpointId = ep, Slot = "SFX", DryRun = true }).GetAwaiter().GetResult();
        True(res.Success && res.Log.Contains("emplacement SFX"), "dry-run SFX:\n" + res.Log);
    }

    private static void UninstallerDryRun()
    {
        string bundle = Path.Combine(AppContext.BaseDirectory, "drivers", "rxvoice");
        if (!File.Exists(Path.Combine(bundle, "uninstall.ps1"))) throw new SkipException("bundle rxvoice absent de la sortie");
        RxVoiceInstaller.BundleDir = bundle;
        // point at a non-existent install dir so the bundled script is used
        var res = RxVoiceInstaller.UninstallAsync(Path.Combine(Path.GetTempPath(), "nope_" + Guid.NewGuid().ToString("N")), dryRun: true)
            .GetAwaiter().GetResult();
        True(res.Success, $"uninstall dry-run echoue (code {res.ExitCode}):\n{res.Log}");
        True(res.Log.Contains("[DRY-RUN] Aucune modification effectuee."), "message dry-run:\n" + res.Log);
    }
}
