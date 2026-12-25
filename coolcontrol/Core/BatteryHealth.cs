// BatteryHealth — honest pack info, calculated ONCE per session at startup
// (restart-only policy; the dashboard timer must not re-poll this).
// Measured on FA506IV.320: Win32_Battery.DesignCapacity is empty and
// root\wmi BatteryStaticData fails via the CIM cmdlets, but the
// System.Management searcher DOES answer BatteryStaticData.DesignedCapacity
// (90000 mWh) while BatteryFullChargedCapacity answers (88257 mWh) — so the
// wear percent 98% (88.3 / 90.0 Wh) is genuinely calculated, not invented.
// Charge level stays in the BATTERY card.
using System.Management;

namespace CoolControl.Core;

public static class BatteryHealth
{
    public static string Read()
    {
        // Tier 1: full wear percent when both capacities exist.
        string tier1 = ReadWearPercent();
        if (tier1.Length > 0) return tier1;
        // Tier 2: honest full-charge Wh when design capacity is absent.
        string tier2 = ReadFullChargeWh();
        if (tier2.Length > 0) return tier2;
        return "Unavailable";
    }

    private static string ReadWearPercent()
    {
        try
        {
            uint fullWmi = ReadWmiFull();

            // Attempt 1: Win32 DesignCapacity and WMI full-charge
            uint designWin32 = 0;
            using var searchDesign = new ManagementObjectSearcher("SELECT DesignCapacity FROM Win32_Battery");
            foreach (ManagementObject o in searchDesign.Get())
            {
                object? designObj = o["DesignCapacity"];
                if (designObj != null)
                {
                    designWin32 = Convert.ToUInt32(designObj);
                    break;
                }
            }

            if (designWin32 > 0 && fullWmi > 0)
            {
                double pct = (double)fullWmi / designWin32 * 100.0;
                return $"{pct:F0}%  ({fullWmi / 1000.0:F1} / {designWin32 / 1000.0:F1} Wh)";
            }

            // Attempt 2: WMI design capacity and WMI full-charge
            uint des = ReadWmiDesigned();
            if (des > 0 && fullWmi > 0)
            {
                double pct = (double)fullWmi / des * 100.0;
                return $"{pct:F0}%  ({fullWmi / 1000.0:F1} / {des / 1000.0:F1} Wh)";
            }
        }
        catch (Exception ex) { Log.W("battery health: " + ex.Message); }
        return "";
    }

    private static string ReadFullChargeWh()
    {
        try
        {
            uint fullWmi = ReadWmiFull();
            if (fullWmi > 0) return $"Full {fullWmi / 1000.0:F1} Wh (design unknown)";
        }
        catch (Exception ex) { Log.W("battery health Wh: " + ex.Message); }
        return "";
    }

    private static uint ReadWmiDesigned()
    {
        try
        {
            using var s = new ManagementObjectSearcher(@"root\wmi", "SELECT DesignedCapacity FROM BatteryStaticData");
            foreach (ManagementObject o in s.Get()) return Convert.ToUInt32(o["DesignedCapacity"]);
        }
        catch { }
        return 0;
    }

    private static uint ReadWmiFull()
    {
        try
        {
            using var s = new ManagementObjectSearcher(@"root\wmi", "SELECT FullChargedCapacity FROM BatteryFullChargedCapacity");
            foreach (ManagementObject o in s.Get()) return Convert.ToUInt32(o["FullChargedCapacity"]);
        }
        catch { }
        return 0;
    }
}