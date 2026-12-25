# CPU Temperature Architecture — Decision Record & Future-Agent Guide

**STATUS: ACCEPTED / PRODUCTION**

**HARDWARE VALIDATED:**

- ASUS TUF Gaming A15 FA506IV
- AMD Ryzen 7 4800H (Renoir, Family 23 / 0x17, Model 96 / 0x60)
- BIOS FA506IV.320
- Windows 11 (build 26200.x), x64, CoolControl runs elevated (requireAdministrator manifest)

**CURRENT APPROVED PATH:**

```
Ryzen 7 4800H (Renoir)
    ↓
AMD SMN 0x00059800   (THM_TCON_CUR_TMP — read-only telemetry)
    ↓
PawnIO driver (external prerequisite, signed) → restricted module AMDFamily17
    → Execute("ioctl_read_smn", [0x59800])
    ↓
SmnTempSource  (coolcontrol/Core/SmnTempSource.cs — decode + validity gates)
    ↓
TelemetrySource  (SMN-first priority chain, bounded stale hold)
    ↓
TelemetrySnapshot.CpuTempC / CpuTempSource = Smu
    ↓
CPU card (DashboardViewModel): "63°C" + provenance "SMN 0x59800"
```

---

## Instructions for Future AI Agents

**Before changing ANY CPU-temperature code, read this document first, then the
three evidence reports listed in the Evidence Chain section.** Then:

1. Read `diag/SMU_TEMP_EVIDENCE.md`, `diag/PAWNIO_VALIDATION.md` and
   `diag/SMN_INTEGRATION_REPORT.md`.
2. Inspect the current integration: `coolcontrol/Core/SmnTempSource.cs`,
   `coolcontrol/Core/PawnIo/`, `coolcontrol/Core/TelemetrySource.cs`.
3. Do NOT repeat the rejected ASUS ACPI/DSTS research. It is finished.
4. Do NOT reintroduce WinRing0, inpoutx64, or any physical-memory mapping.
5. Do NOT perform broad SMN-register discovery sweeps.
6. Do NOT change the SMN register address without NEW hardware evidence
   (e.g., a different CPU or a BIOS change that invalidates 0x59800).
7. Preserve the read-only PawnIO security boundary. No writes through SMU
   mailboxes, PCI config, EC or DSTS from the telemetry path.
8. If proposing a better mechanism, compare it against the current validated
   mechanism with measurable evidence (idle/load/cooldown behavior, delta vs.
   the existing numbers, provenance in the UI) — not with plausibility claims.
9. Do not replace a validated mechanism merely because another generic
   approach exists on other hardware.
10. Document any new experiment and its result in `diag/`, and update this
    record if the architecture changes.

**An AI agent must not assume that a generic ASUS or AMD temperature method
applies to this exact FA506IV.320 firmware.** Methods that work on other ASUS
laptops (DSTS 0x00120094, EC thermal zones) or other AMD systems (kernel
MSR/SMN drivers) were specifically tested or analyzed here and are NOT valid
here. Treat every "standard" approach as unproven on this machine until it is
measured on it.

The gates that keep this architecture honest live in
`scripts/verify-coolcontrol/check.mjs` (see GATES_COOLCONTROL.md): G34 pins
the SMN/PawnIO surface and the module hash; G35 pins the driverless LHM build
(no kernel-driver machinery in the vendored DLL, CPU group disabled).

---

## Decision History

