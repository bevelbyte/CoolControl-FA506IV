// BatteryRemaining — compact label for the authoritative Windows
// remaining-time value: the BatteryLifeTime field of GetSystemPowerStatus,
// read directly from kernel32 (the same API SystemInformation wraps for the
// other battery values this app already uses; the WinForms wrapper does not
// expose this field). Pure formatting: seconds in, label out. This project
// has no validated remaining-time estimation algorithm, so an absent value
// is shown as unavailable, never guessed, and nothing percentage-based is
// computed here. On AC the label is empty — a stale unplugged reading must
// not survive a plug-in.
using System.Runtime.InteropServices;

namespace CoolControl.Core;

public static class BatteryRemaining
{
    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte Reserved1;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);

    /// <summary>The authoritative Windows remaining-time value: the
    /// BatteryLifeTime field of GetSystemPowerStatus, in seconds (-1 when
    /// Windows reports none or the call fails). Read-only.</summary>
    public static int LifeTimeSeconds()
    {
        try { return GetSystemPowerStatus(out SYSTEM_POWER_STATUS s) ? s.BatteryLifeTime : -1; }
        catch { return -1; }
    }

    public static string Label(int lifeSeconds, bool plugged)
    {
        if (plugged) return "--";                // AC: plugged in shows blank indicator --
        if (lifeSeconds <= 0) return "--";       // Windows reports no estimate
        if (lifeSeconds < 60) return "<1m remaining";
        int m = lifeSeconds / 60;
        if (m < 60) return $"{m}m remaining";
        return $"{m / 60}h {m % 60:00}m remaining";
    }
}
