// ModelProfile — fail-fast guard. CoolControl runs on exactly one machine:
// ASUS TUF Gaming A15 FA506IV, Ryzen 7 4800H, NVIDIA RTX 2060, BIOS FA506IV.320.
// If CPU+GPU+BIOS do not match, refuse to run — never blind-write 0x00120075
// to an unknown board (meaning varies per model family).
using System.Management;

namespace CoolControl.Core;

public sealed record ModelCheckResult(bool Ok, string Detail);

public static class ModelProfile
{
    public const string ExpectedModelFragment = "FA506IV";
    public const string ExpectedCpuFragment = "4800H";
    public const string ExpectedGpuFragment = "RTX 2060";
    public const string ExpectedBiosFragment = "FA506IV.320";

    public static ModelCheckResult Verify(string? cpuName = null, string? gpuName = null, string? model = null, string? bios = null)
    {
        cpuName ??= ReadCpuName();
        gpuName ??= ReadGpuNames();
        model ??= ReadModel();
        bios ??= ReadBiosVersion();

        if (!cpuName.Contains(ExpectedCpuFragment, StringComparison.OrdinalIgnoreCase))
            return new ModelCheckResult(false, $"CPU mismatch: expected fragment '{ExpectedCpuFragment}', refuse to run (saw '{cpuName}')");
        if (!gpuName.Contains(ExpectedGpuFragment, StringComparison.OrdinalIgnoreCase))
            return new ModelCheckResult(false, $"GPU mismatch: expected fragment '{ExpectedGpuFragment}', refuse to run (saw '{gpuName}')");
        bool modelOk = model.Contains(ExpectedModelFragment, StringComparison.OrdinalIgnoreCase)
            || bios.Contains(ExpectedModelFragment, StringComparison.OrdinalIgnoreCase);
        if (!modelOk)
            return new ModelCheckResult(false, $"Model mismatch: expected fragment '{ExpectedModelFragment}', refuse to run (model='{model}' bios='{bios}')");
        if (!bios.Contains(ExpectedBiosFragment, StringComparison.OrdinalIgnoreCase))
            return new ModelCheckResult(false, $"BIOS mismatch: expected '{ExpectedBiosFragment}', refuse to run (saw '{bios}')");
        return new ModelCheckResult(true, $"FA506IV verified (cpu='{cpuName}' gpu='{gpuName}' bios='{bios}')");
    }

    private static string ReadCpuName()
    {
        try
        {
            using var q = new ManagementObjectSearcher("SELECT Name FROM Win32_Processor");
            foreach (ManagementObject o in q.Get()) return Convert.ToString(o["Name"]) ?? "";
        }
        catch { }
        return "";
    }

    private static string ReadGpuNames()
    {
        try
        {
            using var q = new ManagementObjectSearcher("SELECT Name FROM Win32_VideoController");
            var names = new List<string>();
            foreach (ManagementObject o in q.Get()) names.Add(Convert.ToString(o["Name"]) ?? "");
            return string.Join(" + ", names);
        }
        catch { }
        return "";
    }

    private static string ReadModel()
    {
        try
        {
            using var q = new ManagementObjectSearcher("SELECT Model, Manufacturer FROM Win32_ComputerSystem");
            foreach (ManagementObject o in q.Get()) return Convert.ToString(o["Model"]) ?? "";
        }
        catch { }
        return "";
    }

    private static string ReadBiosVersion()
    {
        try
        {
            using var q = new ManagementObjectSearcher("SELECT SMBIOSBIOSVersion FROM Win32_BIOS");
            foreach (ManagementObject o in q.Get()) return Convert.ToString(o["SMBIOSBIOSVersion"]) ?? "";
        }
        catch { }
        return "";
    }
}