| # | Approach | Status | Why investigated | Result on FA506IV.320 | Why it is / isn't production-approved | Evidence |
|---|----------|--------|------------------|-----------------------|----------------------------------------|----------|
| 1 | ASUS ACPI/DSTS `0x00120094` | **REJECTED** | G-Helper's known CPU-temp endpoint for modern ASUS boards | Firmware explicitly rejects `0x00120090–0x00120096`; `0x00120094` returns the unsupported result; DSDT confirms the AML reject path | No AML handler on this BIOS → cannot work, ever | `diag/SMU_TEMP_EVIDENCE.md` |
| 2 | Surrounding ASUS DSTS temperature IDs | **REJECTED** | Staged sweep for any other DSTS CPU-die/package endpoint | No other DSTS endpoint provides CPU-die/package temperature; only thermal-looking hit `0x00110011` (TMPR) is a feature-present flag, not telemetry | Exhausted; nothing to consume | `diag/SMU_TEMP_EVIDENCE.md` |
| 3 | ASUS EC thermal zone | **REJECTED (for this purpose)** | DSDT exposes EC thermal zones that return temperatures | Returns chassis/EC thermal-zone telemetry, not CPU-die Tctl/Tdie | Wrong quantity; must not substitute merely because it returns a number | `diag/SMU_TEMP_EVIDENCE.md` |
| 4 | LHM 0.9.4 / WinRing0 | **REJECTED as mechanism; hardened out** | CoolControl originally vendored LHM 0.9.4; its Renoir CPU path is SMN 0x59800 via WinRing0 | WinRing0 was blocked/dead on this Windows build (Tctl = 0.0). Under elevation LHM's `Computer.Open()` dynamically extracts embedded `WinRing0x64.gz` and installs it as a kernel service; `Amd17Cpu`→`RyzenSMU` also drags in inpout `MapPhysToLin` + real SMU mailbox writes | Unsigned driver dynamically installed at runtime = unacceptable security posture; also the original availability problem | `diag/SMU_TEMP_EVIDENCE.md`; hardening: `libs/lhm/src-patched/` + G35 |
| 5 | inpoutx64 / MMCONFIG(ECAM) @ 0xF0000000 | **DIAGNOSTIC-ONLY — forbidden in production** | Direct SMN probe to prove 0x59800 liveness without LHM | **Worked**: Run-4 idle median ≈63.13 °C, load median ≈73.38 °C, +10.25 °C, peak ≈74.75 °C, fans 2600–2700→3400, 0 stale samples, 0.125 °C quantum | Works only via broad physical-memory mapping — an unrestricted primitive; never a production dependency | `diag/SMU_TEMP_EVIDENCE.md` |
| 6 | CF8/CFC PCI config access | **UNAVAILABLE** | Alternative driverless access route to MMCONFIG | Failed on this machine/Windows build (access denied/filtered) | Dead route; do not add as fallback | `diag/SMU_TEMP_EVIDENCE.md` |
| 7 | AMD SMN `0x59800` (THM_TCON_CUR_TMP) | **VALIDATED — live CPU die temp** | k10temp/Renoir mechanism identified from LHM sources | Live thermal telemetry: idle/load/cooldown proven twice through two independent access paths; +10.25 °C (inpout Run-4) and +10.625 °C (PawnIO) load deltas agree | The validated CPU-die temperature source on this exact SoC | Both evidence reports |
| 8 | PawnIO (restricted `ioctl_read_smn`) | **VALIDATED — production approved** | Secure replacement for WinRing0/inpout: signed driver, capability-restricted Pawn modules | Official 2.1.0 installed (Authenticode + hash-pinned vs GitHub); same register, same decode, same thermal behavior; 352 reads, 0 latch mismatches, 0 invalid; negative control (undeclared function → HRESULT 0x80070002) rejected | Signed external driver, device opens only elevated, restricted module = no arbitrary memory/SMN surface; production dependency | `diag/PAWNIO_VALIDATION.md` |
| 9 | SMU mailbox (RyzenSMU-style `0xC4/0xC8` commands) | **FORBIDDEN** | Encountered inside LHM 0.9.4's Renoir path | Would issue real mailbox command writes (`0x06`/`0x66`/`0x65` class) per poll | Write path to SMU is unnecessary for read-only telemetry and dangerous; excluded by design and by gate G34 | `diag/SMU_TEMP_EVIDENCE.md`; `libs/lhm/src-patched/stock-diffs/` |
| 10 | HWiNFO CSV | **OPTIONAL FALLBACK (display-only, opt-in)** | User-configurable fallback when nothing else works | Not running during validation windows, so no live cross-correlation was captured — stated honestly rather than invented | No driver of its own in CoolControl; only consumes an existing user-configured CSV; last resort in the chain | `diag/SMN_INTEGRATION_REPORT.md` |

