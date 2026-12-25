// KeyboardLight — FA506IV single-zone TUF keyboard backlight over ATKACPI.
// Verified live on BIOS FA506IV.320 (2026-12-13): both DEVS calls return
// 1, and DSTS 0x00050021 reports the current level in its low byte.
// Wire formats match G-Helper's TUFKeyboardBrightness / TUFKeyboardRGB
// (power-state control deliberately not exposed). Every write's result code is surfaced, never assumed.
using System.Diagnostics;

namespace CoolControl.Core;

public static class KeyboardLight
{
    public static readonly int[] Modes = { 0, 1, 2, 10 };
    public static string ModeName(int m) => m switch
    {
        0 => "Static",
        1 => "Breathing",
        2 => "Colour Cycle",
        10 => "Strobe",
        _ => "Unknown",
    };
    public static string BrightnessName(int b) => b switch
    {
        0 => "Off",
        1 => "Low",
        2 => "Medium",
        3 => "High",
        _ => "Unknown",
    };
    public static bool IsValidMode(int m) => Array.IndexOf(Modes, m) >= 0;
    private static byte SpeedByte(int s) => s switch { 0 => 0xE1, 2 => 0xF5, _ => 0xEB };

    /// <summary>Current level 0-3 from the EC, or -1 when unreadable.</summary>
    public static int ReadBrightness(IAsusBackend atk)
    {
        int raw = atk.DevGetRaw(DeviceIds.KbdBrightness);
        if (raw < 0 || (raw & 0x10000) == 0) return -1;
        int level = raw & 0xFF;
        return level is >= 0 and <= 3 ? level : -1;
    }

    public static int SetBrightness(IAsusBackend atk, int level)
    {
        level = Math.Clamp(level, 0, 3);
        int r = atk.DevSet(DeviceIds.KbdBrightness, (uint)(0x80 | level));
        Report("kbd-brightness", r, $"level={level}");
        return r;
    }

    public static int SetRgb(IAsusBackend atk, int mode, string hex, int speed)
    {
        if (!IsValidMode(mode)) mode = 0;
        var (rr, gg, bb) = ParseHex(hex);
        byte[] args = { 0xB4, (byte)mode, rr, gg, bb, SpeedByte(speed) };
        int r = atk.DevSetBytes(DeviceIds.KbdRgb, args);
        Report("kbd-rgb", r, $"mode={ModeName(mode)};color={hex};speed={speed}");
        return r;
    }

    /// <summary>Re-apply the saved keyboard state (startup, resume). No-op
    /// until the user has touched a keyboard control once.</summary>
    public static bool ApplyAll(IAsusBackend atk, CoolControlConfig cfg)
    {
        if (!cfg.KbdManaged) return true;
        bool ok = SetRgb(atk, cfg.KbdMode, cfg.KbdColor, cfg.KbdSpeed) == 1;
        ok &= SetBrightness(atk, cfg.KbdBrightness) == 1;
        return ok;
    }

    public static (byte r, byte g, byte b) ParseHex(string? hex)
    {
        try
        {
            string h = (hex ?? "").Trim().TrimStart('#');
            if (h.Length == 6)
            {
                return (Convert.ToByte(h.Substring(0, 2), 16),
                        Convert.ToByte(h.Substring(2, 2), 16),
                        Convert.ToByte(h.Substring(4, 2), 16));
            }
        }
        catch { }
        return (255, 255, 255);
    }

    private static void Report(string op, int result, string detail)
    {
        if (result == 1) return;
        StructuredLog.Op("FA506IV", op, "error", "DEVS_RESULT", 0, detail);
        Log.W($"{op} DEVS FAILED result={result} {detail}");
    }
}
