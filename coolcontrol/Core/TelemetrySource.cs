// TelemetrySource — explicit sensor selection, background-thread polling,
// resume reopen. Fixes: max-over-all Tctl guess + 120C cap hiding throttle,
// LHM Computer surviving S3/S4 unreliably, and WMI queries on the UI thread.
using LibreHardwareMonitor.Hardware;

namespace CoolControl.Core;

public sealed class TelemetrySource : IDisposable
{
    private readonly IAsusBackend _atk;
    private readonly CoolControlConfig _cfg;
    private Computer? _c;
    private readonly object _gate = new();
    private bool _disposed;
    private int _warmPolls;
    private int _zeroCpuPolls;
    private int _lastCpuTemp = -1;
    private DateTime _lastCpuTempAt = DateTime.MinValue;
    private bool _cpuZeroLogged;
    private string _lastHwInfoLog = "";
    private SmnTempSource? _smn;
    private CpuSource _lastGoodSource = CpuSource.None;

    public TelemetrySource(IAsusBackend atk, CoolControlConfig cfg)
    {
        _atk = atk;
        _cfg = cfg;
    }

    public void Open()
    {
        lock (_gate)
        {
            if (_c != null) return;
            try
            {
                // ============================================================
                // Driverless LHM (hardened build, libs/lhm/src-patched):
                // IsCpuEnabled stays FALSE. The stock LHM CPU group reads
                // temps/load/clocks through the WinRing0 kernel driver and,
                // on Renoir, through RyzenSMU's inpout physical-memory
                // mapping + SMU mailbox machinery — both removed from this
                // build, so enabling the CPU group could only yield empty
                // sensors and would misrepresent the security architecture.
                // CPU temperature: SmnTempSource (PawnIO, primary) with LHM
                // Tctl as fallback for other boards. CPU load/clock:
                // CpuLoadService (OS performance counters). GPU stays on
                // LHM (NVAPI/NVML — no driver involvement).
                //
                // (Before the hardening, with only the GPU flag set, LHM
                // enumerated the iGPU and the RTX 2060 and no CPU hardware
                // at all — which is why the CPU card once sat at "--" with
                // "CPU sensor unavailable". That problem was solved by the
                // PawnIO/SMN path, not by the LHM CPU group.)
                // ============================================================
                _c = new Computer { IsCpuEnabled = false, IsGpuEnabled = true };
                _c.Open();
                _warmPolls = 0;
                _zeroCpuPolls = 0;
                _cpuZeroLogged = false;
                _lastGoodSource = CpuSource.None;
                Log.W("sensors: LibreHardwareMonitor opened (driverless build, GPU-only; CPU via PawnIO/SMN)");
            }
            catch (Exception ex) { Log.W("sensors: LHM failed: " + ex.Message); }
        }
    }

    /// <summary>Resume path: the old code never re-initialized sensors after
    /// sleep, so temps could stick at -1 forever. Reopen on every resume.</summary>
    public void Resume()
    {
        lock (_gate)
        {
            try { _c?.Close(); } catch { }
            _c = null;
            _warmPolls = 0;
            _zeroCpuPolls = 0;
            _lastCpuTemp = -1;
            _lastCpuTempAt = DateTime.MinValue;
            _lastGoodSource = CpuSource.None;
            _smn?.Reset();
        }
        Open();
    }

