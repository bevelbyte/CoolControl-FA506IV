// ConfigStore — atomic System.Text.Json config. Replaces hand-rolled key=value
// plus non-atomic File.WriteAllLines (which could tear config.txt when the CLI
// raced the GUI's 5-minute ensure timer).
using System.IO;
using System.Text.Json;

namespace CoolControl.Core;

public sealed class CoolControlConfig
{
    public int ProfileOnAC { get; set; } = 0;
    public int ProfileOnBattery { get; set; } = 2;
    public int BatteryLimit { get; set; } = 80;
    // CPU Boost user choice — the ONLY user-facing boost control and the
    // SAVED preference. The effective policy is PowerPlanService's
    // EffectiveCpuBoost: the Silent profile unconditionally overrides it OFF
    // (PERFBOOSTMODE 5) while active — without ever touching this key — and
    // leaving Silent restores it. ON applies 2 (Aggressive), OFF applies 5.
    // Default false deliberately preserves the historical effective behavior
    // for existing configs: the old policy path re-asserted the captured
    // originals (5/5 on this machine) after every profile change, so a config
    // written before this key existed deserializes to OFF = the same mode-5
    // state, with no migration code. PowerPlanService.ApplyForProfile is the
    // single boost writer; startup, resume, power-source, periodic and profile
    // paths all converge on it, so nothing can silently revert this choice
    // (gate G38). The removed Silent-boost checkbox key is deliberately not
    // re-added: old configs carrying it load cleanly (unknown JSON properties
    // are ignored) and it disappears on the next save.
    public bool CpuBoostEnabled { get; set; } = false;
    public bool StopAsusServices { get; set; } = true;

    public int CurrentProfile { get; set; } = 0;   // last OBSERVED profile, not requested
    public uint BoostACOrig { get; set; } = 0xFFFFFFFF;
    public uint BoostDCOrig { get; set; } = 0xFFFFFFFF;
    public int FanMaxCpu { get; set; } = 0;   // observed max, 0 = not yet measured
    public int FanMaxGpu { get; set; } = 0;

    // Keyboard backlight (single-zone TUF RGB). Nothing is written to the EC
    // until the user changes a keyboard control once (KbdManaged), so a fresh
    // install never overrides the firmware's own state. After that the saved
    // choice is re-applied at startup and after resume.
    public bool KbdManaged { get; set; } = false;
    public int KbdBrightness { get; set; } = 2;       // 0 Off, 1 Low, 2 Medium, 3 High
    public int KbdMode { get; set; } = 0;             // 0 Static, 1 Breathing, 2 Colour Cycle, 10 Strobe
    public string KbdColor { get; set; } = "#FFFFFF";
    public int KbdSpeed { get; set; } = 1;            // 0 Slow, 1 Normal, 2 Fast

    // SMN 0x59800 via PawnIO — the validated live CPU die-temperature source
    // on this machine (diag/SMU_TEMP_EVIDENCE.md, diag/PAWNIO_VALIDATION.md).
    // On by default: read-only restricted ioctl on the only supported machine,
    // and it replaces the long-standing fake "--". PawnIO itself is an
    // external prerequisite the user installs; when it is missing the card
    // says so and the rest of the app is unaffected. Kill-switch preserved.
    public bool SmnEnabled { get; set; } = true;

    // Opt-in CPU temp fallback. Off by default and the path is never guessed:
    // LibreHardwareMonitor always wins when it has a value, and a stale
    // HWiNFO export in %TEMP% must not be shown as a live temperature.
    public bool HwInfoFallbackEnabled { get; set; } = false;
    public string HwInfoCsvPath { get; set; } = "";
    public int HwInfoCsvMaxAgeSec { get; set; } = 30;
}

public static class ConfigStore
{
    public static string Dir = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CoolControl");
    public static string Path = System.IO.Path.Combine(Dir, "coolcontrol.json");
    /// <summary>The legacy pre-rename data folder ("CoolRun"). Read-only
    /// history: CoolControl imports what it needs from it and never rewrites or
    /// deletes anything under it.</summary>
    public static string LegacyDir = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CoolRun"); // legacy
    private static readonly object Gate = new();

    public static CoolControlConfig Load()
    {
        var cfg = new CoolControlConfig();
        try
        {
            if (!Directory.Exists(Dir)) Directory.CreateDirectory(Dir);
            if (!File.Exists(Path))
            {
                // CoolControl took over the legacy CoolRun identity, so the old
                // config is imported once rather than starting from defaults. It
                // carries
                // BoostACOrig/BoostDCOrig — the restore point for CPU boost —
                // and losing them would strand boost at whatever the Silent
                // policy last wrote.
                MigrateFromLegacyJson();
                MigrateFromLegacy(cfg); // legacy key=value config.txt
            }
            if (File.Exists(Path))
            {
                try
                {
                    var json = File.ReadAllText(Path);
                    var parsed = JsonSerializer.Deserialize<CoolControlConfig>(json);
                    if (parsed != null) cfg = Sanitize(parsed);
                    else cfg = LoadBackup(cfg);
                }
                catch
                {
                    // Corrupt primary (partial write, disk error): fall back to
                    // the last good save so BoostACOrig/BoostDCOrig survive —
                    // losing them would strand boost at the Silent policy's 0.
                    cfg = LoadBackup(cfg);
                }
            }
        }
        catch { }
        return cfg;
    }

