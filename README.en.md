# DeskBuds — control your QCY earbuds from Windows

[Português](README.md) · **English**

Free, open-source, local controller for **QCY Buds** earbuds on Windows: per-bud battery, EQ presets,
touch gestures, game mode, find-my-earbud and a tray panel. No account, no cloud.
By **Bernardino JC** (deskbuds.app@gmail.com). Based on [OpenQCY Desktop](https://github.com/GiorgioRafael/OpenQCY-Desktop) (MIT),
rewritten for the QCY Buds, with the original's bugs fixed and PC features the phone app doesn't have.

> [!IMPORTANT]
> **Independent, unofficial app.** DeskBuds is not affiliated with, sponsored, endorsed or supported by
> QCY or Dongguan Hele Electronics Co., Ltd. "QCY" and "QCY Buds" are trademarks of their respective
> owners and appear here only to state which earbuds the app works with.
> No QCY code, image, logo or firmware is part of this project.

> [!WARNING]
> **No warranty.** Provided "as is" under the MIT license. Use at your own risk.
> The app only sends commands observed in the official app and verifies every change by reading the
> earbuds back, but other firmwares are not guaranteed to work. Firmware updates are out of scope.

https://github.com/user-attachments/assets/fc0aad79-d209-4e1f-bcad-7467ee489f42

<p align="center"><sub>Recorded with real QCY Buds · <a href="https://github.com/Bernarjc/deskbuds/releases/download/v0.1.1/DeskBuds-demo.mp4">download the video (MP4)</a></sub></p>

## Download

<p>
  <a href="https://apps.microsoft.com/detail/9P6H5D128G67?referrer=appbadge&mode=direct">
    <img src="https://get.microsoft.com/images/en-us%20dark.svg" width="200" alt="Get it from Microsoft"/>
  </a>
</p>

**Recommended: [Microsoft Store](https://apps.microsoft.com/detail/9P6H5D128G67?referrer=appbadge&mode=direct).**
Free, one-click install, no "Unknown publisher" warning, updates itself.
From the terminal: `winget install --source msstore 9P6H5D128G67`.

Requirements: Windows 10 (version 2004 or newer) or Windows 11, 64-bit (x64 or ARM64), with Bluetooth.

> [!NOTE]
> The interface is available in English and Portuguese. It follows the Windows language and can be
> changed in *Device › Language*. Want another language? Open an issue.

<details>
<summary><b>Portable version (ZIP, no install)</b></summary>

1. From **[Releases](../../releases/latest)**, download `DeskBuds-win-x64.zip`.
2. Extract it to a folder and run `DeskBuds.exe`. No .NET install needed.

The ZIP has no paid code signature, so SmartScreen may warn on first run: click
**More info › Run anyway**. To check the file wasn't tampered with, compare the SHA256 published in
the release: `Get-FileHash .\DeskBuds-win-x64.zip` in PowerShell.

</details>

The earbuds accept one controller at a time: while DeskBuds is connected, the phone app can't connect.
To use your phone, quit DeskBuds from the tray icon.

## Status

The QCY Buds use the **Jieli RCSP protocol** on service `A002`, unlike the `A001` of the models the
original supports. It was decoded from a capture of the official app and verified live:
[docs/protocolo-qcy-buds.md](docs/protocolo-qcy-buds.md) (Portuguese).

| Works on QCY Buds | No capture yet (blocked) |
| --- | --- |
| Connection, L/R battery, name | Sleep mode, balance, rename |
| EQ presets (6) | Custom per-band EQ |
| Gestures (single, double, triple tap, 4th gesture, hold) | Factory reset, clear pairings |
| Game mode, auto power-off | |
| Find earbud (audio beep, like the official app) | |
| Tray, automations, hotkeys, lab | |

## Compatibility

| Level | Earbuds |
| --- | --- |
| Tested | **QCY Buds** (ID 6518, firmware V0.2.0.5), Jieli RCSP on service A002 |
| Likely, untested here | Other QCY models with the standard A001 protocol (e.g. MeloBuds N70, validated by the original project); other QCY models with a Jieli chip and service A002 |
| Other brands | Not supported today. Many use Jieli chips with the same RCSP framing, but settings commands vary by manufacturer; the app only auto-connects to earbuds advertising as QCY. |

Have another QCY model? [Open an issue](../../issues/new/choose) — a Bluetooth capture from the phone app is enough to add support.

## Features

- **Overview:** battery per bud and case (BLE advertisement, characteristic, opcode or Windows estimate), quick settings, nearby earbuds picker.
- **Sound:** presets, 10-band EQ that keeps the factory Q and filter type, suggested curves, saved-curve library, L/R balance.
- **Gestures:** built from the map the earbuds report (including in-call taps); keys you didn't edit are never overwritten.
- **Device:** modes, auto power-off, rename, reset with double confirmation, export/import preferences.
- **Automation:** low-battery alert with hysteresis, automatic game mode per foreground program (restores state on exit), global hotkeys (Ctrl+Alt+G / Ctrl+Alt+E).
- **Lab:** TX/RX log without addresses, read-only queries, advanced mode with custom actions and Android btsnoop capture import.
- **Tray:** panel with battery, preset, game mode and sleep; the app stays connected with the window closed.

## Build and run

Prerequisites: Windows 10 19041+ and .NET 10 SDK.

```powershell
dotnet test tests/DeskBuds.Tests/DeskBuds.Tests.csproj
dotnet run --project src/DeskBuds.App -p:Platform=x64
dotnet run --project tools/DeskBuds.Probe -- scan
```

## Support the project

DeskBuds is and will stay free: no feature is locked behind a donation.
If it helped you, you can leave a tip on **[Ko-fi](https://ko-fi.com/deskbuds)** (PayPal).
It also helps a lot to leave a ⭐ on the repository, a rating on the
[Microsoft Store](https://apps.microsoft.com/detail/9P6H5D128G67), bug reports and captures from other models.

## Contact

**deskbuds.app@gmail.com** — questions, captures from other models and partnerships.
For bugs, please open an [issue](../../issues/new/choose).

Privacy: the app doesn't collect or send any data — see the [privacy policy](PRIVACY.md).

## Credits

OpenQCY Desktop (GiorgioRafael, MIT) · protocol docs and catalog from
[Quicky](https://github.com/hui1601/Quicky) · [HttpKiwi/OpenQCY](https://github.com/HttpKiwi/OpenQCY).
