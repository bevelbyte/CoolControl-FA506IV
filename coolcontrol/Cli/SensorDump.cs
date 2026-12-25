using CoolControl.Core;
using LibreHardwareMonitor.Hardware;

namespace CoolControl.Cli;

public static class SensorDump
{
    /// <summary>Local elevation check for the diagnostic dump (the SMU
    /// power-control service that used to own this helper was removed as
    /// unsupported — see diag/SMU_POWER_DECISION.md).</summary>
    private static bool IsAdministrator()
    {
        try
        {
            using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
            return new System.Security.Principal.WindowsPrincipal(id)
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    public static int Run(IAsusBackend atk)
    {
        Console.WriteLine("ADMIN=" + IsAdministrator());
        // Driverless LHM build: CPU group disabled (no kernel-driver path).
        // CPU temperature is not visible here by design — use the smn-fixture
        // (scripts/verify-coolcontrol/smn-fixture) for the PawnIO/SMN dump.
        var c = new Computer { IsCpuEnabled = false, IsGpuEnabled = true };
        try { c.Open(); }
        catch (Exception ex) { Console.WriteLine("OPEN_FAIL=" + ex.GetType().Name + ":" + ex.Message); return 1; }
        for (int pass = 0; pass < 2; pass++)
        {
            foreach (IHardware hw in c.Hardware)
            {
                hw.Update();
                Console.WriteLine($"HW type={hw.HardwareType} name={hw.Name}");
                foreach (ISensor s in hw.Sensors)
                {
                    string v = s.Value.HasValue ? s.Value.Value.ToString("F1") : "null";
                    Console.WriteLine($"  {s.SensorType} name={s.Name} value={v}");
                }
            }
            Thread.Sleep(900);
            (int cpuLoad, int cpuMhz) = CpuLoadService.Read();
            Console.WriteLine($"CPU_LOAD_OS={cpuLoad}% CPU_CLK_OS={cpuMhz} MHz (OS perf counters, driverless)");
        }
        try { c.Close(); } catch { }
        Console.WriteLine("SENSORDUMP_DONE");
        return 0;
    }
}
