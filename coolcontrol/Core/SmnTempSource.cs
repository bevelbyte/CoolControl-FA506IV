// SmnTempSource — the validated CPU die-temperature source for this machine:
// SMN 0x59800 (THM_TCON_CUR_TMP) on the Ryzen 7 4800H (Renoir), read through
// PawnIO's restricted signed-module mechanism (AMDFamily17, ioctl_read_smn).
//
// Evidence: diag/SMU_TEMP_EVIDENCE.md (liveness, Run-4) and
// diag/PAWNIO_VALIDATION.md (PawnIO path proven end-to-end on this machine,
// agreeing with the independent MMCONFIG route within 0.375 C).
//
// Security model (enforced by gate G34, not just by this comment):
//   - the ONLY SMN address used is the private constant below; no public API
//     accepts an address, so there is no "read arbitrary SMN" surface;
//   - read-only: no mailbox, no EC/DSTS writes, no PCI config writes, and no
//     physical-memory / port-I/O / unsigned-driver access anywhere in the
//     production tree (the rejected alternatives are named in
//     diag/SMU_TEMP_EVIDENCE.md and diag/PAWNIO_VALIDATION.md);
//   - PawnIO is an external, user-installed, signed driver prerequisite. It is
//     never bundled, never installed, never updated by CoolControl.
//
// Decode (Linux k10temp / LHM 0.9.6 convention, validated on this silicon):
//   t_x125 = (raw >> 21) * 0.125 C ; bit 19 (RANGE_SEL) set -> t_x125 - 49.
//
// Every failure produces a rejected record with a precise reason; a failure is
// never turned into a temperature, and 0 C can never be displayed as a value.
using System.Reflection;
using System.Runtime.InteropServices;

namespace CoolControl.Core;

/// <summary>One SMN 0x59800 sample. <see cref="Celsius"/> &lt;= 0 means "no
/// value"; <see cref="Reason"/> always says why, so callers can log or show it
/// instead of guessing.</summary>
public sealed record SmnCpuSample(int Celsius, DateTime At, string Label, string Reason)
{
    public bool IsValid => Celsius > 0;

    public static SmnCpuSample Reject(string reason)
        => new(-1, DateTime.MinValue, SmnTempSource.Label, reason);
}

public sealed class SmnTempSource : IDisposable
{
    public const string Label = "SMN 0x59800";

    // The one register this source may ever read. Deliberately private: the
    // application exposes no arbitrary-SMN surface (gate G34).
    private const uint SmnAddress = 0x00059800;

    private const uint RangeSelBit = 1u << 19;
    private const double TempFloorC = -40.0;   // below: parse artifact, not a die temp
    private const double TempCeilingC = 115.0; // above: artifact, not a die temp
    private const double PlausibilityFloorC = 15.0; // same floor the LHM path applies

    private LibreHardwareMonitor.PawnIo.AmdFamily17? _amd;
    private bool _latchChecked;
    private bool _disposed;

    /// <summary>True when the module handle is currently open and usable.
    /// IsLoaded lives on PawnIo (the inner handle), not the AmdFamily17
    /// wrapper, so the private field is read via reflection — the same
    /// display-only pattern the validated probe uses.</summary>
    public bool IsLoaded
    {
        get
        {
            if (_disposed || _amd == null) return false;
            var f = typeof(LibreHardwareMonitor.PawnIo.AmdFamily17).GetField("_pawnIo",
                BindingFlags.NonPublic | BindingFlags.Instance);
            return (f?.GetValue(_amd) as LibreHardwareMonitor.PawnIo.PawnIo)?.IsLoaded == true;
        }
    }

    private static bool PawnIoInstalled => LibreHardwareMonitor.PawnIo.PawnIo.IsInstalled;

    private static string PawnIoVersion
        => LibreHardwareMonitor.PawnIo.PawnIo.Version?.ToString() ?? "unknown";

    /// <summary>Read one temperature sample, or a rejected record that explains
    /// why. Never throws; never returns 0 as a value.</summary>
    public SmnCpuSample Read()
    {
        if (_disposed) return SmnCpuSample.Reject("SMN source disposed");
        try
        {
            if (!PawnIoInstalled)
                return SmnCpuSample.Reject("PawnIO not installed — run the official PawnIO setup (pawnio.eu)");
            if (!EnsureLoaded(out string loadReason))
                return SmnCpuSample.Reject(loadReason);

            uint raw = _amd!.ReadSmn(SmnAddress);

            // The validated stale detector: on the first read after the device
            // (re)open, two consecutive reads must agree. A latched bus shows up
            // as disagreement. After the first agreement this is not repeated —
            // it guards the channel, not every sample.
            if (!_latchChecked)
            {
                uint second = _amd.ReadSmn(SmnAddress);
                _latchChecked = true;
                if (second != raw)
                    return SmnCpuSample.Reject("SMN latch check failed (consecutive reads disagree)");
            }

            return Decode(raw, DateTime.Now);
        }
        catch (Exception ex)
        {
            // A dead handle (service stopped, device removed) is recoverable:
            // drop it so the next Read() reopens the module from scratch.
            try { _amd?.Close(); } catch { }
            _amd = null;
            _latchChecked = false;
            return SmnCpuSample.Reject("SMN read failed (" + ex.GetType().Name + ")");
        }
    }

