using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SonarGG.RxVoice;

public sealed record RxInstallOptions
{
    /// <summary>MMDevice.ID of the capture endpoint ("{0.0.1.00000000}.{guid}"). Empty = script default.</summary>
    public string EndpointId { get; init; } = "";
    public bool RemoveVendorFx { get; init; }
    /// <summary>"MFX" (default) or "SFX" (compatibility mode).</summary>
    public string Slot { get; init; } = "MFX";
    public bool DryRun { get; init; }
    public bool NoRestart { get; init; }
}

public sealed record RxInstallResult(bool Success, bool Cancelled, int ExitCode, string Log, string LogPath)
{
    public string LastLine => Log.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0) ?? "";
}

/// <summary>
/// Runs the bundled rxvoice install.ps1 / uninstall.ps1 (drivers\rxvoice\) elevated
/// (UAC, Verb=runas, -ExecutionPolicy Bypass). Output is captured to a log file that the
/// UI tails for progress. -DryRun runs non-elevated with redirected output.
/// </summary>
public static class RxVoiceInstaller
{
    public static string BundleDir { get; set; } =
        Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "drivers", "rxvoice");

    public static string InstallScript => Path.Combine(BundleDir, "install.ps1");
    public static string BundledUninstallScript => Path.Combine(BundleDir, "uninstall.ps1");
    public static string BundledApoDll => Path.Combine(BundleDir, "bin", "rxvoice_apo.dll");

    public static readonly string[] RequiredFiles =
        { "install.ps1", "uninstall.ps1", "rxapo_common.ps1", @"bin\rxvoice_apo.dll", @"bin\rxapo-ctl.exe" };

    /// <summary>Missing bundle files (empty = installer usable).</summary>
    public static List<string> MissingBundleFiles() =>
        RequiredFiles.Where(f => !File.Exists(Path.Combine(BundleDir, f))).ToList();

    public static string PowerShellExe =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe");

    /// <summary>Script parameters for install.ps1 (PowerShell syntax, values single-quoted).</summary>
    public static List<string> BuildInstallArgs(RxInstallOptions o)
    {
        var a = new List<string>();
        if (!string.IsNullOrWhiteSpace(o.EndpointId)) { a.Add("-EndpointId"); a.Add(PsQuote(o.EndpointId)); }
        string slot = string.Equals(o.Slot, "SFX", StringComparison.OrdinalIgnoreCase) ? "SFX" : "MFX";
        a.Add("-Slot"); a.Add(slot);
        if (o.RemoveVendorFx) a.Add("-RemoveVendorFx");
        if (o.NoRestart) a.Add("-NoRestart");
        if (o.DryRun) a.Add("-DryRun");
        return a;
    }

    public static List<string> BuildUninstallArgs(bool dryRun, bool keepSettings = false)
    {
        var a = new List<string>();
        if (keepSettings) a.Add("-KeepSettings");
        if (dryRun) a.Add("-DryRun");
        return a;
    }

    public static string PsQuote(string s) => "'" + s.Replace("'", "''") + "'";

    /// <summary>
    /// PowerShell command run by the elevated process: invokes the script, streams every
    /// output stream (Write-Host included) to <paramref name="logPath"/>, exit 0/1.
    /// </summary>
    public static string BuildWrapperCommand(string script, IEnumerable<string> args, string logPath)
    {
        string log = PsQuote(logPath);
        return
            "$ErrorActionPreference='Stop'; [Console]::OutputEncoding=[Text.Encoding]::UTF8; " +
            $"$log={log}; " +
            "function W($m){ Add-Content -LiteralPath $log -Value $m -Encoding UTF8 }; " +
            "try { " +
            $"& {PsQuote(script)} {string.Join(" ", args)} *>&1 | ForEach-Object {{ W (($_ | Out-String).TrimEnd()) }}; " +
            "W 'RXVOICE_RESULT=OK'; exit 0 " +
            "} catch { W ('ERREUR : ' + $_.Exception.Message); W 'RXVOICE_RESULT=FAIL'; exit 1 }";
    }

    public static string EncodeCommand(string command) =>
        Convert.ToBase64String(Encoding.Unicode.GetBytes(command));

    public static string NewLogPath(string kind)
    {
        string dir = Path.Combine(Path.GetTempPath(), "SonarGG");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, $"rxvoice_{kind}_{DateTime.Now:yyyyMMdd_HHmmss_fff}_{Guid.NewGuid().ToString("N")[..6]}.log");
    }

    /// <summary>Runs install.ps1. Elevated unless DryRun.</summary>
    public static Task<RxInstallResult> InstallAsync(RxInstallOptions o, Action<string>? progress = null,
        CancellationToken ct = default) =>
        RunAsync(InstallScript, BuildInstallArgs(o), elevated: !o.DryRun, kind: o.DryRun ? "apercu" : "install", progress, ct);

    /// <summary>Runs uninstall.ps1 (installed copy in Program Files if present, else the bundled one).</summary>
    public static Task<RxInstallResult> UninstallAsync(string installDir, bool dryRun = false,
        Action<string>? progress = null, CancellationToken ct = default)
    {
        string installed = Path.Combine(installDir, "uninstall.ps1");
        string script = File.Exists(installed) ? installed : BundledUninstallScript;
        return RunAsync(script, BuildUninstallArgs(dryRun), elevated: !dryRun, kind: "uninstall", progress, ct);
    }

    public static async Task<RxInstallResult> RunAsync(string script, List<string> args, bool elevated, string kind,
        Action<string>? progress, CancellationToken ct)
    {
        string logPath = NewLogPath(kind);
        if (!File.Exists(script))
            return new RxInstallResult(false, false, -1, $"Script introuvable : {script}", logPath);

        var psi = new ProcessStartInfo(PowerShellExe)
        {
            WorkingDirectory = Path.GetDirectoryName(script)!,
        };
        string cmd = BuildWrapperCommand(script, args, logPath);
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        if (elevated)
        {
            // runas requires ShellExecute: no redirection -> the wrapper writes the log file.
            psi.UseShellExecute = true;
            psi.Verb = "runas";
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            psi.Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -EncodedCommand {EncodeCommand(cmd)}";
            psi.ArgumentList.Clear();
        }
        else
        {
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.ArgumentList.Add("-EncodedCommand");
            psi.ArgumentList.Add(EncodeCommand(cmd));
        }

        Process? p;
        try
        {
            p = Process.Start(psi);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) // ERROR_CANCELLED (UAC refused)
        {
            return new RxInstallResult(false, true, -1, "Autorisation administrateur refusée.", logPath);
        }
        catch (Exception ex)
        {
            return new RxInstallResult(false, false, -1, "Lancement impossible : " + ex.Message, logPath);
        }
        if (p == null) return new RxInstallResult(false, false, -1, "Lancement impossible.", logPath);

        using (p)
        {
            string last = "";
            while (!p.HasExited)
            {
                try { await Task.Delay(250, ct); } catch (TaskCanceledException) { break; }
                string line = TailLastLine(logPath);
                if (line.Length > 0 && line != last) { last = line; progress?.Invoke(line); }
            }
            await p.WaitForExitAsync(CancellationToken.None);
            string log = ReadLog(logPath);
            bool ok = p.ExitCode == 0 && log.Contains("RXVOICE_RESULT=OK");
            if (p.ExitCode == 0 && log.Length == 0) ok = true; // log not writable from the elevated account
            return new RxInstallResult(ok, false, p.ExitCode, log, logPath);
        }
    }

    public static string ReadLog(string path)
    {
        try
        {
            if (!File.Exists(path)) return "";
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            return sr.ReadToEnd();
        }
        catch { return ""; }
    }

    private static string TailLastLine(string path)
    {
        var log = ReadLog(path);
        return log.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0 && !l.StartsWith("RXVOICE_RESULT")) ?? "";
    }
}
