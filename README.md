# AkiCast Win

Tray-resident WinUI 3 sender for Windows. Discovers AirPlay 2 receivers on the LAN, mixes system / app / input audio, and streams through **[AkiCast-lib](https://github.com/AkiraGold/AkiCast-lib)**.

Lives in the notification area. Click the tray icon for the popup: pick a receiver, connect, and stream. Devices and source setup are remembered across launches.

![Idle](docs/screenshots/idle.png)

![Streaming](docs/screenshots/connected.png)

![Bridge](docs/screenshots/bridge.png)

## What it does

- mDNS discovery of AirPlay receivers; remembered device list + last selection
- Mixable audio sources: system loopback, per-app loopback, input devices — each with enable + gain
- Master volume and receiver-reported volume
- Latency: auto or fixed (ms), with an estimated end-to-end readout
- Audio quality: 44.1 or 48 kHz, 16 or 24-bit, remembered per PC (the Bridge keeps its own). Changing it while streaming reconnects
- Live stats: silence insertions, dropped frames, buffered frames
- MMCSS Pro Audio on capture/mix threads, 1 ms timer while streaming
- Inbound UDP firewall rule via UAC on first launch (required for AirPlay timing/control)
- **AkiCast Bridge** remote: when a Bridge is on the LAN, **Bridge** appears top-right — pair once with a 6-digit code (from the Bridge's log, or from **Add device** in an app that's already paired), then the same UI controls the Mini (banner: *Controlling Bridge · …*). Local capture pauses; sources become the Bridge’s detected inputs, which can be mixed together, each with its own gain. Other apps can control the Bridge at the same time; **Paired devices** adds and removes them. **Local** exits Bridge mode.

## Stack

- **Language:** C# / WinUI 3 (Windows App SDK), unpackaged self-contained
- **Audio:** NAudio (WASAPI loopback / capture), float mixing at the stream rate (AkiCast-lib resamples sources that run at another rate)
- **Native:** `akicast.dll` from [AkiCast-lib](https://github.com/AkiraGold/AkiCast-lib)
- **Target:** `net10.0-windows10.0.26100.0` (min OS 10.0.17763), x64

## Setup

Needs .NET 10 SDK, a built `akicast.dll` (shared), and OpenSSL DLLs beside it (same ones the lib was linked against).

```powershell
git clone https://github.com/AkiraGold/AkiCast-Win.git
cd AkiCast-Win

# Build the lib as a shared DLL first (see AkiCast-lib README / docs/WINDOWS.md),
# then copy into native/:
#   native\akicast.dll
#   native\libssl-*.dll / libcrypto-*.dll   # if not already on PATH

dotnet build -c Release -p:Platform=x64
.\bin\x64\Release\net10.0-windows10.0.26100.0\win-x64\AkiCastWin.exe
```

On first run, if no inbound allow rule exists for this exe, Windows shows a UAC prompt and adds a UDP rule named `AkiCast`.

Optional debug log: create `%LOCALAPPDATA%\AkiCast\debug.enabled` — writes `debug.log` and keeps the popup open when focus changes.

## Scripts

```powershell
dotnet build -c Release -p:Platform=x64
dotnet run -c Release -p:Platform=x64 --project AkiCastWin.csproj
```

## Layout

```text
docs/screenshots/     README images
Assets/AppIcon.ico
native/               akicast.dll (+ OpenSSL) — copy from lib build
App.xaml(.cs)         tray lifetime, single-instance, popup show/hide
MainWindow.*          borderless tray popup host
MainPage.*            discover / connect / sources / stream UI (+ Bridge mode)
Poller.cs             native session, mixer, persistence, Bridge remote
BridgeClient.cs       Bridge mDNS browse + HTTP API client
AudioCapture.cs       WASAPI system / app / input workers + resample
AudioSources.cs       source entries, rings, picker lists
Perf.cs               MMCSS + 1 ms timer + FloatRing
FirewallAccess.cs     elevated inbound UDP rule
Native.cs             P/Invoke for akicast.dll
TrayIcon.cs           Shell_NotifyIcon
AkiCastWin.csproj
```

## Disclaimer

AkiCast is an independent, unofficial project. It is not affiliated with, endorsed by, or sponsored by Apple Inc. AirPlay, HomePod, Apple TV and HomeKit are trademarks of Apple Inc., used here only to describe compatibility with those products. The software is provided as is, without warranty. Use it only with devices and networks you own or are authorised to use.

## License

All rights reserved.
