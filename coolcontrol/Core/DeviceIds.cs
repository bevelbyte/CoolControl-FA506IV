// FA506IV-only device IDs. Verified live on BIOS FA506IV.320 (2026-09-13).
// WORKS via \\.\ATKACPI IOCTL: PerfMode, BatteryLimit, fan RPM reads,
// keyboard brightness / RGB (DEVS result 1, verified 2026-12-13).
// UNSUPPORTED on this firmware: temps 0x00120094/97, PPT 0x001200A0-C2,
// fan curves 0x00110022-25/34, GPU mux/eco. Do not add generic IDs here.
namespace CoolControl.Core;

public static class DeviceIds
{
    public const uint PerfMode = 0x00120075;      // 0=Balanced 1=Turbo 2=Silent
    public const uint BatteryLimit = 0x00120057; // 50-100 in 10% steps
    public const uint CpuFan = 0x00110013;       // DSTS, value x100 = RPM
    public const uint GpuFan = 0x00110014;       // DSTS, value x100 = RPM
    public const uint KbdBrightness = 0x00050021; // DEVS 0x80|level (0-3); DSTS low byte = level
    public const uint KbdRgb = 0x00100056;        // DEVS bytes [0xB4, mode, R, G, B, speed]
}
