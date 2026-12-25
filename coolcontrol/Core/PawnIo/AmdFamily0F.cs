// ============================================================================
// Anchor type required by the VERBATIM LHM 0.9.6 AmdFamily17.cs, which locates
// its embedded module resource via typeof(AmdFamily0F).Assembly. In LHM this
// type lives in AmdFamily0F.cs (the AMD Family 0Fh wrapper class). This probe
// only needs the Family17 module, so a minimal anchor with the same name and
// namespace is provided here; AmdFamily17.cs itself remains byte-identical.
// ============================================================================
namespace LibreHardwareMonitor.PawnIo;

internal class AmdFamily0F
{
}
