// FanMax — observed-maximum tracker, G-Helper style. There is no
// firmware-reported fan max on FA506IV, so the max is learned: any valid
// observation above the stored max (and within the 10400 sanity ceiling)
// promotes it. Seeded at 5800 (G-Helper's default for this family,
// matching owner reports of 5200-5700 at full load), then self-corrects
// from your board.
namespace CoolControl.Core;

public static class FanMax
{
    public const int SanityCeiling = 10400;
    public const int SeedMax = 5800;

    /// <summary>Returns true when the stored max changed (caller saves).</summary>
    public static bool Observe(CoolControlConfig cfg, int cpuRpm, int gpuRpm)
    {
        bool changed = false;
        if (cpuRpm > cfg.FanMaxCpu && cpuRpm <= SanityCeiling)
        {
            cfg.FanMaxCpu = cpuRpm;
            changed = true;
        }
        if (gpuRpm > cfg.FanMaxGpu && gpuRpm <= SanityCeiling)
        {
            cfg.FanMaxGpu = gpuRpm;
            changed = true;
        }
        if (cfg.FanMaxCpu <= 0) { cfg.FanMaxCpu = SeedMax; changed = true; }
        if (cfg.FanMaxGpu <= 0) { cfg.FanMaxGpu = SeedMax; changed = true; }
        if (cfg.FanMaxCpu < SeedMax) { cfg.FanMaxCpu = SeedMax; changed = true; }
        if (cfg.FanMaxGpu < SeedMax) { cfg.FanMaxGpu = SeedMax; changed = true; }
        return changed;
    }

    public static int Percent(int rpm, int max)
    {
        if (rpm <= 0 || max <= 0) return -1;
        return Math.Clamp((int)Math.Round(rpm * 100.0 / max), 0, 100);
    }
}
