// ThermalRecorder — read-only once-a-minute CSV of what the machine is doing,
// added 2026-12-13 to catch the idle-heat state (fresh boot sits at ~56-65 °C,
// then hours later the same ~10% load sits at 80-96 °C until a reboot or a
// charger replug). It only reads values TelemetrySource already polls plus the
// process list; it never writes to the EC, the power plan or anything else.
//
// File: %APPDATA%\CoolControl\thermal.csv (rotated to thermal.old.csv at 5 MB).
// Rows: kind = "tick" every 60 s, or an immediate marker row on a display
// change, power/charger change, resume, session lock/unlock, or a temp jump of
// >= 8 °C since the last tick. Top3 = processes with the most CPU time in the
// last interval, so a climb can be tied to what was running.
using System.Diagnostics;
using System.IO;
using System.Text;

namespace CoolControl.Core;

public static class ThermalRecorder
{
    private static readonly object Gate = new();
    private static readonly string Dir = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CoolControl");
    private static string FilePath => System.IO.Path.Combine(Dir, "thermal.csv");
    private const string Header =
        "time,kind,ac,profile,cpu_temp,cpu_mhz,cpu_load,cpu_fan,gpu_temp,gpu_mhz,gpu_load,gpu_w,gpu_fan,boost_ac,boost_dc,screens,top3,note";

    private static DateTime _lastTick = DateTime.MinValue;
    private static int _lastTickTemp = -1;
    private static TelemetrySnapshot? _last;
    private static bool _lastAc;
    private static int _lastProfile;
    private static Dictionary<int, (string name, TimeSpan cpu)> _prevCpu = new();
    private static DateTime _prevCpuAt = DateTime.MinValue;

    /// <summary>Called from the 2 s telemetry poll. Writes at most one tick per minute.</summary>
    public static void Observe(TelemetrySnapshot s, bool ac, int profile)
    {
        try
        {
            lock (Gate)
            {
                _last = s; _lastAc = ac; _lastProfile = profile;
                var now = DateTime.Now;
                bool valid = s.CpuStatus == CpuSensorStatus.Valid && s.CpuTempC > 0;
                if (valid && _lastTickTemp > 0 && s.CpuTempC - _lastTickTemp >= 8
                    && (now - _lastTick).TotalSeconds >= 10)
                {
                    Write(now, "jump", s, ac, profile, $"+{s.CpuTempC - _lastTickTemp}C since last tick");
                    _lastTickTemp = s.CpuTempC;
                    _lastTick = now;
                    return;
                }
                if ((now - _lastTick).TotalSeconds < 60) return;
                Write(now, "tick", s, ac, profile, "");
                _lastTick = now;
                if (valid) _lastTickTemp = s.CpuTempC;
            }
        }
        catch { }
    }

    /// <summary>Immediate marker row (display change, charger, resume, lock…).</summary>
    public static void Mark(string kind, string note)
    {
        try
        {
            lock (Gate)
            {
                if (_last == null) { WriteRaw($"{DateTime.Now:yyyy-MM-dd HH:mm:ss},{kind},,,,,,,,,,,,,,{Screens()},,{Csv(note)}"); return; }
                Write(DateTime.Now, kind, _last, _lastAc, _lastProfile, note);
            }
        }
        catch { }
    }

    private static void Write(DateTime now, string kind, TelemetrySnapshot s, bool ac, int profile, string note)
    {
        string cpuT = s.CpuStatus == CpuSensorStatus.Valid && s.CpuTempC > 0 ? s.CpuTempC.ToString() : "";
        var line = string.Join(",",
            now.ToString("yyyy-MM-dd HH:mm:ss"), kind, ac ? "1" : "0", profile.ToString(),
            cpuT, Num(s.CpuClockMhz), s.CpuLoadPct.ToString(), s.CpuFanRpm.ToString(),
            s.GpuTempC > 0 ? s.GpuTempC.ToString() : "", Num(s.GpuClockMhz), s.GpuLoadPct.ToString(),
            s.GpuPowerW.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture), s.GpuFanRpm.ToString(),
            s.BoostAC.ToString(), s.BoostDC.ToString(), Screens(), Csv(TopCpu()), Csv(note));
        WriteRaw(line);
    }

    private static void WriteRaw(string line)
    {
        if (!Directory.Exists(Dir)) Directory.CreateDirectory(Dir);
        if (File.Exists(FilePath) && new FileInfo(FilePath).Length > 5 * 1024 * 1024)
        {
            string old = System.IO.Path.Combine(Dir, "thermal.old.csv");
            if (File.Exists(old)) File.Delete(old);
            File.Move(FilePath, old);
        }
        bool fresh = !File.Exists(FilePath);
        using var w = new StreamWriter(FilePath, true, new UTF8Encoding(false));
        if (fresh) w.WriteLine(Header);
        w.WriteLine(line);
    }

    private static string Num(int v) => v < 0 ? "" : v.ToString();
    private static string Csv(string s) => s.Contains(',') || s.Contains('"') ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;

    private static string Screens()
    {
        try
        {
            return string.Join(" ", System.Windows.Forms.Screen.AllScreens.Select(sc =>
                $"{sc.Bounds.Width}x{sc.Bounds.Height}{(sc.Primary ? "*" : "")}"));
        }
        catch { return ""; }
    }

    /// <summary>Top 3 processes by CPU time used since the previous call, as % of all cores.
    /// Processes we cannot read (protected/system) are skipped silently.</summary>
    private static string TopCpu()
    {
        var now = DateTime.Now;
        var cur = new Dictionary<int, (string, TimeSpan)>();
        var deltas = new List<(string name, double ms)>();
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                var t = p.TotalProcessorTime;
                cur[p.Id] = (p.ProcessName, t);
                if (_prevCpu.TryGetValue(p.Id, out var prev) && prev.name == p.ProcessName)
                    deltas.Add((p.ProcessName, (t - prev.cpu).TotalMilliseconds));
            }
            catch { }
            finally { p.Dispose(); }
        }
        double wall = (now - _prevCpuAt).TotalMilliseconds * Environment.ProcessorCount;
        _prevCpu = cur;
        bool first = _prevCpuAt == DateTime.MinValue;
        _prevCpuAt = now;
        if (first || wall <= 0) return "";
        return string.Join(" ", deltas.GroupBy(d => d.name)
            .Select(g => (g.Key, pct: g.Sum(x => x.ms) * 100.0 / wall))
            .OrderByDescending(x => x.pct).Take(3)
            .Select(x => $"{x.Key}:{x.pct.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}%"));
    }
}