    private static CoolControlConfig LoadBackup(CoolControlConfig fallback)
    {
        try
        {
            string bak = Path + ".bak";
            if (!File.Exists(bak)) return fallback;
            var parsed = JsonSerializer.Deserialize<CoolControlConfig>(File.ReadAllText(bak));
            if (parsed != null) return Sanitize(parsed);
        }
        catch { }
        return fallback;
    }

    public static void Save(CoolControlConfig cfg)
    {
        try
        {
            lock (Gate)
            {
                if (!Directory.Exists(Dir)) Directory.CreateDirectory(Dir);
                cfg = Sanitize(cfg);
                var json = JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true });
                string tmp = Path + ".tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, Path, overwrite: true);
                // Last good config: a later corrupt primary must not strand the
                // boost restore points (Load falls back to this on parse failure).
                try { File.Copy(Path, Path + ".bak", true); } catch { }
            }
        }
        catch { }
    }

    private static CoolControlConfig Sanitize(CoolControlConfig c)
    {
        if (!Profiles.IsValid(c.ProfileOnAC)) c.ProfileOnAC = 0;
        if (!Profiles.IsValid(c.ProfileOnBattery)) c.ProfileOnBattery = 2;
        if (!Profiles.IsValidChargeLimit(c.BatteryLimit)) c.BatteryLimit = 80;
        if (!Profiles.IsValid(c.CurrentProfile)) c.CurrentProfile = 0;
        c.FanMaxCpu = Math.Clamp(c.FanMaxCpu, 0, 10400);
        c.FanMaxGpu = Math.Clamp(c.FanMaxGpu, 0, 10400);
        if (c.FanMaxCpu > 0 && c.FanMaxCpu < 5800) c.FanMaxCpu = 5800;
        if (c.FanMaxGpu > 0 && c.FanMaxGpu < 5800) c.FanMaxGpu = 5800;
        c.HwInfoCsvMaxAgeSec = Math.Clamp(c.HwInfoCsvMaxAgeSec, 5, 3600);
        c.HwInfoCsvPath = SanitizeHwInfoPath(c.HwInfoCsvPath);
        return c;
    }

    // A relative path would be resolved against whatever the working directory
    // happens to be, so it is cleared instead of guessed. The fallback stays
    // off until the user writes both the flag and an explicit absolute path.
    private static string SanitizeHwInfoPath(string p)
    {
        if (string.IsNullOrWhiteSpace(p)) return "";
        string t = p.Trim();
        if (t.Length > 1024) return "";
        return System.IO.Path.IsPathRooted(t) ? t : "";
    }

    private static void MigrateFromLegacyJson()
    {
        try
        {
            string legacy = System.IO.Path.Combine(LegacyDir, "coolrun.json"); // legacy
            if (!File.Exists(legacy)) return;
            var parsed = JsonSerializer.Deserialize<CoolControlConfig>(File.ReadAllText(legacy));
            if (parsed == null) return;
            Save(Sanitize(parsed));
            Log.W("migrated legacy coolrun.json -> " + Path);
        }
        catch { }
    }

    private static void MigrateFromLegacy(CoolControlConfig cfg)
    {
        if (File.Exists(Path)) return;
        try
        {
            string oldCfg = System.IO.Path.Combine(LegacyDir, "config.txt"); // legacy
            if (!File.Exists(oldCfg)) return;
            foreach (string ln in File.ReadAllLines(oldCfg))
            {
                string[] p = ln.Split('=', 2);
                if (p.Length != 2) continue;
                string k = p[0].Trim(), v = p[1].Trim();
                try
                {
                    if (k == "ProfileOnAC" && int.TryParse(v, out int a) && Profiles.IsValid(a)) cfg.ProfileOnAC = a;
                    else if (k == "ProfileOnBattery" && int.TryParse(v, out int b) && Profiles.IsValid(b)) cfg.ProfileOnBattery = b;
                    else if (k == "BatteryLimit" && int.TryParse(v, out int l) && Profiles.IsValidChargeLimit(l)) cfg.BatteryLimit = l;
                    else if (k == "CurrentProfile" && int.TryParse(v, out int cp) && Profiles.IsValid(cp)) cfg.CurrentProfile = cp;
                    else if (k == "BoostACOrig" && uint.TryParse(v, out uint ba)) cfg.BoostACOrig = ba;
                    else if (k == "BoostDCOrig" && uint.TryParse(v, out uint bd)) cfg.BoostDCOrig = bd;
                }
                catch { }
            }
            Log.W("migrated legacy config.txt -> " + Path);
            Save(cfg);
        }
        catch { }
    }
}
