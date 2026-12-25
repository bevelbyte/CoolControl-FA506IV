// Autostart via schtasks ONLOGON /RL HIGHEST — elevated at logon, no UAC prompt.
// Configured via XML definition to ensure DisallowStartIfOnBatteries = false and
// StopIfGoingOnBatteries = false, preventing Windows Task Scheduler from delaying
// launch when booting or logging in on battery power.
// The task name follows the app identity (CoolControl). The legacy pre-rename
// task name ("CoolRun", legacy) is retired explicitly, so a stale logon entry
// cannot relaunch the old binary path.
using System.Diagnostics;
using System.IO;
using System.Security;
using System.Text;

namespace CoolControl.Core;

public static class Autostart
{
    private const string TaskName = "CoolControl";
    private const string LegacyTaskName = "CoolRun"; // legacy pre-rename task

    public static bool TaskExists() => Run($"/Query /TN {TaskName}");

    public static bool Set(bool enable, string exePath)
    {
        if (!enable)
        {
            return Run($"/Delete /TN {TaskName} /F");
        }

        string tempXml = Path.Combine(Path.GetTempPath(), $"CoolControl_Task_{Guid.NewGuid():N}.xml");
        try
        {
            string cleanPath = exePath.Trim('"');
            string xml = BuildTaskXml(cleanPath);
            File.WriteAllText(tempXml, xml, Encoding.Unicode);
            bool success = Run($"/Create /TN {TaskName} /XML \"{tempXml}\" /F");
            if (success) return true;

            Log.W("autostart: XML task registration failed, falling back to basic /Create");
        }
        catch (Exception ex)
        {
            Log.W("autostart: exception during XML task creation: " + ex.Message);
        }
        finally
        {
            try
            {
                if (File.Exists(tempXml)) File.Delete(tempXml);
            }
            catch { }
        }

        // Fallback to basic /Create if XML registration failed
        return Run($"/Create /TN {TaskName} /TR \"\\\"{exePath}\\\"\" /SC ONLOGON /RL HIGHEST /F");
    }

    private static string BuildTaskXml(string exePath)
    {
        string escapedPath = SecurityElement.Escape(exePath) ?? exePath;
        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Author>CoolControl</Author>
                <URI>\{TaskName}</URI>
              </RegistrationInfo>
              <Triggers>
                <LogonTrigger>
                  <Enabled>true</Enabled>
                </LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <RunLevel>HighestAvailable</RunLevel>
                  <LogonType>InteractiveToken</LogonType>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>false</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <IdleSettings>
                  <StopOnIdleEnd>false</StopOnIdleEnd>
                  <RestartOnIdle>false</RestartOnIdle>
                </IdleSettings>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>false</Hidden>
                <RunOnlyIfIdle>false</RunOnlyIfIdle>
                <WakeToRun>false</WakeToRun>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>7</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>"{escapedPath}"</Command>
                </Exec>
              </Actions>
            </Task>
            """;
    }

    /// <summary>
    /// Task Scheduler kills a task's process when it exceeds
    /// ExecutionTimeLimit. Older builds registered PT72H (and the basic
    /// /Create fallback also defaults to 72h), so CoolControl was silently
    /// terminated after 3 days of uptime. At startup, if the registered task
    /// still carries a limit, re-register it with PT0S (no limit). The new
    /// limit applies from the next launch through the task.
    /// </summary>
    public static void EnsureNoTimeLimit(string exePath)
    {
        try
        {
            var psi = new ProcessStartInfo("schtasks.exe", $"/Query /TN {TaskName} /XML")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using var p = Process.Start(psi);
            if (p == null) return;
            string xml = p.StandardOutput.ReadToEnd();
            p.WaitForExit(5000);
            if (p.ExitCode != 0) return;                       // autostart off: nothing to fix
            if (xml.Contains("<ExecutionTimeLimit>PT0S</ExecutionTimeLimit>")) return;
            bool ok = Set(true, exePath);
            Log.W("autostart: removed task time limit (was killing the app after 72h) result=" + (ok ? "ok" : "FAILED"));
        }
        catch { }
    }

    /// <summary>
    /// One-shot cleanup of the pre-rename logon task. Best effort: a machine
    /// that never had it logs nothing and changes nothing.
    /// </summary>
    public static void RetireLegacyTask()
    {
        try
        {
            if (!Run($"/Query /TN {LegacyTaskName}")) return;
            Run($"/Delete /TN {LegacyTaskName} /F");
            Log.W("autostart: retired legacy logon task " + LegacyTaskName);
        }
        catch { }
    }

    private static bool Run(string args)
    {
        try
        {
            var psi = new ProcessStartInfo("schtasks.exe", args)
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using var p = Process.Start(psi);
            if (p == null) return false;
            p.WaitForExit(args.StartsWith("/Create") || args.StartsWith("/Delete") ? 10000 : 5000);
            return p.ExitCode == 0;
        }
        catch { return false; }
    }
}
