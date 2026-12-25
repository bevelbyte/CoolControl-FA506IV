// CliRunner — --probe is READ-ONLY (DSTS + sensors, never DEVS).
// Fixes: old --probe called ApplyProfile (mutated EC) and bare int.Parse
// crashed on bad input.
using CoolControl.Core;

namespace CoolControl.Cli;

public static class CliRunner
{
    public const string MutexName = "Global\\CoolControl";

    public static int Run(string[] args, IAsusBackend atk, CoolControlConfig cfg, TelemetrySource tel)
    {
        string mode = args.Length > 0 ? args[0].ToLowerInvariant() : "";
        return mode switch
        {
            "--probe" => RunProbe(atk, tel),
            "--probe-watch" => RunProbeWatch(args, tel),
            "--hwinfo-parse" => RunHwInfoParse(args, cfg),
            "--profile" when args.Length > 1 => RunProfile(atk, cfg, args[1]),
            "--limit" when args.Length > 1 => RunLimit(atk, cfg, args[1]),
            "--diagnostic" => RunDiagnostic(tel, atk),
            "--diagnostic-matrix" => RunDiagnosticMatrix(tel, atk),
            "--sensordump" => SensorDump.Run(atk),
            _ => Usage(),
        };
    }

    private static void Say(string s)
    {
        try { Console.WriteLine(s); } catch { }
        Log.W("[cli] " + s);
    }

    private static int RunProbe(IAsusBackend atk, TelemetrySource tel)
    {
        Say("ATK=" + (atk.Open() ? "OK" : "FAIL"));
        if (!atk.Connected) { Say("PROBE_DONE"); return 1; }
        // Read-only: mode readback is constant 3 on this firmware — report raw.
        Say("MODE_RAW=" + atk.DevGetRaw(DeviceIds.PerfMode));
        Say("BATT_RAW=" + atk.DevGetRaw(DeviceIds.BatteryLimit));
        Say("KBD_LEVEL=" + KeyboardLight.ReadBrightness(atk));
        PowerPlanService.ReadBoost(out uint ac, out uint dc);
        Say("BOOST_AC=" + ac + " BOOST_DC=" + dc);
        tel.Open();
        TelemetrySnapshot s1 = tel.Poll();
        Thread.Sleep(900); // first LHM poll can be empty
        TelemetrySnapshot s = tel.Poll();
        Say("CPU_TEMP=" + s.CpuTempC
            + " CPU_SOURCE=" + s.CpuTempSource
            + " CPU_STATUS=" + s.CpuStatus
            + (s.CpuSourceLabel.Length > 0 ? " CPU_SOURCE_LABEL=" + s.CpuSourceLabel : "")
            + (s.CpuSourceReason.Length > 0 ? " CPU_SOURCE_REASON=" + s.CpuSourceReason : ""));
        Say("GPU_TEMP=" + s.GpuTempC);
        Say("CPU_CLK_MHZ=" + s.CpuClockMhz + " GPU_CLK_MHZ=" + s.GpuClockMhz);
        Say("POWER_PLAN=" + PowerPlanService.ActiveSchemeName(0));
        Say("CPU_LOAD=" + s.CpuLoadPct + " GPU_LOAD=" + s.GpuLoadPct
            + " GPU_W=" + (s.GpuPowerW < 0 ? "-1" : s.GpuPowerW.ToString("F1")));
        Say("CPU_FAN_RPM=" + s.CpuFanRpm);
        Say("GPU_FAN_RPM=" + s.GpuFanRpm);
        _ = s1;
        Say("PROBE_DONE");
        return 0;
    }

    private static int RunProfile(IAsusBackend atk, CoolControlConfig cfg, string v)
    {
        if (!int.TryParse(v, out int p) || !Profiles.IsValid(p))
        {
            Say("MODE result=INVALID_PROFILE (want 0/1/2)");
            return 2;
        }
        var engine = new PolicyEngine(atk, cfg);
        var outcome = engine.Reassert(ReassertReason.User, p);
        Say("MODE result=" + outcome.EcResult + (outcome.Success ? "" : " (NOT APPLIED)"));
        return outcome.Success ? 0 : 1;
    }

    private static int RunLimit(IAsusBackend atk, CoolControlConfig cfg, string v)
    {
        if (!int.TryParse(v, out int l) || !Profiles.IsValidChargeLimit(l))
        {
            Say("BATT result=INVALID_LIMIT (want 50-100 step 10)");
            return 2;
        }
        cfg.BatteryLimit = l;
        ConfigStore.Save(cfg);
        var engine = new PolicyEngine(atk, cfg);
        int r = engine.ApplyBattery();
        Say("BATT result=" + r);
        // The exit code must mirror the backend outcome: 0 only when the EC
        // accepted the DEVS write (result == 1), not on rejection.
        return r == 1 ? 0 : 1;
    }