    public TelemetrySnapshot Poll()
    {
        int cpuT = -1, gpuT = -1, cpuL = -1, gpuL = -1;
        int gpuClockMhz = -1;
        double gpuW = -1;
        double bestTctl = -1;
        double fallbackCpuTemp = -1;
        double clockSum = 0, avgClock = -1;
        int clockCount = 0, cpuClockMhz = -1;
        bool avgClockSeen = false;
        string? tctlName = null;
        bool cpuSensorSeen = false;
        lock (_gate)
        {
            try
            {
                if (_c != null)
                {
                    foreach (IHardware hw in _c.Hardware)
                    {
                        hw.Update();
                        if (hw.HardwareType == HardwareType.Cpu)
                        {
                            int coreSum = 0, coreCount = 0;
                            foreach (ISensor s in hw.Sensors)
                            {
                                if (s.Value == null) continue;
                                if (s.SensorType == SensorType.Temperature)
                                {
                                    // Explicit selection on 4800H: "Tctl/Tdie" >
                                    // "Package" > average of "Core #N".
                                    bool isTctl = s.Name.Contains("Tctl", StringComparison.OrdinalIgnoreCase)
                                        || s.Name.Contains("Tdie", StringComparison.OrdinalIgnoreCase);
                                    bool isPackage = s.Name.Contains("Package", StringComparison.OrdinalIgnoreCase);
                                    bool isCore = s.Name.StartsWith("Core", StringComparison.OrdinalIgnoreCase);
                                    double v = s.Value.Value;
                                    if (isTctl)
                                    {
                                        cpuSensorSeen = true;
                                        if (v > bestTctl) { bestTctl = v; tctlName = s.Name; }
                                    }
                                    else if (isPackage && v >= 15 && v > fallbackCpuTemp) fallbackCpuTemp = v;
                                    else if (isCore && v >= 15) { coreSum += (int)Math.Round(v); coreCount++; }
                                }
                                else if (s.SensorType == SensorType.Load && s.Name == "CPU Total")
                                {
                                    cpuL = (int)Math.Round(s.Value.Value);
                                }
                                else if (s.SensorType == SensorType.Clock)
                                {
                                    // "Current Clock": a package-wide average when
                                    // LHM exposes one, else the mean of the per-core
                                    // clocks. "Bus Speed" and the other non-core
                                    // clocks are excluded — averaging a 100 MHz bus
                                    // into core clocks would understate the part.
                                    // Non-finite values are the norm on this
                                    // Renoir board: every per-core Clock sensor
                                    // reports NaN. Casting NaN to int yields
                                    // int.MinValue, so it is rejected here and
                                    // the reader stays -1 ("--") instead of
                                    // printing a garbage megahertz figure.
                                    double cv = s.Value.Value;
                                    if (double.IsNaN(cv) || double.IsInfinity(cv) || cv <= 0) continue;
                                    if (s.Name.Contains("Average", StringComparison.OrdinalIgnoreCase)
                                        || s.Name.Contains("Total", StringComparison.OrdinalIgnoreCase))
                                    {
                                        avgClock = cv;
                                        avgClockSeen = true;
                                    }
                                    else if (s.Name.StartsWith("Core", StringComparison.OrdinalIgnoreCase)
                                        || s.Name.StartsWith("CPU Core", StringComparison.OrdinalIgnoreCase))
                                    {
                                        clockSum += cv;
                                        clockCount++;
                                    }
                                }
                            }
                            if (fallbackCpuTemp < 0 && coreCount > 0) fallbackCpuTemp = coreSum / (double)coreCount;
                            double clk = avgClockSeen ? avgClock : clockCount > 0 ? clockSum / clockCount : -1;
                            cpuClockMhz = double.IsNaN(clk) || double.IsInfinity(clk) || clk <= 0
                                ? -1
                                : (int)Math.Round(clk);
                        }
                        else if (hw.HardwareType == HardwareType.GpuNvidia)
                        {
                            foreach (ISensor s in hw.Sensors)
                            {
                                if (s.Value == null) continue;
                                if (s.SensorType == SensorType.Temperature && s.Name == "GPU Core")
                                    gpuT = (int)Math.Round(s.Value.Value);
                                else if (s.SensorType == SensorType.Power && (s.Name == "GPU Power" || s.Name == "GPU Package"))
                                    gpuW = s.Value.Value;
                                else if (s.SensorType == SensorType.Load && s.Name == "GPU Core")
                                    gpuL = (int)Math.Round(s.Value.Value);
                                else if (s.SensorType == SensorType.Clock && s.Name == "GPU Core")
                                {
                                    double gclk = s.Value.Value;
                                    gpuClockMhz = double.IsNaN(gclk) || double.IsInfinity(gclk) || gclk <= 0
                                        ? -1
                                        : (int)Math.Round(gclk);
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex) { Log.W("sensors poll: " + ex.Message); }
        }
        _warmPolls++;
        CpuSensorStatus cpuStatus = CpuSensorStatus.WarmingUp;
        DateTime? cpuValueAt = null;
        CpuSource cpuTempSource = CpuSource.None;
        string cpuSourceLabel = "";
        string cpuSourceReason = "";

        // SMN 0x59800 via PawnIO first (user-mandated order). WinRing0 — the
        // only CPU path LHM 0.9.4 can offer — installs an unsigned kernel
        // driver dynamically, so it must never be the primary dependency
        // even when it happens to work under elevation.
        if (_cfg.SmnEnabled)
        {
            _smn ??= new SmnTempSource();
            SmnCpuSample smn = _smn.Read();
            if (smn.IsValid)
            {
                cpuT = smn.Celsius;
                _lastCpuTemp = cpuT;
                _lastCpuTempAt = smn.At.ToUniversalTime(); // staleness field is UTC
                _lastGoodSource = CpuSource.Smu;
                _zeroCpuPolls = 0;
                _cpuZeroLogged = false;
                cpuStatus = CpuSensorStatus.Valid;
                cpuValueAt = smn.At;
                cpuTempSource = CpuSource.Smu;
                cpuSourceLabel = smn.Label;
                cpuSourceReason = "";
            }
            else
            {
                cpuSourceReason = smn.Reason;
                if (cpuSourceReason != _lastHwInfoLog)
                {
                    _lastHwInfoLog = cpuSourceReason;
                    Log.W("cpu temp: SMN/PawnIO unavailable: " + cpuSourceReason);
                }
            }
        }

        // LHM Tctl next. When SMN already produced a valid value this poll,
        // the LHM block below is skipped entirely (cpuTempSource != None).
        if (cpuTempSource == CpuSource.None && bestTctl >= 15)
        {
            cpuT = (int)Math.Round(bestTctl);
            _lastCpuTemp = cpuT;
            _lastCpuTempAt = DateTime.UtcNow;
            _zeroCpuPolls = 0;
            _cpuZeroLogged = false;
            cpuStatus = CpuSensorStatus.Valid;
            cpuValueAt = _lastCpuTempAt;
            cpuTempSource = CpuSource.Lhm;
            _lastGoodSource = CpuSource.Lhm;
        }
        else if (cpuTempSource == CpuSource.None && fallbackCpuTemp >= 15)
        {
            cpuT = (int)Math.Round(fallbackCpuTemp);
            cpuStatus = CpuSensorStatus.Valid;
            cpuTempSource = CpuSource.Lhm;
            _lastGoodSource = CpuSource.Lhm;
        }
        else if (cpuTempSource == CpuSource.None)
        {
            _zeroCpuPolls++;
            if (!_cpuZeroLogged)
            {
                Log.W("sensors: CPU Tctl/Tdie unavailable (value=" + bestTctl.ToString("F1") + ", seen=" + cpuSensorSeen + ")");
                _cpuZeroLogged = true;
            }
            if (_lastCpuTemp > 0 && (DateTime.UtcNow - _lastCpuTempAt).TotalSeconds <= 60)
            {
                cpuT = _lastCpuTemp;
                cpuStatus = CpuSensorStatus.Stale;
                cpuValueAt = _lastCpuTempAt;
                // Keep the provenance of whichever source produced the last
                // good value (SMN or HWiNFO CSV); LHM has never produced one
                // on this board, and a stale value must not outlive its source.
                cpuTempSource = _lastGoodSource == CpuSource.None ? CpuSource.Lhm : _lastGoodSource;
                if (cpuTempSource == CpuSource.Smu) cpuSourceLabel = SmnTempSource.Label;
            }
            else
            {
                cpuT = -1;
                cpuStatus = _warmPolls < 3 ? CpuSensorStatus.WarmingUp : CpuSensorStatus.Unavailable;
            }
        }

        // SMN recovery bookkeeping: when any source produced a value this poll
        // but the previous polls logged a PawnIO failure, clear the memo.
        if (cpuTempSource != CpuSource.None && _lastHwInfoLog.StartsWith("PawnIO"))
        {
            _lastHwInfoLog = "";
        }

        // Opt-in HWiNFO CSV fallback. LHM/SMN win whenever they produced a value
        // (Valid or the bounded Stale hold); the CSV is only consulted when
        // nothing else has. Display-only: no EC, no driver.
        if (cpuTempSource == CpuSource.None
            && _cfg.HwInfoFallbackEnabled
            && _cfg.HwInfoCsvPath.Length > 0)
        {
            HwInfoCpuSample hs = HwInfoCsvSource.ReadSample(_cfg.HwInfoCsvPath, _cfg.HwInfoCsvMaxAgeSec);
            if (hs.IsValid)
            {
                cpuT = hs.Celsius;
                _lastCpuTemp = cpuT;
                _lastCpuTempAt = hs.SampleAt.ToUniversalTime(); // already UTC kind; normalize defensively
                _lastGoodSource = CpuSource.HwInfoCsv;
                cpuStatus = CpuSensorStatus.Valid;
                cpuValueAt = hs.SampleAt;
                cpuTempSource = CpuSource.HwInfoCsv;
                cpuSourceLabel = hs.SourceLabel;
                if (_lastHwInfoLog != hs.SourceLabel)
                {
                    _lastHwInfoLog = hs.SourceLabel;
                    Log.W("cpu temp: HWiNFO CSV fallback active (" + hs.Reason + ")");
                }
            }
            else
            {
                cpuSourceReason = hs.Reason;
                if (cpuSourceReason != _lastHwInfoLog)
                {
                    _lastHwInfoLog = cpuSourceReason;
                    Log.W("cpu temp: HWiNFO CSV fallback rejected: " + cpuSourceReason);
                }
            }
        }
        else if (cpuTempSource == CpuSource.Lhm && _lastHwInfoLog != "" && !_lastHwInfoLog.StartsWith("PawnIO"))
        {
            _lastHwInfoLog = "";
        }

        // CPU load/clock: OS performance counters (driverless). LHM's CPU
        // group is disabled in the hardened build, so its Load/Clock sensors
        // no longer exist; the polling loop below simply never sees a CPU
        // hardware and cpuL/cpuClockMhz stay -1 before this call.
        (int svcLoad, int svcClockMhz) = CpuLoadService.Read();
        if (cpuL < 0) cpuL = svcLoad;
        if (cpuClockMhz < 0) cpuClockMhz = svcClockMhz;

        FanReading cpuFr = _atk.FanReading(DeviceIds.CpuFan);
        FanReading gpuFr = _atk.FanReading(DeviceIds.GpuFan);
        int cpuFan = cpuFr.Valid ? cpuFr.Rpm : -1;
        int gpuFan = gpuFr.Valid ? gpuFr.Rpm : -1;
        PowerPlanService.ReadBoost(out uint ac, out uint dc);
        return new TelemetrySnapshot(cpuT, gpuT, cpuL, gpuL, gpuW, cpuFan, gpuFan, ac, dc,
            DateTime.Now, cpuStatus, cpuValueAt, cpuTempSource, cpuSourceLabel, cpuSourceReason,
            cpuClockMhz, gpuClockMhz);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_gate)
        {
            try { _c?.Close(); } catch { }
            _c = null;
            _smn?.Dispose();
            _smn = null;
        }
    }
}
