// Diagnostics — labeled CSV telemetry + JSONL via StructuredLog.
// Includes nvidia-smi RTX 2060 fields for the HWiNFO A-B comparison
// (boost + scheme + power.draw/pstate with and without polling).
using System.Diagnostics;
using System.IO;
using System.Text;

namespace CoolControl.Core;

public static class Diagnostics
{
    private static string Dir => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CoolControl", "diagnostics");
    private static string CsvPath => System.IO.Path.Combine(Dir, "capture.csv");
    public static string FilePath => CsvPath;

    private const string Header = "timestamp,scenario,cpuTempC,cpuUtilPct,gpuTempC,gpuUtilPct,gpuPowerW,gpuPState,gpuDriver,cpuFanRpm,gpuFanRpm,acOnline,batteryPct,powerPlan,boostAC,boostDC,sleepResume,processCount,atkBackend,sensorAvailability,error";

    public static void Ensure()
    {
        if (!Directory.Exists(Dir)) Directory.CreateDirectory(Dir);
        if (!File.Exists(CsvPath)) File.WriteAllText(CsvPath, Header + Environment.NewLine, Encoding.UTF8);
    }

    public static string Capture(TelemetrySource tel, IAsusBackend atk, string scenario, string sleepResume = "none")
    {
        Ensure();
        TelemetrySnapshot snap = tel.Poll();
        string gt = snap.GpuTempC >= 0 ? snap.GpuTempC.ToString() : "";
        string gu = snap.GpuLoadPct >= 0 ? snap.GpuLoadPct.ToString() : "";
        string gp = snap.GpuPowerW >= 0 ? snap.GpuPowerW.ToString("F1") : "";
        (string pstate, string driver, string smiErr) = QueryNvidiaSmi();
        string ac = "", bp = "", plan = "";
        try
        {
            ac = (System.Windows.Forms.SystemInformation.PowerStatus.PowerLineStatus
                == System.Windows.Forms.PowerLineStatus.Online).ToString();
            bp = ((int)(System.Windows.Forms.SystemInformation.PowerStatus.BatteryLifePercent * 100)).ToString();
        }
        catch { }
        try
        {
            var psi = new ProcessStartInfo("powercfg.exe", "/getactivescheme")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            using var p = Process.Start(psi);
            if (p != null) { plan = p.StandardOutput.ReadToEnd().Trim().Replace(",", " "); p.WaitForExit(2000); }
        }
        catch { }
        string proc;
        try { proc = Process.GetProcesses().Length.ToString(); }
        catch { proc = "unavailable"; }
        string avail = "";
        if (snap.CpuTempC > 0)
            avail += snap.CpuTempSource switch
            {
                CpuSource.HwInfoCsv => "CPU_HWINFO_CSV",
                CpuSource.Smu => "CPU_SMN_PAWNIO",
                _ => "CPU_SMN",
            };
        if (gt.Length > 0) avail += (avail.Length > 0 ? ";" : "") + "GPU_NVML";
        if (pstate.Length > 0) avail += (avail.Length > 0 ? ";" : "") + "GPU_SMI";
        if (snap.CpuFanRpm >= 0) avail += (avail.Length > 0 ? ";" : "") + "FAN_RPM";
        string err = smiErr.Replace("\r", " ").Replace("\n", " ").Replace(",", ";");
        string[] row =
        {
            DateTime.Now.ToString("o"), scenario,
            snap.CpuTempC >= 0 ? snap.CpuTempC.ToString() : "",
            snap.CpuLoadPct >= 0 ? snap.CpuLoadPct.ToString() : "",
            gt, gu, gp, Quote(pstate), Quote(driver),
            snap.CpuFanRpm >= 0 ? snap.CpuFanRpm.ToString() : "",
            snap.GpuFanRpm >= 0 ? snap.GpuFanRpm.ToString() : "",
            ac, bp, Quote(plan),
            snap.BoostAC != 0xFFFFFFFF ? snap.BoostAC.ToString() : "",
            snap.BoostDC != 0xFFFFFFFF ? snap.BoostDC.ToString() : "",
            sleepResume, proc,
            atk.Connected ? "connected" : "unavailable",
            Quote(avail), Quote(err),
        };
        File.AppendAllText(CsvPath, string.Join(",", row) + Environment.NewLine, Encoding.UTF8);
        StructuredLog.Op("diagnostics", "capture", "ok",
            string.IsNullOrEmpty(err) ? "" : "NVIDIA_SMI", 0, scenario + "; fields=" + avail);
        return string.Join(",", row);
    }

    public static string CaptureMatrix(TelemetrySource tel, IAsusBackend atk)
    {
        Ensure();
        string[] scenarios = { "boot-idle", "active-idle", "ac-state", "gpu-idle", "application-state", "power-plan", "asus-services" };
        var b = new StringBuilder();
        foreach (string s in scenarios) b.AppendLine(Capture(tel, atk, s));
        return b.ToString();
    }

    private static (string pstate, string driver, string err) QueryNvidiaSmi()
    {
        try
        {
            var psi = new ProcessStartInfo("nvidia-smi.exe",
                "--query-gpu=pstate,driver_version --format=csv,noheader,nounits")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using var p = Process.Start(psi);
            if (p == null) return ("", "", "start-failed");
            string o = p.StandardOutput.ReadToEnd().Trim();
            string e = p.StandardError.ReadToEnd().Trim();
            p.WaitForExit(5000);
            if (p.ExitCode == 0 && o.Length > 0)
            {
                string[] a = o.Split(',');
                if (a.Length >= 2) return (a[0].Trim(), a[1].Trim(), e);
            }
            return ("", "", e);
        }
        catch (Exception ex) { return ("", "", ex.Message); }
    }

    private static string Quote(string s) => "\"" + (s ?? "").Replace("\"", "\"\"") + "\"";
}