    private static int RunDiagnostic(TelemetrySource tel, IAsusBackend atk)
    {
        Console.WriteLine("DIAGNOSTIC_FILE=" + Diagnostics.FilePath);
        Console.WriteLine(Diagnostics.Capture(tel, atk, "manual"));
        Console.WriteLine("DIAGNOSTIC_DONE");
        return 0;
    }

    private static int RunDiagnosticMatrix(TelemetrySource tel, IAsusBackend atk)
    {
        Console.WriteLine("DIAGNOSTIC_FILE=" + Diagnostics.FilePath);
        Console.Write(Diagnostics.CaptureMatrix(tel, atk));
        Console.WriteLine("DIAGNOSTIC_MATRIX_DONE");
        return 0;
    }

    // Manual-only reader for the opt-in HWiNFO CSV fallback. Read-only: it
    // opens one CSV file and never touches the EC. Exit 0 = fresh sample,
    // 1 = rejected (reason printed), so it can be scripted as an oracle.
    private static int RunHwInfoParse(string[] args, CoolControlConfig cfg)
    {
        string arg = args.Length > 1 ? args[1] : "";
        string path = arg.StartsWith("--") ? cfg.HwInfoCsvPath : (arg.Length > 0 ? arg : cfg.HwInfoCsvPath);

        Say("HWINFO_FALLBACK_ENABLED=" + cfg.HwInfoFallbackEnabled);
        Say("HWINFO_MAX_AGE_SEC=" + cfg.HwInfoCsvMaxAgeSec);
        Say("HWINFO_PATH=" + (path.Length > 0 ? path : "(unset)"));

        DateTime? mtimeUtc = null;
        long? bytes = null;
        try
        {
            var fi = new System.IO.FileInfo(path);
            if (fi.Exists) { mtimeUtc = fi.LastWriteTimeUtc; bytes = fi.Length; }
        }
        catch { }
        Say("HWINFO_FILE_MTIME_UTC=" + (mtimeUtc.HasValue ? mtimeUtc.Value.ToString("o") : "n/a"));
        Say("HWINFO_FILE_BYTES=" + (bytes.HasValue ? bytes.Value.ToString() : "n/a"));

        HwInfoCpuSample s = HwInfoCsvSource.ReadSample(path, cfg.HwInfoCsvMaxAgeSec);
        Say("HWINFO_CELSIUS=" + s.Celsius);
        Say("HWINFO_SAMPLE_AT_UTC=" + (s.IsValid ? s.SampleAt.ToString("o") : "n/a"));
        Say("HWINFO_SOURCE_LABEL=" + s.SourceLabel);
        Say("HWINFO_REASON=" + s.Reason);
        Say("HWINFO_PARSE_DONE");
        return s.IsValid ? 0 : 1;
    }

    // Read-only telemetry observation loop: one Poll() every 2 s for N seconds
    // (default 150, clamped 10..1800), machine-readable CSV-ish lines. May run
    // beside the GUI (Program.cs routes it around the single-instance mutex):
    // it performs no EC write, no profile change, nothing a second instance
    // could race on. This is the acceptance vehicle for runtime validation —
    // it exercises the application's own TelemetrySource, not a diag probe.
    private static int RunProbeWatch(string[] args, TelemetrySource tel)
    {
        int seconds = 150;
        if (args.Length > 1 && (!int.TryParse(args[1], out seconds) || seconds <= 0))
        {
            Say("WATCH result=INVALID_SECONDS");
            return 2;
        }
        seconds = Math.Clamp(seconds, 10, 1800);
        tel.Open();
        Thread.Sleep(900); // first LHM poll can be empty (warmup)
        Say("WATCH_START seconds=" + seconds);
        var end = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < end)
        {
            TelemetrySnapshot s = tel.Poll();
            Say(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "{0:o},temp={1},source={2},status={3},label={4},reason={5},load={6},cpuFan={7},gpuFan={8}",
                DateTime.UtcNow, s.CpuTempC, s.CpuTempSource, s.CpuStatus,
                s.CpuSourceLabel, s.CpuSourceReason, s.CpuLoadPct, s.CpuFanRpm, s.GpuFanRpm));
            Thread.Sleep(2000);
        }
        Say("WATCH_DONE");
        return 0;
    }

    private static int Usage()
    {
        Console.WriteLine("CoolControl (FA506IV only) — --probe | --probe-watch [seconds] | --profile 0|1|2 | --limit 50..100 | "
            + "--diagnostic | --diagnostic-matrix | --sensordump | --hwinfo-parse [path.csv]");
        return 2;
    }
}
