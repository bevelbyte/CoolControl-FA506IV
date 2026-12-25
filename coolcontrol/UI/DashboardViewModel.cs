using System.ComponentModel;
using System.Runtime.CompilerServices;
using CoolControl.Core;

namespace CoolControl.UI;

/// <summary>
/// Dashboard view-model. Telemetry arrives from a background timer; the old
/// code ran LHM + 2x WMI on the UI thread every 2s (UI stalls). Every value is
/// a pre-formatted string so the XAML stays declarative, and every unknown is
/// "--" — never a synthesized 0.
/// </summary>
public sealed class DashboardViewModel : INotifyPropertyChanged
{
    private string _cpuTemp = "--";
    private string _cpuPct = "--";
    private string _cpuClock = "--";
    private string _cpuNote = "";
    private bool _cpuWarn;
    private string _gpuTemp = "--";
    private string _gpuPct = "--";
    private string _gpuClock = "--";
    private string _gpuPower = "--";
    private string _fanCpuRpm = "n/a";
    private string _fanGpuRpm = "n/a";
    private string _fanCpuPctLabel = "--";
    private string _fanGpuPctLabel = "--";
    private int _fanCpuPct;
    private int _fanGpuPct;
    private string _fanMaxLabel = "Max 5,800 RPM";
    private string _fanNote = "";
    private string _chargeLimitLabel = "--";
    private string _battery = "--";
    private string _batteryHealth = "Checking…";
    private string _batteryRemaining = "";
    private string _profile = "Balanced";
    private string _profileNote = "";
    private string _windowsPlan = "Windows: --";
    private string _cpuBoostState = "Off";

    public string CpuTemp { get => _cpuTemp; set => Set(ref _cpuTemp, value); }
    public string CpuPct { get => _cpuPct; set => Set(ref _cpuPct, value); }
    public string CpuClock { get => _cpuClock; set => Set(ref _cpuClock, value); }
    public string CpuNote { get => _cpuNote; set => Set(ref _cpuNote, value); }
    /// <summary>True while the CPU reading is stale/unavailable/warming, so the
    /// card can flag it instead of looking like a healthy idle machine.</summary>
    public bool CpuWarn { get => _cpuWarn; set => Set(ref _cpuWarn, value); }
    public string GpuTemp { get => _gpuTemp; set => Set(ref _gpuTemp, value); }
    public string GpuPct { get => _gpuPct; set => Set(ref _gpuPct, value); }
    public string GpuClock { get => _gpuClock; set => Set(ref _gpuClock, value); }
    public string GpuPower { get => _gpuPower; set => Set(ref _gpuPower, value); }
    public string FanCpuRpm { get => _fanCpuRpm; set => Set(ref _fanCpuRpm, value); }
    public string FanGpuRpm { get => _fanGpuRpm; set => Set(ref _fanGpuRpm, value); }
    public string FanCpuPctLabel { get => _fanCpuPctLabel; set => Set(ref _fanCpuPctLabel, value); }
    public string FanGpuPctLabel { get => _fanGpuPctLabel; set => Set(ref _fanGpuPctLabel, value); }
    public int FanCpuPct { get => _fanCpuPct; set => Set(ref _fanCpuPct, value); }
    public int FanGpuPct { get => _fanGpuPct; set => Set(ref _fanGpuPct, value); }
    public string FanMaxLabel { get => _fanMaxLabel; set => Set(ref _fanMaxLabel, value); }
    public string FanNote { get => _fanNote; set => Set(ref _fanNote, value); }
    public string ChargeLimitLabel { get => _chargeLimitLabel; set => Set(ref _chargeLimitLabel, value); }
    public string Battery { get => _battery; set => Set(ref _battery, value); }
    public string BatteryHealth { get => _batteryHealth; set => Set(ref _batteryHealth, value); }
    /// <summary>Authoritative Windows remaining-time label (BatteryLifeTime
    /// seconds, never estimated) — empty on AC, "Remaining: --" when Windows
    /// reports nothing on battery.</summary>
    public string BatteryRemaining { get => _batteryRemaining; set => Set(ref _batteryRemaining, value); }
    public string Profile { get => _profile; set => Set(ref _profile, value); }
    public string ProfileNote { get => _profileNote; set => Set(ref _profileNote, value); }
    public string WindowsPlan { get => _windowsPlan; set => Set(ref _windowsPlan, value); }
    /// <summary>Compact ON/OFF echo of the EFFECTIVE boost state: Silent's
    /// override is visible as Off even when the saved preference is On; any
    /// non-Silent profile shows the saved preference again.</summary>
    public string CpuBoostState { get => _cpuBoostState; set => Set(ref _cpuBoostState, value); }

    /// <summary>Pure label mapping for the CPU Boost row, fixture-pinned:
    /// a missing/absent choice must read as Off, never as a fabricated On.</summary>
    public static string CpuBoostLabel(bool enabled) => enabled ? "On" : "Off";

    /// <summary>The panel echoes the EFFECTIVE boost state — what the policy
    /// is applying right now — not the saved preference: while Silent is
    /// active the override must be visible as Off even when the user's saved
    /// CpuBoostEnabled choice is On, and any non-Silent profile shows the
    /// saved choice again. Pure single-source: delegates to the boost owner
    /// (PowerPlanService.EffectiveCpuBoost); fixture-tested.</summary>
    public static string CpuBoostDisplay(bool savedPreference, int profile)
        => CpuBoostLabel(PowerPlanService.EffectiveCpuBoost(savedPreference, profile));
    public bool HasProfileNote => _profileNote.Length > 0;

