using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace SonarGG.RxVoice;

// C# port of rxvoice\apo\src\rxapo_shared.h (version 1).
// Layout is checked against MSVC offsetof() by tests\SonarGG.Tests (LayoutTests).
// Do not reorder fields: the APO inside audiodg.exe reads the same bytes.

/// <summary>RxvMeters (rxvoice.h): 16 floats.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4, Size = 64)]
public struct RxvMeters
{
    public float InPeakDb;        // input peak (dBFS, decaying)
    public float InRmsDb;         // input RMS of last 10 ms
    public float OutPeakDb;
    public float OutRmsDb;
    public float GrExpanderDb;    // <= 0
    public float GrDeesserDb;     // <= 0
    public float GrCompressorDb;  // <= 0 (before make-up)
    public float GrLimiterDb;     // <= 0
    public float GrTotalDb;       // expander + compressor + limiter
    public float NoiseFloorDb;
    public float NsReductionDb;   // >= 0
    public float NsLsnrDb;
    public float AgcGainDb;
    public float VoiceActive;     // 1 = speech detected
    public float Underruns;
    public float NsErrors;
}

/// <summary>RxApoOverride: { uint32 id; float value; }</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4, Size = 8)]
public struct RxApoOverride
{
    public uint Id;
    public float Value;
}

/// <summary>RxApoSettings (528 bytes).</summary>
[StructLayout(LayoutKind.Explicit, Size = 528)]
public unsafe struct RxApoSettingsRaw
{
    [FieldOffset(0)] public uint Enabled;        // 1 process, 0 = rxvoice bypass
    [FieldOffset(4)] public uint Preset;         // 0 leger, 1 normal, 2 fort
    [FieldOffset(8)] public uint OverrideCount;  // <= RxApo.MaxOverrides
    [FieldOffset(12)] public uint Reserved;
    [FieldOffset(16)] public fixed uint Overrides[RxApo.MaxOverrides * 2]; // pairs (id, float bits)

    public RxApoOverride GetOverride(int i) => new()
    {
        Id = Overrides[i * 2],
        Value = BitConverter.Int32BitsToSingle((int)Overrides[i * 2 + 1]),
    };

    public void SetOverride(int i, uint id, float value)
    {
        Overrides[i * 2] = id;
        Overrides[i * 2 + 1] = (uint)BitConverter.SingleToInt32Bits(value);
    }
}

/// <summary>RxApoStatus (128 bytes).</summary>
[StructLayout(LayoutKind.Explicit, Size = 128)]
public struct RxApoStatusRaw
{
    [FieldOffset(0)] public uint Pid;
    [FieldOffset(4)] public uint State;          // RxApo.State*
    [FieldOffset(8)] public uint SampleRate;
    [FieldOffset(12)] public uint Channels;
    [FieldOffset(16)] public uint MaxFrames;
    [FieldOffset(20)] public uint LastFrames;
    [FieldOffset(24)] public uint LatencySamples;
    [FieldOffset(28)] public uint Reserved;
    [FieldOffset(32)] public ulong ProcessCalls;
    [FieldOffset(40)] public ulong ErrorCount;
    [FieldOffset(48)] public float CpuPct;
    [FieldOffset(52)] public float CpuPeakPct;
    [FieldOffset(56)] public long AppliedSettingsSeq;
    [FieldOffset(64)] public RxvMeters Meters;
}

/// <summary>RxApoShared (960 bytes, 64-byte aligned seqlock blocks).</summary>
[StructLayout(LayoutKind.Explicit, Size = 960)]
public struct RxApoSharedRaw
{
    [FieldOffset(0)] public uint Magic;          // written last on init
    [FieldOffset(4)] public uint Version;
    [FieldOffset(8)] public uint Size;
    [FieldOffset(12)] public uint Reserved0;
    // pad0[48]
    [FieldOffset(64)] public long SettingsSeq;
    // pad1[56]
    [FieldOffset(128)] public RxApoSettingsRaw Settings;
    [FieldOffset(704)] public long StatusSeq;    // __declspec(align(64))
    // pad2[56]
    [FieldOffset(768)] public RxApoStatusRaw Status;
    [FieldOffset(896)] public long HeartbeatTickMs; // __declspec(align(64)), GetTickCount64 at last APOProcess
    [FieldOffset(904)] public long HeartbeatCount;
    [FieldOffset(912)] public long LockTickMs;
    [FieldOffset(920)] public int InstancesAlive;
    [FieldOffset(924)] public int InstancesLocked;
}

/// <summary>Constants and seqlock helpers mirroring rxapo_shared.h.</summary>
public static unsafe class RxApo
{
    public const string ShmGlobalName = @"Global\rxvoice_apo_v1";
    public const string ShmFileName = "shm_v1.bin";
    public const string SettingsFileName = "settings.txt";
    public const uint Magic = 0x4F505852u; // 'RXPO'
    public const uint Version = 1u;
    public const int MaxOverrides = 64;
    public const int SharedSize = 960;

