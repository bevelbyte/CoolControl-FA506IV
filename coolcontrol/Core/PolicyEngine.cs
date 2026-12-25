// PolicyEngine — explicit re-assertion state machine. Replaces 4 scattered
// timers + SystemEvents handler in the old Form constructor.
// Key fix: requested-vs-Observed reconciliation. Mode readback is a constant 3
// on FA506IV.320, so the EC write result code is the only feedback. A failed
// write (result != 1) is surfaced, never painted as success.
using System.Diagnostics;

namespace CoolControl.Core;

public enum ReassertReason
{
    Startup,
    ResumeEarly,      // +3s after resume
    ResumeLate,       // +15s after resume
    Periodic,         // 5-minute ensure
    PowerSourceChanged,
    User,
}

public sealed class ReassertOutcome
{
    public int Requested { get; init; }
    public int Observed { get; init; }
    public int EcResult { get; init; }
    public bool Success => EcResult == 1;
    public ReassertReason Reason { get; init; }
    public string Error => Success ? "" : "DEVS_RESULT_" + EcResult;
}

public sealed class PolicyEngine
{
    private readonly IAsusBackend _atk;
    private readonly CoolControlConfig _cfg;

    public PolicyEngine(IAsusBackend atk, CoolControlConfig cfg)
    {
        _atk = atk;
        _cfg = cfg;
    }

    public int PolicyProfile(bool plugged, int onAc, int onBattery)
    {
        return plugged ? onAc : onBattery;
    }

    public ReassertOutcome Reassert(ReassertReason reason, int wanted)
    {
        var sw = Stopwatch.StartNew();
        int result = _atk.DevSet(DeviceIds.PerfMode, (uint)wanted);
        bool ok = result == 1;
        // Reconcile: the shadow Observed state only advances on verified EC accept.
        int Observed = ok ? wanted : _cfg.CurrentProfile;
        if (ok)
        {
            _cfg.CurrentProfile = Observed;
            ConfigStore.Save(_cfg);
        }
        if (!ok)
        {
            StructuredLog.Op("FA506IV", "performance-mode", "error",
                "DEVS_RESULT", sw.ElapsedMilliseconds,
                $"profile={wanted};reason={reason};observed={Observed}");
            Log.W($"profile {wanted} ({reason}) DEVS FAILED result={result} observed={Observed}");
        }
        if (ok)
        {
            // Single boost writer (G38): every reassert reason — Startup,
            // ResumeEarly/Late, Periodic, PowerSourceChanged, User — applies the
            // user's CPU Boost choice here; it can never be reverted by a
            // profile tick. A failed write is surfaced, never painted as success.
            if (!PowerPlanService.ApplyForProfile(_cfg, Observed))
            {
                StructuredLog.Op("FA506IV", "boost-policy", "error",
                    "WRITE_FAILED", sw.ElapsedMilliseconds,
                    $"cpuBoost={_cfg.CpuBoostEnabled};profile={Observed};reason={reason}");
            }
        }
        return new ReassertOutcome
        {
            Requested = wanted,
            Observed = Observed,
            EcResult = result,
            Reason = reason,
        };
    }

    public int ApplyBattery()
    {
        var sw = Stopwatch.StartNew();
        int r = _atk.DevSet(DeviceIds.BatteryLimit, (uint)_cfg.BatteryLimit);
        if (r != 1)
        {
            StructuredLog.Op("FA506IV", "battery-charge-limit", "error",
                "DEVS_RESULT", sw.ElapsedMilliseconds, $"limit={_cfg.BatteryLimit}");
            Log.W($"battery limit {_cfg.BatteryLimit} DEVS FAILED result={r}");
        }
        return r;
    }
}
