using System.Diagnostics;

namespace CoolControl.Core;

public static class AsusServices
{
    public static readonly string[] TargetServices =
    [
        "AsusAppService",
        "ASUSOptimization",
        "AsusPTPService",
        "ASUSSoftwareManager",
        "ASUSSwitch",
        "ASUSSystemAnalysis",
        "ASUSSystemDiagnosis",
        "ArmouryCrateControlInterface",
        "RefreshRateService"
    ];

    public static readonly string[] CompanionProcesses =
    [
        "AsusOptimizationStartupTask",
        "AsusSoftwareManagerAgent",
        "AsusSwitch",
        "AsusAppService",
        "ASUSOptimization",
        "AsusPTPService",
        "ASUSSoftwareManager",
        "AsusSystemAnalysis",
        "AsusSystemDiagnosis"
    ];

    public static bool AreAnyRunning()
    {
        try
        {
            foreach (var procName in CompanionProcesses)
            {
                if (Process.GetProcessesByName(procName).Length > 0)
                    return true;
            }
        }
        catch { }
        return false;
    }

    public static void StopAll()
    {
        Log.W("[AsusServices] Stopping ASUS background services...");
        foreach (var svc in TargetServices)
        {
            RunCmd("sc.exe", $"config \"{svc}\" start= demand");
            RunCmd("net.exe", $"stop \"{svc}\" /y");
        }

        // Terminate any lingering background companion processes
        foreach (var procName in CompanionProcesses)
        {
            try
            {
                foreach (var p in Process.GetProcessesByName(procName))
                {
                    try { p.Kill(true); } catch { }
                }
            }
            catch { }
        }
        Log.W("[AsusServices] ASUS services stopped.");
    }

    public static void StartAll()
    {
        Log.W("[AsusServices] Restoring and starting ASUS background services...");
        foreach (var svc in TargetServices)
        {
            RunCmd("sc.exe", $"config \"{svc}\" start= auto");
            RunCmd("net.exe", $"start \"{svc}\"");
        }
        Log.W("[AsusServices] ASUS services started.");
    }

    private static void RunCmd(string exe, string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = arguments,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            p?.WaitForExit(3000);
        }
        catch (Exception ex)
        {
            Log.W($"[AsusServices] {exe} error ({arguments}): {ex.Message}");
        }
    }
}
