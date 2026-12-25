# CoolControl

Small Windows tray app fine-tuned specifically for the ASUS TUF A15 FA506IV (Ryzen 7 4800H + RTX 2060).

It checks the laptop model on startup and exits on any other machine, so it will not send EC commands to unsupported hardware.

## What it does

- Switch between Balanced, Turbo, and Silent profiles (separate defaults for AC and battery)
- Turn CPU boost on or off through Windows power plan settings
- Cap battery charging between 50% and 100% (in steps of 10)
- Change keyboard backlight brightness
- Show live CPU/GPU temps, clocks, fan RPM, and battery health
- Minimize to the system tray on close; launching it again brings the window back

Settings are saved in `%APPDATA%\CoolControl\coolcontrol.json`.

## CPU temperature note

Ryzen 7 4800H die temp (`SMN 0x59800`) works best with [PawnIO](https://pawnio.eu) installed. It is not bundled here, and all other controls work fine without it.

## Build

Needs the .NET 8 SDK (`net8.0-windows`, `x64`):

```powershell
dotnet build coolcontrol/coolcontrol.csproj -c Release
```

## CLI

```text
CoolControl.exe --probe              Read hardware and sensor status
CoolControl.exe --probe-watch        Watch live telemetry
CoolControl.exe --profile <0|1|2>    0 = Balanced, 1 = Turbo, 2 = Silent
CoolControl.exe --limit <50..100>    Battery charge limit (50-100, step 10)
CoolControl.exe --diagnostic         Write a diagnostic snapshot
CoolControl.exe --sensordump         Print raw sensor readings
```