    public void ApplySnapshot(TelemetrySnapshot s, int profile, int batteryPct, bool plugged,
        int fanMaxCpu = FanMax.SeedMax, int fanMaxGpu = FanMax.SeedMax)
    {
        CpuTemp = s.CpuTempC > 0 ? s.CpuTempC + "°C" : "--";
        CpuPct = s.CpuLoadPct >= 0 ? s.CpuLoadPct + "%" : "--";
        CpuClock = Clock(s.CpuClockMhz);
        string boost = s.BoostAC == 0 ? "Boost off" : s.BoostAC != 0xFFFFFFFF ? "Boost on" : "";
        CpuNote = s.CpuStatus switch
        {
            CpuSensorStatus.Valid => Join(boost,
                s.CpuTempSource == CpuSource.HwInfoCsv
                    ? (s.CpuSourceLabel.Length > 0 ? s.CpuSourceLabel : "HWiNFO CSV")
                    : s.CpuTempSource == CpuSource.Smu
                        ? (s.CpuSourceLabel.Length > 0 ? s.CpuSourceLabel : SmnTempSource.Label)
                        : ""),
            CpuSensorStatus.Stale when s.CpuValueAt.HasValue =>
                // CpuValueAt is UTC (staleness field normalized at the source);
                // a local Now here would offset the age by the timezone.
                "last reading " + Math.Max(1, (int)(DateTime.UtcNow - s.CpuValueAt.Value).TotalSeconds) + "s ago",
            CpuSensorStatus.WarmingUp => "CPU sensor warming up",
            _ => "CPU sensor unavailable" + ReasonSuffix(s),
        };
        CpuWarn = s.CpuStatus != CpuSensorStatus.Valid;

        GpuTemp = s.GpuTempC > 0 ? s.GpuTempC + "°C" : "--";
        GpuPct = s.GpuLoadPct >= 0 ? s.GpuLoadPct + "%" : "--";
        GpuClock = Clock(s.GpuClockMhz);
        GpuPower = s.GpuPowerW >= 0 ? s.GpuPowerW.ToString("F1") + " W" : "--";

        FanCpuRpm = FormatFanRpm(s.CpuFanRpm);
        FanGpuRpm = FormatFanRpm(s.GpuFanRpm);
        FanCpuPct = BarPercent(s.CpuFanRpm, fanMaxCpu);
        FanGpuPct = BarPercent(s.GpuFanRpm, fanMaxGpu);
        FanCpuPctLabel = PctLabel(s.CpuFanRpm, fanMaxCpu);
        FanGpuPctLabel = PctLabel(s.GpuFanRpm, fanMaxGpu);
        FanMaxLabel = fanMaxCpu == fanMaxGpu
            ? "Max " + fanMaxCpu.ToString("N0") + " RPM"
            : "Max " + fanMaxCpu.ToString("N0") + " / " + fanMaxGpu.ToString("N0") + " RPM";

        // The card shows the charge limit; the live level is called out
        // separately so 80% limit and 80% now are never the same number twice.
        Battery = "Now " + Math.Max(0, batteryPct) + "% · " + (plugged ? "AC" : "battery");
        Profile = Profiles.Name(profile);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    // The fallback rejection reason is a short string generated in
    // HwInfoCsvSource or SmnTempSource, so the flyout can say WHY no source
    // produced a value instead of silently showing "--". With no rejection to
    // report, the cause is the board itself: LibreHardwareMonitor's Tctl/Tdie
    // read returns 0.0 on this FA506IV, which is why the card stays at "--".
    // When the SMN/PawnIO source is disabled by policy, say that too.
    private static string ReasonSuffix(TelemetrySnapshot s)
        => s.CpuSourceReason.Length > 0
            ? " (" + Truncate(s.CpuSourceReason, 58) + ")"
            : " (no SMU Tctl on this board)";

    private static string Truncate(string s, int max)
        => s.Length <= max ? s : s.Substring(0, max - 1) + "…";

    private static string Join(string a, string b)
        => a.Length == 0 ? b : b.Length == 0 ? a : a + " · " + b;

    /// <summary>MHz in the two shapes the panel uses: "3.2 GHz" from 1000 MHz
    /// up, "300 MHz" below. A missing sensor renders "--": a fabricated zero
    /// would be indistinguishable from a real, parked core.</summary>
    private static string Clock(int mhz)
    {
        if (mhz <= 0) return "--";
        return mhz >= 1000 ? (mhz / 1000.0).ToString("F1") + " GHz" : mhz + " MHz";
    }

    // The observed max is learned, not firmware-reported. Absolute RPM is what
    // is shown (a percentage over an unverified max reads as false precision),
    // and both the label and the bar gate on FanMax.Percent so an invalid
    // reading can never render as a real 0 RPM / 0% row.
    private static string FormatFanRpm(int rpm)
    {
        if (FanMax.Percent(rpm, FanMax.SanityCeiling) < 0) return "n/a";
        return rpm.ToString("N0") + " RPM";
    }

    private static string PctLabel(int rpm, int max)
    {
        int pct = FanMax.Percent(rpm, max);
        return pct < 0 ? "--" : pct + "%";
    }

    private static int BarPercent(int rpm, int max)
    {
        int pct = FanMax.Percent(rpm, max);
        return pct < 0 ? 0 : pct;
    }

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
