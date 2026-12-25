// CPU sensor availability is explicit: LHM can expose Tctl/Tdie with a
// zero value when its Ring0/SMU backend is unavailable. CoolControl never turns
// that sentinel into a fake temperature; it keeps a bounded last-good value
// and reports the sensor state to the UI.
namespace CoolControl.Core;

public enum CpuSensorStatus
{
    Unavailable,
    WarmingUp,
    Stale,
    Valid,
}

/// <summary>Which sensor actually produced the displayed CPU temperature.
/// <see cref="CpuSource.Lhm"/> always wins when LibreHardwareMonitor has a
/// real value; the HWiNFO CSV export is only consulted when LHM is invalid.</summary>
public enum CpuSource
{
    /// <summary>No temperature at all.</summary>
    None,
    /// <summary>LibreHardwareMonitor Tctl/Tdie (Ring0/SMU).</summary>
    Lhm,
    /// <summary>SMN 0x59800 via PawnIO's restricted signed module
    /// (AMDFamily17 ioctl_read_smn). Validated on this machine;
    /// see diag/SMU_TEMP_EVIDENCE.md and diag/PAWNIO_VALIDATION.md.</summary>
    Smu,
    /// <summary>Opt-in HWiNFO64 CSV log export (freshness-gated).</summary>
    HwInfoCsv,
}

public sealed record TelemetrySnapshot(
    int CpuTempC,
    int GpuTempC,
    int CpuLoadPct,
    int GpuLoadPct,
    double GpuPowerW,
    int CpuFanRpm,
    int GpuFanRpm,
    uint BoostAC,
    uint BoostDC,
    DateTime TakenAt,
    CpuSensorStatus CpuStatus = CpuSensorStatus.Unavailable,
    DateTime? CpuValueAt = null,
    CpuSource CpuTempSource = CpuSource.None,
    /// <summary>Short human label for <see cref="CpuTempSource"/> ("HWiNFO CSV"),
    /// or "" when the fallback was not used.</summary>
    string CpuSourceLabel = "",
    /// <summary>Why the opt-in fallback was rejected (stale rows, no column…).
    /// "" when it was not attempted or it succeeded.</summary>
    string CpuSourceReason = "",
    /// <summary>Current CPU clock in MHz (average of the core clocks, or the
    /// package average when LHM exposes one), or -1 when no clock sensor
    /// answered. -1 is rendered as "--"; a real 0 is never faked.</summary>
    int CpuClockMhz = -1,
    /// <summary>Current GPU core clock in MHz, or -1 when NVAPI (named NVML here historically; the lib's Nvidia path calls NvAPI, not NVML) has none.</summary>
    int GpuClockMhz = -1);
