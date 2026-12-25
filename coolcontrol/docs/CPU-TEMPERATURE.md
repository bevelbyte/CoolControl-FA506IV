# CPU temperature on the FA506IV — SMN 0x59800 via PawnIO

How CoolControl obtains the Ryzen 7 4800H die temperature, why the other
paths were rejected, what PawnIO is, and what happens when it is missing.

## TL;DR

- The CPU die temperature comes from AMD SMN register `0x59800`
  (THM_TCON_CUR_TMP), read through the user-installed
  [PawnIO](https://pawnio.eu) driver's restricted signed-module mechanism.
- PawnIO is an **external prerequisite**: CoolControl never bundles,
  installs or updates it. Install it once (any recent version ≥ 2.0;
  validated with 2.1.0) from the official site; CoolControl picks it up
  automatically on its next start.
- Without PawnIO the CPU card degrades honestly: LHM Tctl, then the opt-in
  HWiNFO CSV, then an explicit unavailable state. Nothing else in the app
  is affected.

## Why not the obvious paths

| Path | Status on FA506IV.320 | Why |
|---|---|---|
| ASUS ACPI `0x00120094` | rejected by firmware | The dispatch arms `0x00120090–96` are rejected on this BIOS; no other ACPI CPU-temperature endpoint exists (staged DSTS investigation). `0x00110011` (TMPR) is a feature flag, not telemetry. |
| LHM 0.9.4 WinRing0 Tctl | unreliable | WinRing0 is an unsigned driver dynamically installed by LHM; on this Windows build it was blocked at the time of investigation. Even when it happens to work, it must not be the production dependency (unsigned kernel code, dynamic install). |
| inpoutx64 + MMCONFIG | diagnostics only | Proven live (Run-4), but inpoutx64 exposes unrestricted physical-memory mapping (`MapPhysToLin`) from user mode — categorically too much attack surface for an app that runs all day. |
| HWiNFO CSV | opt-in fallback | Display-only, requires an explicit absolute path and fresh timestamps (gate G27). |

Evidence for all of the above: `diag/SMU_TEMP_EVIDENCE.md` (SMN liveness,
Run-4 idle/load/cooldown) and `diag/PAWNIO_VALIDATION.md` (the PawnIO path
proven end-to-end on this exact machine, agreeing with Run-4 within
0.375 °C).

## The production path

```
Ryzen 7 4800H die temp
        ↓  SMN 0x59800 (THM_TCON_CUR_TMP)
PawnIO driver (user-installed, signed, elevation-gated)
        ↓  AMDFamily17 signed module — ioctl_read_smn ONLY
coolcontrol/Core/PawnIo/  (LHM 0.9.6 code, verbatim, MPL-2.0)
        ↓  decode: (raw>>21)*0.125; bit19 set → −49
SmnTempSource  →  TelemetrySource  →  CPU card
```

Security properties (enforced by gate **G34**, not just comments):

- The only SMN address used is a private constant (`0x00059800`); the app
  exposes no arbitrary-register surface.
- The module is the official PawnIO.Modules 0.1.6 `AMDFamily17.bin`,
  hash-pinned in the G34 gate; a substituted binary fails the build.
- Read-only: no SMU mailbox commands, no EC/DSTS writes, no PCI config
  writes, no physical-memory mapping, no unsigned drivers.
- The PawnIO device refuses non-elevated handles by ACL — CoolControl
  already runs `requireAdministrator`, so no extra privilege component
  exists.

## Source priority

1. **SMN/PawnIO** (config `SmnEnabled`, default on) — provenance shown as
   `SMN 0x59800`.
2. **LHM Tctl** (existing behaviour; WinRing0-based, kept as fallback).
3. **Opt-in HWiNFO CSV** (config-gated, freshness-gated).
4. Otherwise: a bounded 60 s stale hold of the last good value (labelled
   `Stale` with provenance), then an explicit unavailable/warming-up state.

Failures are never converted into a temperature: `0 °C` can never be
displayed as a value, and every rejection carries a machine-readable
reason (`PawnIO not installed — run the official PawnIO setup (pawnio.eu)`,
`PawnIO device access denied (run as admin)`, `SMN read returned zero…`,
`implausible SMN temperature …`, etc.).

## Troubleshooting

| CPU card says | Meaning | Fix |
|---|---|---|
| `CPU temperature unavailable — PawnIO not installed — run the official PawnIO setup (pawnio.eu)` | driver absent | Install PawnIO from pawnio.eu (official installer), restart CoolControl. |
| `PawnIO device access denied (run as admin)` | non-elevated process | Start CoolControl normally (its manifest requests admin); don't strip elevation. |
| `PawnIO module load failed (PawnIO …)` | version/policy mismatch | Update PawnIO to a current official release. |
| `SMN read failed (…)` repeatedly | device/service wedged | Reboot, or restart the PawnIO service; CoolControl reopens automatically on the next poll. |
| `SMN temperature below plausibility floor` / `implausible` | bus artifact | Logged and rejected; if persistent on a good install, capture `--probe-watch` output and file it with the evidence. |

Diagnostics: `CoolControl.exe --probe` prints one sample
(`CPU_TEMP / CPU_SOURCE / CPU_SOURCE_LABEL / CPU_STATUS`);
`CoolControl.exe --probe-watch 1` prints a line per second for live
idle/load/cooldown checks. Kill-switch: set `"SmnEnabled": false` in
`%APPDATA%\CoolControl\coolcontrol.json` to fall back to the pre-SMN
behaviour without uninstalling PawnIO.

## License note

`coolcontrol/Core/PawnIo/{PawnIo.cs,AmdFamily17.cs}` and the embedded
`AMDFamily17.bin` module come from LibreHardwareMonitor 0.9.6
(MPL-2.0) and keep their provenance headers; the port's two documented
adaptations are listed in `PawnIo.cs`. The module binary is the official
PawnIO.Modules 0.1.6 artifact, embedded under LHM's own resource name.

## Driverless LHM build (WinRing0 hardening, 2026-09-18)

The vendored `LibreHardwareMonitorLib.dll` is a CoolControl-specific
**driverless rebuild** of upstream 0.9.4 (`libs/lhm/src-patched/`, stock
sources preserved in `stock-diffs/`, stock binary kept as
`LibreHardwareMonitorLib.dll.vendor094.stock`): the WinRing0 open/extract/
install machinery and the inpoutx64 physical-memory mapping path are removed
from the binary entirely. Consequences:

- LHM is used **only** for GPU telemetry (NVAPI/NVML — no kernel driver) and
  as CPU-temperature fallback depth on other boards.
- The LHM CPU group is disabled (`IsCpuEnabled = false`): the stock CPU
  group required the kernel driver, and enabling it in a driverless build
  could only produce empty sensors.
- CPU load/clock on the card come from `CpuLoadService` — the OS
  "Processor Information" performance counters (the same class of data Task
  Manager shows). No driver, no elevation. If the counters are unavailable
  the card shows `--`.
- CPU temperature is unaffected: it comes from the PawnIO/SMN path described
  above, which never depended on LHM.

This is pinned by gate G35
(`node scripts/verify-coolcontrol/check.mjs G35`); full rationale and the
audit findings live in `CPU-TEMPERATURE-ARCHITECTURE.md`.
