// Profiles for FA506IV. EC values: 0=Balanced 1=Turbo 2=Silent.
// Agent policy (new, performance-first since owner does not game):
// Balanced EC + efficient boost + RTX 2060 forced Asleep. (SMU sustained TBP
// was investigated and closed as unsupported: diag/SMU_POWER_DECISION.md.)
namespace CoolControl.Core;

public enum Profile
{
    Balanced = 0,
    Turbo = 1,
    Silent = 2,
}

public static class Profiles
{
    public static bool IsValid(int p) => p is 0 or 1 or 2;
    public static string Name(int p) => p switch
    {
        0 => "Balanced",
        1 => "Turbo",
        2 => "Silent",
        _ => "Unknown",
    };
    public static bool IsValidChargeLimit(int p) => p >= 50 && p <= 100 && p % 10 == 0;
}
