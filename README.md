# Meetion MT-MK12 & MX Master 4 Battery Tray

A lightweight (~36 KB) native Windows 11/10 system tray indicator that reads live battery percentages for both the **Meetion MT-MK12** 2.4GHz wireless mechanical keyboard (via raw USB HID) and the **Logitech MX Master 4** mouse (via Windows Bluetooth LE PnP properties) — with zero background bloat, no Electron driver required, and automatic Windows 11 taskbar pinning.

![Tray icon states preview](assets/tray_preview.png)

![Flyout preview](assets/flyout_preview.png)

## Why This Exists

Windows only shows native battery percentages in **Settings → Bluetooth & devices** for peripherals connected over **Bluetooth LE** (via the standard GATT Battery Service `0x180F`). When a wireless keyboard is connected over its **2.4GHz USB receiver**, Windows sees a generic composite USB HID device with no standard HID Power Device battery descriptor, so the OS cannot display its charge level.

The stock vendor software (`MEETION Driver`, an Electron wrapper around `iot_driver_v177.exe`) queries battery status through a vendor-defined HID feature report. This utility speaks that exact HID protocol natively in ~900 lines of dependency-free C# using Windows' built-in .NET Framework 4 compiler (`csc.exe`).

---

## Keyboard Hardware Details

All hardware identifiers below were captured directly from a **Meetion MT-MK12** and its 2.4GHz USB dongle on Windows 11.

### Model & Physical Specs

| Property | Specification |
| --- | --- |
| **Model** | **Meetion MT-MK12** (MK12) |
| **Layout** | 65% compact mechanical keyboard (68 / 69 keys, full-key NKRO) |
| **Connectivity** | Tri-Mode — 2.4GHz Wireless Dongle, Bluetooth 5.0, Detachable USB-C Wired |
| **Battery Capacity** | **2000 mAh** rechargeable lithium battery |
| **Battery Life** | Up to **300 hours** (RGB backlight off); ~10–20 hours (RGB on) |
| **Charging Time** | ~**4 hours** via USB-C |
| **Switches & Mount** | Full-key hot-swappable (3-pin / 5-pin), pre-lubed POM linear switches, top-mount with EVA sandwich foam |
| **Backlight** | RGB (22 lighting modes) |
| **Dimensions** | 320 × 116.5 × 40 mm |

### USB Descriptors & Chipset

| Property | 2.4GHz Wireless Dongle Mode | USB Wired Mode |
| --- | --- | --- |
| **Brand / Bus Description** | `MEETION Wireless` | `MEETION Keyboard` |
| **USB Vendor ID (VID)** | `0x3151` (Yichip Microelectronics / RongYuan) | `0x3151` |
| **USB Product ID (PID)** | `0x4011` | `0x4015` |
| **Hardware Revision (`bcdDevice`)** | `0x0502` (`REV_0502`) | `0x0106` (`REV_0106`) |
| **Windows Hardware ID** | `USB\VID_3151&PID_4011&REV_0502` | `USB\VID_3151&PID_4015&REV_0106` |
| **USB Device Class** | USB Composite Device (`00/00/00`) | USB Composite Device (`00/00/00`) |
| **Controller / Protocol Family** | RongYuan (`RY5088` / Yichip) IoT HID protocol | RongYuan (`RY5088` / Yichip) IoT HID protocol |
| **Stock Driver Stack** | `MEETION Driver` (`iot_driver_v177.exe`) | `MEETION Driver` (`iot_driver_v177.exe`) |

> **Compatibility note:** Because `0x3151:0x4011` is the shared RongYuan 2.4GHz wireless receiver platform, this tool should also work with other RongYuan-based wireless keyboards that share the same VID/PID and `0xF7` status command (including several Akko, MonsGeek, and Meetion multi-mode / 2.4GHz boards).

### USB HID Interface Map (`VID_3151&PID_4011`)

The 2.4GHz dongle enumerates as a 3-interface USB composite device exposing 7 HID top-level collections:

| Interface / Collection | HID Class | Usage Page | Usage | In / Out / Feature (bytes) | Role |
| --- | --- | --- | --- | --- | --- |
| `MI_00` | Keyboard | `0x0001` | `0x0006` | `9 / 2 / 0` | Boot / standard 6KRO keyboard |
| `MI_01&COL01` | Consumer Control | `0x000C` | `0x0001` | `3 / 0 / 0` | Media & volume keys |
| `MI_01&COL02` | System Control | `0x0001` | `0x0080` | `2 / 0 / 0` | Power / sleep keys |
| `MI_01&COL03` | Keyboard | `0x0001` | `0x0006` | `16 / 0 / 0` | Extended / NKRO keyboard |
| `MI_01&COL04` | Mouse | `0x0001` | `0x0002` | `8 / 0 / 0` | Virtual mouse / macro pointer |
| `MI_01&COL05` | Vendor Input | `0xFFFF` | `0x0001` | `4 / 0 / 0` | Vendor event stream |
| **`MI_02`** | **Vendor Control** | **`0xFFFF`** | **`0x0002`** | **`0 / 0 / 65`** | **Telemetry & battery query endpoint** |

---

## Battery Polling HID Protocol (`0xF7`)

Battery and link status are polled from the `MI_02` vendor control interface (`UsagePage = 0xFFFF`, `Usage = 0x0002`, `FeatureReportByteLength = 65`) using standard Win32 `HidD_SetFeature` followed by `HidD_GetFeature`.

### Request Packet (65 bytes)

