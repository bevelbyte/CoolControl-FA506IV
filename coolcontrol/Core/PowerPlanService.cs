// PowerPlanService — Windows CPU boost (PERFBOOSTMODE), the main idle-heat
// lever on the 4800H. Fixes the old bugs: toggle-off-in-Silent re-disabling
// boost, BoostDCOrig captured but never restored, and spurious SetActiveScheme.
using System.Runtime.InteropServices;
using System.Text;

namespace CoolControl.Core;

public static class PowerPlanService
{
    [DllImport("powrprof.dll")] private static extern uint PowerGetActiveScheme(IntPtr user, out IntPtr guid);
    [DllImport("powrprof.dll")] private static extern uint PowerReadACValueIndex(IntPtr root, ref Guid scheme, ref Guid subgroup, ref Guid setting, ref uint value);
    [DllImport("powrprof.dll")] private static extern uint PowerReadDCValueIndex(IntPtr root, ref Guid scheme, ref Guid subgroup, ref Guid setting, ref uint value);
    [DllImport("powrprof.dll")] private static extern uint PowerWriteACValueIndex(IntPtr root, ref Guid scheme, ref Guid subgroup, ref Guid setting, uint value);
    [DllImport("powrprof.dll")] private static extern uint PowerWriteDCValueIndex(IntPtr root, ref Guid scheme, ref Guid subgroup, ref Guid setting, uint value);
    [DllImport("powrprof.dll")] private static extern uint PowerSetActiveScheme(IntPtr user, ref Guid scheme);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr p);
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHLoadIndirectString(string source, StringBuilder outBuf, int outBufSize, IntPtr reserved);

    private static Guid SubProcessor = new("54533251-82be-4824-96c1-47b60b740d00");
    private static Guid BoostMode = new("be337238-0d82-4146-a960-4f3749d470c7");

    // Win11 22H2+ exposes the Settings "Power mode" (Best power efficiency /
    // Balanced / Best performance) as overlay schemes, distinct from the legacy
    // power plan. Verified live on this FA506IV (diag/audit/hw_probe_out.txt):
    // the legacy active scheme is always "Balanced" while the overlay API
    // returns the mode the user picked in Settings. Read-only.
    [DllImport("powrprof.dll")] private static extern uint PowerGetEffectiveOverlayScheme(out Guid scheme);

    // Verified live on this machine: with Settings "Power mode" = Best
    // performance the overlay API returned ded574b5… (hw_probe_out.txt).
    // 961cc777… carries the FriendlyName "Better Battery-life Overlay"
    // (Settings label: Best power efficiency). 3af9b8d9… ("High Performance
    // Overlay") is NOT hard-mapped — its Settings-label mapping was not
    // verified, so it resolves through the registry FriendlyName instead.
    private static Guid BestPerfOverlay = new("ded574b5-45a0-4f42-8737-46345c09c238");
    private static Guid BatteryOverlay = new("961cc777-2547-4f9d-8174-7d86181b8a7a");
    private static Guid LegacyBalanced = new("381b4222-f694-41f0-9685-ff5bb260df2e");

    private static Guid ActiveScheme()
    {
        PowerGetActiveScheme(IntPtr.Zero, out IntPtr p);
        try { return (Guid)Marshal.PtrToStructure(p, typeof(Guid))!; }
        finally { LocalFree(p); }
    }

    /// <summary>Drop the cached scheme/overlay names so the next read is
    /// authoritative. CoolControl calls this when it has just applied a
    /// policy change and the footer must not serve a stale label; the
    /// 5-minute refresh stays as the background consistency net. Read-only —
    /// no policy is touched here.</summary>
    public static void InvalidateNameCaches()
    {
        _schemeNameAt = DateTime.MinValue;
        _modeNameAt = DateTime.MinValue;
    }

    private static string _schemeName = "";
    private static DateTime _schemeNameAt = DateTime.MinValue;

    /// <summary>
    /// Friendly name of the ACTIVE Windows power scheme ("Balanced") for the
    /// status footer. Resolves the same GUID the boost levers already read,
    /// then its registered indirect string ("@%SystemRoot%\system32\
    /// powrprof.dll,-3,High performance"). Cached, display-only, never throws:
    /// an unresolvable name returns "" and the footer shows "--" instead of a
    /// guess. Read-only — no scheme is written or activated here.
    /// </summary>
    public static string ActiveSchemeName(int cacheSeconds = 60)
    {
        try
        {
            if (_schemeName.Length > 0 && (DateTime.UtcNow - _schemeNameAt).TotalSeconds < cacheSeconds)
                return _schemeName;
            string name = ResolveSchemeName(ActiveScheme());
            if (name.Length > 0)
            {
                _schemeName = name;
                _schemeNameAt = DateTime.UtcNow;
            }
            return name.Length > 0 ? name : _schemeName;
        }
        catch { return _schemeName; }
    }

    /// <summary>
    /// The Win11 "Power mode" the user set in Settings, or "" when the OS does
    /// not expose an overlay (pre-22H2 / unresolvable GUID) — callers fall
    /// back to the legacy scheme name. Known overlay GUIDs map to the Settings
    /// labels; anything else resolves through the registry FriendlyName.
    /// Read-only — never activates a scheme.
    /// </summary>
    public static string EffectivePowerModeName(int cacheSeconds = 15)
    {
        try
        {
            if (_modeName.Length > 0 && (DateTime.UtcNow - _modeNameAt).TotalSeconds < cacheSeconds)
                return _modeName;
            string name = "";
            if (PowerGetEffectiveOverlayScheme(out Guid overlay) == 0)
            {
                name = OverlayModeLabel(overlay);
                if (name.Length == 0) name = ResolveSchemeName(overlay);
            }
            if (name.Length > 0)
            {
                _modeName = name;
                _modeNameAt = DateTime.UtcNow;
            }
            return name;
        }
        catch { return _modeName; }
    }

    private static string _modeName = "";
    private static DateTime _modeNameAt = DateTime.MinValue;

    /// <summary>GUID → Settings label for the known Win11 overlay schemes;
    /// "" for unknown GUIDs (the caller falls back to the registry
    /// FriendlyName). Pure and fixture-tested — the live overlay GUID must
    /// never be hard-mapped to a guessed label.</summary>
    internal static string OverlayModeLabel(Guid overlay)
    {
        if (overlay == BestPerfOverlay) return "Best performance";
        if (overlay == BatteryOverlay) return "Best power efficiency";
        if (overlay == LegacyBalanced) return "Balanced";
        return "";
    }

    private static string ResolveSchemeName(Guid scheme)
    {
        try
        {
            // The PowerSchemes subkeys are brace-less GUIDs ("381b4222-…");
            // "B" is only tried second because some images store both. Reading
            // the braced form alone returned nothing on this machine, which is
            // how the footer ended up with an empty plan name.
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                    @"SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes\" + scheme.ToString("D"))
                ?? Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                    @"SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes\" + scheme.ToString("B"));
            if (key?.GetValue("FriendlyName") is not string raw || raw.Trim().Length == 0) return "";
            string s = raw.Trim();
            var sb = new StringBuilder(256);
            if (SHLoadIndirectString(s, sb, sb.Capacity, IntPtr.Zero) == 0 && sb.Length > 0) return sb.ToString();
            // Indirect strings are "@dll,-id,Display Name": fall back to the
            // display-name segment rather than showing the raw resource path.
            int comma = s.LastIndexOf(',');
            return comma >= 0 && comma < s.Length - 1 ? s.Substring(comma + 1).Trim() : "";
        }
        catch { return ""; }
    }

    /// <summary>Read PERFBOOSTMODE AC/DC from the active scheme. Returns true
    /// only when both reads succeeded (ERROR_SUCCESS); 0xFFFFFFFF values with a
    /// false result mean the scheme is unreadable, not that boost is disabled.
    /// Existing call sites ignore the result; ApplyForProfile's idempotence
    /// gate depends on it.</summary>
    public static bool ReadBoost(out uint ac, out uint dc)
    {
        ac = 0xFFFFFFFF; dc = 0xFFFFFFFF;
        try
        {
            Guid s = ActiveScheme();
            uint ra = PowerReadACValueIndex(IntPtr.Zero, ref s, ref SubProcessor, ref BoostMode, ref ac);
            uint rd = PowerReadDCValueIndex(IntPtr.Zero, ref s, ref SubProcessor, ref BoostMode, ref dc);
            return ra == 0 && rd == 0;
        }
        catch { return false; }
    }

    // PERFBOOSTMODE values this product writes. 2 (Aggressive) lets the CPU
    // boost above the guaranteed level, 5 (Aggressive At Guaranteed) requests
    // nothing above guaranteed — on this FA506IV/4800H the boot-time policy
    // follows PERFBOOSTMODE (diag/audit/BOOSTMODE_DISCRIMINATOR_PROCEDURE.md:
    // mode 2 boots CPB_DIS=False, mode 5 boots CPB_DIS=True), so these two
    // values are the ON/OFF hardware behavior of the CPU Boost choice.
    internal const uint BoostModeOn = 2;
    internal const uint BoostModeOff = 5;

    public static bool WriteBoost(uint ac, uint dc)
    {
        try
        {
            Guid s = ActiveScheme();
            uint wc = PowerWriteACValueIndex(IntPtr.Zero, ref s, ref SubProcessor, ref BoostMode, ac);
            uint wd = PowerWriteDCValueIndex(IntPtr.Zero, ref s, ref SubProcessor, ref BoostMode, dc);
            if (wc != 0 || wd != 0) return false;
            return ApplyScheme(s);
        }
        catch { return false; }
    }

    /// <summary>
    /// Capture originals once, per current scheme family is out of scope —
    /// capture once and treat as the restore point (documented behavior).
    /// Migration note: CpuBoostEnabled is deliberately NOT seeded from the
    /// live policy here. The stored choice is the single source of truth; a
    /// config written before the key existed deserializes to the C# default
    /// (false = OFF = the historical effective mode-5 behavior), and an
    /// external PERFBOOSTMODE change (diag scripts, Windows) must never
    /// silently rewrite the user's stored choice at startup.
    /// </summary>
    public static void CaptureOriginals(CoolControlConfig cfg)
    {
        if (cfg.BoostACOrig == 0xFFFFFFFF || cfg.BoostDCOrig == 0xFFFFFFFF)
        {
            ReadBoost(out uint ac, out uint dc);
            if (cfg.BoostACOrig == 0xFFFFFFFF) cfg.BoostACOrig = ac;
            if (cfg.BoostDCOrig == 0xFFFFFFFF) cfg.BoostDCOrig = dc;
            ConfigStore.Save(cfg);
            Log.W($"captured original boost AC={cfg.BoostACOrig} DC={cfg.BoostDCOrig}");
        }
    }

    /// <summary>
    /// The two boost concepts (pure). CpuBoostEnabled is the user's SAVED
    /// preference; the effective choice is what the policy applies right now:
    /// effective = profile == Silent ? false : CpuBoostEnabled. Silent is an
    /// effective-state override, never a modification of the saved
    /// preference: while Silent is active the policy is unconditionally OFF
    /// (PERFBOOSTMODE 5, Aggressive At Guaranteed) — even when the saved
    /// preference is ON — and leaving Silent restores the saved choice
    /// without any config write. Effective ON = 2 (Aggressive) on AC and DC.
    /// </summary>
    internal static bool EffectiveCpuBoost(bool cpuBoostEnabled, int profile)
        => profile != (int)Profile.Silent && cpuBoostEnabled;

    internal static (uint ac, uint dc) DesiredBoostMode(bool cpuBoostEnabled, int profile)
        => EffectiveCpuBoost(cpuBoostEnabled, profile)
            ? (BoostModeOn, BoostModeOn)
            : (BoostModeOff, BoostModeOff);

    /// <summary>
    /// Apply the CPU Boost choice for the current profile state — the ONE
    /// production boost writer. Every reassert path (Startup, ResumeEarly,
    /// ResumeLate, Periodic, PowerSourceChanged, User) converges here through
    /// PolicyEngine.Reassert, and the UI toggle calls it directly, so the
    /// user's CpuBoostEnabled choice cannot be reverted by a profile tick.
    /// Write is skipped when the scheme already holds the desired values
    /// (idempotent — the periodic ensure tick never rewrites the registry).
    /// Returns true when the active policy matches the desired state, whether
    /// by write or by being already correct; false only on a failed write or
    /// unreadable scheme.
    /// </summary>
    // Writing a value index only changes the stored scheme; Windows keeps
    // running the old policy until the scheme is re-activated (verified live
    // 2026-12-13: mode 5 stored but CPU still boosting to ~4 GHz, then
    // capped at 2.9 GHz right after powercfg /setactive). So every write is
    // followed by PowerSetActiveScheme on the same scheme, and the first call
    // in each process applies once even when the stored value already matches,
    // in case an earlier write was never activated.
    private static bool _appliedThisRun;

    private static bool ApplyScheme(Guid s)
    {
        uint r = PowerSetActiveScheme(IntPtr.Zero, ref s);
        if (r == 0) _appliedThisRun = true;
        else Log.W($"boost policy: PowerSetActiveScheme failed ({r})");
        return r == 0;
    }

    public static bool ApplyForProfile(CoolControlConfig cfg, int profile)
    {
        (uint ac, uint dc) = DesiredBoostMode(cfg.CpuBoostEnabled, profile);
        if (ReadBoost(out uint curAc, out uint curDc) && curAc == ac && curDc == dc)
        {
            if (_appliedThisRun) return true;
            try { return ApplyScheme(ActiveScheme()); } catch { return false; }
        }
        bool ok = WriteBoost(ac, dc);
        Log.W($"boost policy: mode AC={ac} DC={dc} (saved={cfg.CpuBoostEnabled}, "
              + $"effective={EffectiveCpuBoost(cfg.CpuBoostEnabled, profile)}, profile={profile}) result=" + (ok ? "written" : "FAILED"));
        return ok;
    }
}