## Evidence Chain (what proves the current path)

1. **ACPI closed** — the ASUS firmware CPU-temp path does not exist on
   FA506IV.320 (`diag/SMU_TEMP_EVIDENCE.md`).
2. **Mechanism identified** — LHM source inspection: Renoir exposes CPU die
   temp at SMN `0x59800`, decoded k10temp-style.
3. **Liveness proven** — direct MMCONFIG probe: plausible idle temps with the
   documented −49 °C bit-19 correction, 0.125 °C quantization.
4. **Thermally live** — idle → all-core load → cooldown proves the value
   tracks real CPU heat (Run-4 numbers in the table above).
5. **Independent reproduction** — the same register through PawnIO's
   restricted module reproduces the same behavior (+10.625 °C delta) via a
   completely different access mechanism (`diag/PAWNIO_VALIDATION.md`).
6. **In-app** — CoolControl's own telemetry reads it: elevated `--probe`
   reports `CPU_SOURCE=Smu`, `CPU_STATUS=Valid`; the full idle/load/cooldown
   acceptance ran through CoolControl's polling loop (117/117 polls
   `source=Smu, Valid`; median 71→82 °C, peak 86 °C, cooldown back to
   68–69 °C) (`diag/SMN_INTEGRATION_REPORT.md`).
7. **GUI** — the real window displays the value with provenance
   ("63°C" + "SMN 0x59800"), captured in `evidence/` with a UIA dump.

## Exact Decode (do not change without new hardware evidence)

```
t_x125       = (raw >> 21) * 0.125          // fixed-point 0.125 °C LSB
temperatureC = t_x125 - 49.0   if (raw & (1 << 19)) != 0   // RANGE_SEL
             = t_x125          otherwise
```

Validity gates implemented in `SmnTempSource` (never silently emit 0 °C):

- `raw == 0` or `raw == 0xFFFFFFFF` → reject
- decoded range must be within −40 … +115 °C, and ≥ 15 °C floor
- post-open latch consistency check (two reads must agree)
- device-open / module-load / read failures → honest `Reject(reason)`
- address `0x00059800` is a private constant; only `ioctl_read_smn` is called

## Security Boundary

**Production approved:** the user-installed, Authenticode-signed PawnIO
driver as an external prerequisite; the restricted, hash-pinned
`AMDFamily17` Pawn module; `ioctl_read_smn` only; fixed address `0x59800`;
read-only access. PawnIO's device opens only elevated; its module system
exposes no arbitrary physical-memory primitive.

**Production forbidden, and why:** inpoutx64 / any `MapPhysToLin` /
arbitrary physical-memory mapping (unrestricted read/write of all RAM);
WinRing0 as a CPU-temperature mechanism (unsigned driver dynamically
installed at runtime — the LHM 0.9.4 behavior audited and hardened out, see
Hardening Record); CF8/CFC (dead on this machine); arbitrary PCI config
writes; EC/DSTS writes (control-plane side effects); SMU mailbox writes
(SMU command interface — write path); arbitrary/public SMN-register APIs
(only the one fixed, validated address); custom/unsigned kernel drivers
(unsupported provenance).

These are enforced by gates: G34 scans the PawnIO/SMN surface and pins the
module hash; G35 pins the driverless LHM DLL (no driver machinery in the
binary) and the disabled LHM CPU group.

## Source Priority (actual implementation, `TelemetrySource.Poll`)

1. **SMN/PawnIO** (`CpuSource.Smu`) when `SmnEnabled` (default on) and the
   reading passes all gates — the intended source on this machine.