    /// <summary>Pure decode + validation of one raw SMN 0x59800 value.
    /// Public because it is a pure function with no hardware or security
    /// surface (it accepts a raw value, not an address), so the gate fixture
    /// can exercise it against the validated vectors.</summary>
    public static SmnCpuSample Decode(uint raw, DateTime now)
    {
        if (raw == 0)
            return SmnCpuSample.Reject("SMN read returned zero (device/IOCTL failure or latched bus)");
        if (raw == 0xFFFFFFFF)
            return SmnCpuSample.Reject("invalid SMN raw (0xFFFFFFFF)");

        double t = (raw >> 21) * 0.125;
        if ((raw & RangeSelBit) != 0) t -= 49.0;

        if (double.IsNaN(t) || double.IsInfinity(t) || t < TempFloorC || t > TempCeilingC)
            return SmnCpuSample.Reject("implausible SMN temperature (" + t.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) + "C)");
        if (t < PlausibilityFloorC)
            return SmnCpuSample.Reject("SMN temperature below plausibility floor (" + t.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) + "C)");

        return new SmnCpuSample((int)Math.Round(t), now, Label, "");
    }

    private bool EnsureLoaded(out string reason)
    {
        if (IsLoaded) { reason = ""; return true; }

        // Distinguish the two failure stages so the flyout can say what to do:
        // the device ACL denies non-elevated handles (verified in
        // diag/PAWNIO_VALIDATION.md), which is a different problem from the
        // driver refusing the module.
        string access = CheckDeviceAccess();
        if (access.Length > 0) { reason = access; return false; }

        try
        {
            _amd = new LibreHardwareMonitor.PawnIo.AmdFamily17();
            _latchChecked = false; // a fresh channel gets a fresh latch check
            if (IsLoaded) { reason = ""; return true; }
            _amd = null;
            // The device opened but the driver refused the module
            // (wrong/absent PawnIO version, policy, or a corrupted module).
            reason = "PawnIO module load failed (PawnIO " + PawnIoVersion + ")";
            return false;
        }
        catch (Exception ex)
        {
            _amd = null;
            reason = "PawnIO module load failed (" + ex.GetType().Name + ", PawnIO " + PawnIoVersion + ")";
            return false;
        }
    }

    /// <summary>Probe the device with the exact flags LHM's loader uses.
    /// Both NT path spellings are tried (they resolve differently across
    /// token/session contexts on this build): the LHM form first, then the
    /// object-manager form that the validation probe used. Empty string =
    /// openable; otherwise the precise failure reason.</summary>
    private static unsafe string CheckDeviceAccess()
    {
        string[] paths =
        {
            @"\??\GLOBALROOT\Device\PawnIO",   // object-manager form (probe-verified)
            @"\\?\GLOBALROOT\Device\PawnIO",   // LHM loader form
        };
        int lastErr = -1;
        try
        {
            foreach (string p in paths)
            {
                var h = LibreHardwareMonitor.PawnIo.PInvoke.CreateFile(
                    p,
                    (uint)System.IO.FileAccess.ReadWrite,
                    LibreHardwareMonitor.PawnIo.PInvoke.FILE_SHARE_MODE.FILE_SHARE_READ
                        | LibreHardwareMonitor.PawnIo.PInvoke.FILE_SHARE_MODE.FILE_SHARE_WRITE,
                    null,
                    LibreHardwareMonitor.PawnIo.PInvoke.FILE_CREATION_DISPOSITION.OPEN_EXISTING,
                    LibreHardwareMonitor.PawnIo.PInvoke.FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_NORMAL,
                    null);
                if (!h.IsInvalid) { h.Dispose(); return ""; }
                lastErr = Marshal.GetLastWin32Error();
                if (lastErr == 5) return "PawnIO device access denied (run as admin)";
            }
            return lastErr == 2
                ? "PawnIO device not found (driver not loaded)"
                : "PawnIO device open failed (Win32 error " + lastErr + ")";
        }
        catch (Exception ex)
        {
            return "PawnIO device open failed (" + ex.GetType().Name + ")";
        }
    }

    /// <summary>Drop the module handle so the next read reopens cleanly
    /// (sleep/resume, service restart). Reuses TelemetrySource.Resume().</summary>
    public void Reset()
    {
        try { _amd?.Close(); } catch { }
        _amd = null;
        _latchChecked = false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Reset();
    }
}