Commands with the high bit set (`0x80`–`0xFF`) are answered directly by the 2.4GHz dongle from its cached RF state, avoiding unnecessary radio wakeups on the keyboard.

| Byte Index | Value | Meaning |
| --- | --- | --- |
| `0` | `0x00` | HID Report ID |
| `1` | `0xF7` | `GET_BATTERY` / dongle status opcode |
| `2..7` | `0x00` | Padding |
| `8` | `0x08` | Bit7 checksum: `(0xFF - sum(bytes[1..7])) & 0xFF` = `0xFF - 0xF7` = `0x08` |
| `9..64` | `0x00` | Zero-padded remainder |

### Response Packet (65 bytes, read after ~45 ms)

| Byte Index | Example (100% online) | Meaning |
| --- | --- | --- |
| `0` | `0x00` | HID Report ID |
| `1` | `0x00` | Indicator flags (pending relayed reply status) |
| `2` | `0x64` (`100`) | **Keyboard battery percentage (`0`–`100`)** |
| `3` | `0x00` | Paired mouse battery percentage (if present on same dongle) |
| `4` | `0x00` | **Keyboard online flag (`0` = online, non-zero = offline / sleeping)** |
| `5` | `0x01` | Paired mouse online flag (`0` = online, `1` = not present) |

**Known firmware behavior:** The stock RongYuan `0xF7` frame reliably reports battery percentage and online/sleep state, while wired charging is detected separately by checking for the wired USB PID (`0x3151:0x4015`).

---

## Logitech MX Master 4 Bluetooth LE Telemetry

The **Logitech MX Master 4** (`VID 0x046D`, `PID 0xB042`, `REV 0x0017`, Bluetooth LE GATT Battery Service `0x180F`) is read directly through Win32 `setupapi.dll` (`SetupDiGetClassDevs` on `GUID_DEVCLASS_BLUETOOTH` `{E0CBF06C-CD8B-4647-BB8A-263B43F0F974}` + `SetupDiGetDevicePropertyW`):

| PnP `DEVPROPKEY` | Type | Meaning |
| --- | --- | --- |
| `{A45C254E-DF1C-4EFD-8020-67D146A850E0}, 14` | `String` | Friendly name (`MX Master 4`) |
| `{104EA319-6EE2-4701-BD47-8DDBF425BBE5}, 2` | `Byte` | Live battery percentage (`0`–`100`) |
| `{83DA6326-97A6-4088-9453-A1923F573B29}, 15` | `Boolean` | Live Bluetooth LE connection state (`True` / `False`) |

Also detects other Bluetooth LE Logitech MX mice (`MX Master`, `MX Anywhere`, `MX Vertical`, `MX Ergo`) automatically.

---

## Features

- **Dual-bar live tray icon:** Displays the lower battery percentage of the two active devices above two stacked rounded pill bars (top bar = Meetion MT-MK12, bottom bar = MX Master 4), rendered crisply at native DPI (`24×24` at 150% DPI). Right-click lets you switch the tray icon between **Auto (lowest + dual bars)**, **Keyboard only**, or **Mouse only**.
- **Color states:**
  - Emerald green (`>= 46%`)
  - Warm amber (`21%–45%`)
  - Soft red (`<= 20%`) with one-time low-battery Windows notifications at `<= 20%` and `<= 10%`
  - Sky blue when connected in wired USB mode (`PID_4015`)
  - Dimmed gray retaining the last known percentage when the keyboard enters wireless sleep
- **Theme-aware:** Automatically adapts text and track contrast to Windows Dark and Light taskbar modes.
- **Click flyout & right-click menu:** Left-click opens a compact rounded flyout above the taskbar showing percentage, connection state, last refresh timestamp, and a manual Refresh button. Right-click offers Refresh, Run at Windows startup toggle, and Exit.
- **Battery-friendly polling:** Queries the dongle once every 60 seconds, immediately on Windows resume from sleep, and on click.
- **Dynamic USB port detection:** Enumerates HID interfaces by `VID`/`PID` and usage page on every poll, surviving USB port swaps and dongle replugs.
- **First-run Windows 11 taskbar pinning:** Automatically sets `IsPromoted = 1` once under `HKCU\Control Panel\NotifyIconSettings` so the icon sits visibly in the taskbar tray rather than hidden in the overflow chevron (and respects manual unpinning afterward).
- **Single-instance & leak-free:** Enforces a per-session mutex and destroys previous native `HICON` handles on every redraw.

---

## Build From Source

No Visual Studio or .NET SDK installation is needed — Windows includes the C# compiler (`csc.exe`) in `.NET Framework 4`.

```powershell
.\build.ps1
```

This compiles `KeyboardBatteryTray.exe` directly from `Program.cs` with `app.ico` embedded.

To also register it to start automatically with Windows:

```powershell
.\build.ps1 -InstallStartup
```

### Download Prebuilt Binary

Check the [Releases](../../releases) tab for the standalone `KeyboardBatteryTray.exe`.

---

## CLI Utilities

`KeyboardBatteryTray.exe` includes two lightweight helper switches for diagnostics:

- `KeyboardBatteryTray.exe --test-read <output.txt>` — performs a single HID battery read and writes `State|Percentage|Timestamp` to the file.
- `KeyboardBatteryTray.exe --preview <outputDir>` — renders `tray_preview.png` showing sample icon states at 24×24 px on a dark taskbar background.

---

## License

MIT — see [LICENSE](LICENSE).