    public const uint StateLocked = 0x1u;      // LockForProcess done, streaming
    public const uint StateRxOk = 0x2u;        // rxvoice created + prepared
    public const uint StatePassthrough = 0x4u; // rxvoice failed -> dry passthrough
    public const uint StateBypassed = 0x8u;    // disabled by settings

    public const int PresetLeger = 0, PresetNormal = 1, PresetFort = 2;

    [DllImport("kernel32.dll")]
    public static extern ulong GetTickCount64();

    /// <summary>rxapo_seq_try_begin: single non-blocking attempt.</summary>
    public static bool SeqTryBegin(long* seq, out long token)
    {
        long s = Volatile.Read(ref *seq);
        token = 0;
        if ((s & 1) != 0) return false;
        if (Interlocked.CompareExchange(ref *seq, s + 1, s) != s) return false;
        token = s + 1;
        return true;
    }

    /// <summary>rxapo_seq_end: full barrier, makes the sequence even again.</summary>
    public static void SeqEnd(long* seq, long token) => Interlocked.Exchange(ref *seq, token + 1);

    /// <summary>rxapo_seq_begin_blocking: spins up to timeoutMs, then steals a lock left odd by a dead writer.</summary>
    public static long SeqBeginBlocking(long* seq, uint timeoutMs)
    {
        ulong t0 = GetTickCount64();
        for (;;)
        {
            if (SeqTryBegin(seq, out long tok)) return tok;
            if (GetTickCount64() - t0 > timeoutMs)
            {
                long s = Volatile.Read(ref *seq);
                if ((s & 1) != 0 && Interlocked.CompareExchange(ref *seq, s + 2, s) == s) return s + 2;
            }
            Thread.SpinWait(1);
            Thread.Sleep(0);
        }
    }

    /// <summary>rxapo_seq_try_read: single attempt, false if torn or being written.</summary>
    public static bool SeqTryRead<T>(long* seq, T* src, out T dst, out long seen) where T : unmanaged
    {
        dst = default;
        seen = 0;
        long s1 = Volatile.Read(ref *seq);
        Interlocked.MemoryBarrier();
        if ((s1 & 1) != 0) return false;
        dst = *src;
        Interlocked.MemoryBarrier();
        long s2 = Volatile.Read(ref *seq);
        if (s1 != s2) return false;
        seen = s1;
        return true;
    }

    /// <summary>rxapo_seq_read: retries up to <paramref name="attempts"/> times.</summary>
    public static bool SeqRead<T>(long* seq, T* src, out T dst, out long seen, int attempts = 1000) where T : unmanaged
    {
        for (int i = 0; i < attempts; i++)
        {
            if (SeqTryRead(seq, src, out dst, out seen)) return true;
            Thread.SpinWait(1);
            if (i > 50) Thread.Sleep(0);
        }
        dst = default;
        seen = 0;
        return false;
    }

    /// <summary>rxapo_contents_valid.</summary>
    public static bool ContentsValid(RxApoSharedRaw* sh) =>
        sh->Magic == Magic && sh->Version == Version && sh->Size == (uint)sizeof(RxApoSharedRaw);

    /// <summary>rxapo_default_settings.</summary>
    public static RxApoSettingsRaw DefaultSettings() => new() { Enabled = 1, Preset = PresetNormal };

    /// <summary>rxapo_data_dir (no trailing backslash). Honors RXAPO_DATA_DIR like the C header.</summary>
    public static string DataDir()
    {
        string? env = Environment.GetEnvironmentVariable("RXAPO_DATA_DIR");
        if (!string.IsNullOrEmpty(env)) return env.TrimEnd('\\');
        string pd = Environment.GetEnvironmentVariable("ProgramData") ?? @"C:\ProgramData";
        return System.IO.Path.Combine(pd, "rxvoice-apo");
    }

    /// <summary>rxapo_shm_name. Honors RXAPO_SHM_NAME like the C header.</summary>
    public static string ShmName()
    {
        string? env = Environment.GetEnvironmentVariable("RXAPO_SHM_NAME");
        return string.IsNullOrEmpty(env) ? ShmGlobalName : env;
    }

    /// <summary>rxapo_init_contents (used by tests to fake the APO side).</summary>
    public static void InitContents(RxApoSharedRaw* sh, in RxApoSettingsRaw settings)
    {
        new Span<byte>(sh, sizeof(RxApoSharedRaw)).Clear();
        sh->Version = Version;
        sh->Size = (uint)sizeof(RxApoSharedRaw);
        sh->Settings = settings;
        sh->SettingsSeq = 2;
        Interlocked.MemoryBarrier();
        Interlocked.Exchange(ref *(int*)&sh->Magic, unchecked((int)Magic));
    }
}
