// FA506IV-only backend interface. One interface only (YAGNI) — the IOCTL
// wire format is the single thing that must be byte-exact.
namespace CoolControl.Core;

public interface IAsusBackend
{
    bool Open();
    int DevGetRaw(uint id);
    int DevSet(uint id, uint value);
    int DevSetBytes(uint id, byte[] args);
    int FanRpm(uint id);
    FanReading FanReading(uint id);
    bool Connected { get; }
    void Close();
}
