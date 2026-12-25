// CpuLoadService — driverless CPU utilization and effective clock for the
// dashboard CPU card, from the OS's own performance counters
// (HKEY_PERFORMANCE_DATA; no driver, no elevation, no services).
//
// History: CPU load/clock used to come from LibreHardwareMonitor's CPU
// group ("CPU Total" load, per-core clocks), whose values are computed from
// performance-counter MSRs read through the WinRing0 kernel driver.
// CoolControl's hardened LHM build (libs/lhm/src-patched) contains no
// kernel-driver path at all, so the LHM CPU group cannot provide load or
// clocks — by design. This service fills the gap with the same class of
// data Windows Task Manager uses.
//
// Clock semantics (final-audit fix, 2026-09-19): the old implementation read
// the raw "Processor Frequency" counter, which this machine pins at exactly
// base clock (2900 MHz) through idle, 99% all-core load and recovery — proven
// static by diag/audit/hw_probe_out.txt. The live signal is
// "% Processor Performance" (measured 92.0-99.9% across the same states):
// effective MHz = MaxClockSpeed (Win32_Processor, captured once — a static
// hardware property) x perf% / 100. That is the derivation Task Manager uses.
// Utilization is measured over the window between consecutive polls
// (CounterSample.Calculate applies the PERF_100NSEC_TIMER_INV math), which
// matches the dashboard refresh cadence. If the counters or the base clock
// are unavailable, both values stay -1 and the card shows "--" — honest
// absence, never a fake value.
using System.Diagnostics;
using System.Management;

namespace CoolControl.Core;

public static class CpuLoadService
{
    private const string Category = "Processor Information";
    private const string LoadCounter = "% Processor Time";
    private const string PerfCounter = "% Processor Performance";
    private const string Instance = "_Total";

    private static readonly object Gate = new();
    private static PerformanceCounter? _load;
    private static PerformanceCounter? _perf;
    private static int _baseMhz;
    private static CounterSample _lastSample;
    private static bool _primed;

    public static (int LoadPct, int ClockMhz) Read()
    {
        lock (Gate)
        {
            int load = -1, mhz = -1;
            try
            {
                if (_load == null)
                {
                    _load = new PerformanceCounter(Category, LoadCounter, Instance);
                    _perf = new PerformanceCounter(Category, PerfCounter, Instance);
                    _baseMhz = ReadBaseClockMhz();
                    _lastSample = _load.NextSample(); // prime the window baseline
                    _primed = true;
                    // First call: baseline only. A utilization figure needs a
                    // non-zero measurement window, which only exists between
                    // polls; the clock (a raw counter) is valid immediately.
                    mhz = ReadClockMhz();
                    return (load, mhz);
                }

                if (_primed)
                {
                    CounterSample cur = _load.NextSample();
                    float v = CounterSample.Calculate(_lastSample, cur);
                    _lastSample = cur;
                    if (!float.IsNaN(v) && !float.IsInfinity(v))
                        load = Math.Clamp((int)Math.Round(v), 0, 100);
                }

                mhz = ReadClockMhz();
            }
            catch
            {
                // Counter category missing or unreadable on this OS: honest
                // "--" for load/clock. Never invent a value.
                load = -1;
                mhz = -1;
            }
            return (load, mhz);
        }
    }

    private static int ReadClockMhz()
    {
        if (_perf == null || _baseMhz <= 0) return -1;
        float pct = _perf.NextValue();
        if (float.IsNaN(pct) || float.IsInfinity(pct) || pct <= 0) return -1;
        // Boost legitimately exceeds 100% of base; an absurd multiple means a
        // garbage sample, not a 4 GHz+ core.
        if (pct > 200) return -1;
        return (int)Math.Round(_baseMhz * pct / 100.0);
    }

    private static int ReadBaseClockMhz()
    {
        try
        {
            using var s = new ManagementObjectSearcher("SELECT MaxClockSpeed FROM Win32_Processor");
            foreach (ManagementObject o in s.Get())
            {
                uint mhz = Convert.ToUInt32(o["MaxClockSpeed"]);
                if (mhz > 0) return (int)mhz;
            }
        }
        catch { }
        return 0;
    }
}
