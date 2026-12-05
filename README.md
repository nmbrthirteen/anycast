<p align="center"><img src="docs/icon.png" width="128" alt="AnyCast icon"></p>

# AnyCast

Free, open-source casting from your Mac or Windows PC to almost any smart TV. Send a browser tab, a video link, a file, or a single app window to the TV, with sound, the way AirPlay works for Apple TV.

AnyCast talks to TVs over DLNA, the casting standard most Samsung, LG, Sony, Hisense, TCL, and Philips TVs already support. You don't need a dongle, an account, or an app on the TV.

## What it does

- **Browser tabs:** see every open tab and cast its video in one click. YouTube and most sites play at up to 1080p60 without re-encoding.
- **Files:** drop a video, song, or photo on the window.
- **Send to TV:** moves the app that's playing onto a virtual TV screen and streams it with sound. It keeps playing on another desktop. It also keeps playing with the lid closed when you turn on "Keep casting with the lid closed" in Settings, Power.
- **Mirror:** stream any window or display, muting the Mac so sound only comes from the TV.
- **Chrome extension:** cast the current tab with its sound, even on sites that block downloads.

## Install

1. Download `AnyCast.dmg` from [Releases](../../releases) and drag AnyCast to Applications.
2. Open it. macOS blocks the first launch, because releases are signed with the project's own certificate and aren't notarized by Apple. Click Done.
3. Open System Settings, then Privacy & Security. Under Security, click Open Anyway next to the AnyCast message, and confirm with your password.
4. Allow local network access when macOS asks, so it can find your TV.

On first launch AnyCast downloads the video tools it uses (ffmpeg and yt-dlp, about 110 MB) and keeps yt-dlp up to date.

Requires macOS 26 or later on an Apple silicon Mac.

### Windows

1. Download `AnyCast-Setup.exe` from [Releases](../../releases) and run it. It installs for your user only, so it needs no admin password.
2. Windows SmartScreen may warn about an unrecognized app, since releases aren't code-signed. Click More info, then Run anyway.
3. When Windows Firewall asks, allow AnyCast on private networks so your TV can reach it.
4. The first time you use the TV screen, AnyCast installs Parsec's signed virtual display driver, which asks for admin permission once.

Requires Windows 10 version 2004 or later, 64-bit. Windows 11 hides the yellow capture border while mirroring.

## Build from source

Needs Xcode 26.

```sh
scripts/make-signing-cert.sh   # once: a local signing identity so macOS remembers permissions
./build.sh install             # builds, installs to /Applications, makes build/AnyCast.dmg
```

On Windows, needs the .NET 10 SDK:

```sh
dotnet publish windows/AnyCast/AnyCast.csproj -c Release -o windows/out
```

GitHub Actions builds `AnyCast-Setup.exe` and the signed update zip for every release.

## Compatibility

AnyCast is tested on a Hisense TV with AnyView Cast. Other DLNA TVs should play files and browser videos. Live streams (Mirror, Send to TV) depend on how the TV handles MPEG-TS, and some TVs add a few seconds of delay. Please open an issue with your TV model if something doesn't play.

It doesn't support Chromecast, Apple TV, or Roku, since those use other protocols. Sites with DRM, like most paid sports and movie services, show a black picture: macOS blocks capture of protected video.

## How it works

- Finds TVs with SSDP and controls them over UPnP AVTransport.
- A built-in HTTP server streams files with range support. Web videos go to the TV directly when it can play them. Otherwise ffmpeg relays them, re-encoding only what the TV can't play.
- Mirroring uses ScreenCaptureKit and hardware H.264 in MPEG-TS at a constant rate, with live latency correction.
- The TV screen is a virtual display created through private SkyLight APIs, so a future macOS update could break it.
- "Keep casting with the lid closed" asks for your password once and adds the sudoers rule `/etc/sudoers.d/anycast-pmset`. The rule lets your user run only `pmset -a disablesleep 1` and `pmset -a disablesleep 0` without a password. Turning the setting off deletes the rule, which asks for your password again.

On Windows:

- Mirroring uses Windows.Graphics.Capture, scales and converts to NV12 on the GPU, and encodes with the first hardware encoder that works (NVIDIA, Intel, AMD, then Media Foundation), tuned for low delay. Sound comes from WASAPI loopback.
- Browser tabs come from UI Automation. Pausing and the resume position come from Windows' media controls.
- The TV screen is a Parsec virtual display. It disappears on its own if AnyCast quits unexpectedly.
- "Keep casting with the lid closed" sets the power plan's lid action to Do nothing while casting, and puts it back afterwards.
- For games, use Low-delay cast in the tray menu. It opens Windows' Cast panel (Miracast, about 100 ms) on TVs that support screen mirroring.

Logs are in `~/Library/Logs/AnyCast.log` on Mac and `%LOCALAPPDATA%\AnyCast\Logs\AnyCast.log` on Windows.

## License

MIT