2. **LHM Tctl** (`CpuSource.Lhm`) — kept as fallback depth for other boards;
   the vendored LHM is the hardened driverless build, so on THIS machine it
   has no CPU group and yields nothing (which is fine and honest).
3. **Bounded stale hold** — the last good value for ≤ 60 s, status `Stale`,
   provenance preserved (an SMN-originated stale value stays labeled SMN).
4. **HWiNFO CSV** (`CpuSource.HwInfoCsv`) only if explicitly configured.
5. **Honest unavailable** — `WarmingUp`/`Unavailable` states; reasons are
   precise (e.g., "PawnIO device access denied (run as admin)").

Non-negotiables, as implemented: LHM's 0.0 °C is never treated as valid;
invalid SMN values are rejected, never coerced to 0 °C; failures carry
reasons into logs and UI state; nothing is fabricated.

CPU **load/clock** come from `CpuLoadService` (OS "Processor Information"
performance counters — the Task-Manager class of data; no driver, no
elevation). GPU telemetry stays on LHM (NVAPI/NVML, no kernel driver).

## WinRing0 Audit & Hardening Record (2026-09-18)

**Finding (audit of stock LHM 0.9.4):** `Computer.Open()` calls
`Ring0.Open()` unconditionally. When no WinRing0 service exists (verified:
none persisted), `Ring0.Open()` extracts the embedded `WinRing0x64.gz`
payload to disk and installs it as a kernel service for the whole session;
`Amd17Cpu` additionally constructs `RyzenSMU`, which opens inpoutx64
(`MapPhysToLin`) and issues SMU mailbox command writes. In CoolControl this
window existed on every elevated run, regardless of SMN state — even with
SMN enabled (because GPU polling still opened the Computer).

**Hardening (minimum surgical, no LHM rewrite):**

- `libs/lhm/src-patched/` — full 0.9.4 Lib sources with exactly two
  functional changes: `Ring0.Open()` no-op (all Ring0 helpers fail
  gracefully), `InpOut.Open()` always false (PM-table path inert). The
  driver machinery (`KernelDriver.cs`, OLS IOCTL constants, inpout interop,
  service-control imports) is REMOVED from the build; stock files preserved
  verbatim in `stock-diffs/`.
- Vendored `libs/lhm/lib/net8.0/LibreHardwareMonitorLib.dll` replaced by
  this build (pinned by G35 hash `670806f0…b585`; stock binary preserved as
  `LibreHardwareMonitorLib.dll.vendor094.stock`).
- `TelemetrySource`/`SensorDump`: `IsCpuEnabled = false`; CPU load/clock from
  `CpuLoadService`.
- Validated PawnIO/SMN path untouched.

**Proven by:** G35 (DLL token scan + hash pin + disabled CPU group),
full gate regression, elevated/non-elevated `--probe`, GUI smoke, and the
idle→load→cooldown run through CoolControl's own telemetry.

**Intentionally unchanged:** PawnIO/SMN source and its tests; GPU-on-LHM;
fan/power-plan backends (ATK); LHM fallback priority for other boards; the
`SmnEnabled` kill-switch.

## Packaging & Prerequisites

PawnIO is an external, user-installed prerequisite (official installer from
`namazso/PawnIO.Setup`; LHM 0.9.6 ships the same installer). CoolControl does
NOT bundle or install any driver. On a machine without PawnIO the app runs
fully (GPU, fans, power plans) and the CPU card shows an honest unavailable
state with the reason. See `CPU-TEMPERATURE.md` for user-facing details.

## Appendix — Gate Cross-References

- G27 (fallback honesty), G29 (CPU card bindings + driverless CPU group),
  G34 (SMN/PawnIO surface + module hash + fixture), G35 (driverless LHM
  binary pin + disabled CPU group) are the enforcement points of this
  record. Run them individually via
  `node scripts/verify-coolcontrol/check.mjs <Gx>`; the ledger in
  `GATES_COOLCONTROL.md` records their evidence.
