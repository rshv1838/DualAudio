# DualAudio

A small Windows tool for:

1. **Same sound on two (or more) Bluetooth devices at once.** For example, two people with
   their own headphones watching one movie, or headphones plus a Bluetooth speaker.
2. **Different apps on different devices.** For example, a game on your headphones while
   music plays on a speaker.
3. **Connecting and disconnecting paired Bluetooth headphones and speakers** with one click,
   without opening Windows settings.

Requires Windows 10 (version 1803 or later) or Windows 11, 64-bit. No installer and no
.NET install needed. `DualAudio.exe` is self-contained.

The window uses the **Microsoft Edge WebView2 Runtime** to draw its interface. It is built
into Windows 11 and installed on almost every up-to-date Windows 10 PC. If it is missing,
DualAudio shows a download link (free, from Microsoft).

## Download

Get the latest **DualAudio-win-x64.zip** (or **DualAudio-win-arm64.zip** for Windows on ARM)
from this repository's **Releases** page, unzip it and run `DualAudio.exe`.

Every push is also built automatically (GitHub **Actions** tab → latest **Build** run →
*Artifacts*), so you can try a change before it's released.

## The window

A frosted-glass window with four pages in the sidebar: **Devices**, **Listen together**,
**App routing** and **Settings**. A small player at the bottom of the sidebar starts and
stops sharing from any page. It follows the Windows light or dark app mode.

**Settings › Glass effect** chooses the finish:

| Option | What you see | Where it works |
|---|---|---|
| **Acrylic** | Real frosted glass: a blurred view of whatever is behind the window, drawn by Windows. | Windows 11 22H2 or later, with *Transparency effects* on. |
| **Mica** | A soft blur of your desktop wallpaper, like Windows 11 apps. | Everywhere. |
| **Solid** | A plain background. Lightest on battery. | Everywhere. |
| **Auto** (default) | Acrylic where it works, otherwise Mica, or Solid when transparency effects are off. | |

Like other Windows 11 apps, acrylic turns into a plain colour while the window is not
active or when battery saver is on. If acrylic ever looks wrong on your PC (for example a
black background), switch to **Mica**.

Closing the window frees the interface completely; sharing keeps running from the
notification-area icon (unless you turn that off in Settings).

---

## Quick start

1. Run `DualAudio.exe`. The file isn't code-signed, so Windows SmartScreen may warn you the
   first time. Click **More info → Run anyway**.
2. **Devices:** click **Connect** on each pair of headphones or speaker. If one isn't
   listed, pair it once with **Pair new device** (Windows Bluetooth settings).
3. **Listen together**
   * Under **Copy the sound of**, choose the device Windows plays to (it is marked
     "Windows default"). That device keeps playing normally.
   * Under **Play it on**, switch on the other device(s).
   * Press the round power button.
   * If one device plays earlier than the other, increase **Delay** on the *early* one until
     they match.
4. **App routing:** choose a device for each app. Windows remembers the choice per app.
   Switch on **All apps** to list apps that aren't playing right now.

You can use both features together. Send some apps to the device you copy from in
**Listen together** to hear them everywhere, and send other apps to one device only.

## Best sync: use a virtual cable as the source

The source device in **Listen together** plays the sound directly. The copies go through DualAudio first,
so they arrive a little later, and you can't delay the source itself. To make all devices
match exactly:

1. Install the free **VB-CABLE** virtual audio device (vb-audio.com).
2. In **Listen together**, choose **CABLE Input** as the source and click
   **Make it the Windows default**.
3. Switch on **all** your real devices (both headphones, a speaker…) and press the power
   button.

Now every real device gets a copy that went through the same path. Use **Delay** only to
correct differences between the Bluetooth devices themselves (some models add more delay
than others).

## How it works

* **Capture:** WASAPI loopback capture of the chosen playback device (or normal capture of a
  recording device).
* **One sync buffer per output device:** a jitter buffer plus an adaptive resampler. Every
  sound card or Bluetooth device runs on its own clock, so two outputs fed from the same
  source slowly drift apart (about 0.25 s after 10 minutes at a typical 400 ppm
  difference). DualAudio keeps each buffer at a fixed fill level by changing playback speed
  very slightly (at most ±0.5 %, which you can't hear). Large errors, such as dropouts or
  delay changes, are fixed immediately. The tests in `tests/` simulate this: after 10
  simulated minutes, two outputs with opposite clock errors stay within 0.3 ms of each other.
* **Playback:** WASAPI shared mode on each device, at that device's own sample rate.
* **Recovery:** if a Bluetooth device disconnects, DualAudio retries until it comes back,
  then resumes playing to it.
* **Per-app output:** Windows' own per-app device preference (the same setting as
  *Settings › Sound › Volume mixer*). It is set through the internal
  `AudioPolicyConfig` interface that tools such as EarTrumpet also use.
* **Bluetooth connect/disconnect:** the `KSPROPSETID_BtAudio` one-shot reconnect/disconnect
  request to the Bluetooth audio driver. This is what the Windows **Connect** button uses.
* **Windows default device:** the `IPolicyConfig` interface used by the Sound control panel.
* **Interface:** HTML/CSS in WebView2 (`src/DualAudio/Web`, embedded in the exe). Acrylic is
  Windows 11's own system backdrop (`DWMWA_SYSTEMBACKDROP_TYPE`) showing through a
  transparent WebView2. The page talks to the app with small JSON messages. Opening
  `Web/index.html` in a normal browser shows a preview with sample devices.

## Troubleshooting

| Problem | Fix |
|---|---|
| Crackles or dropouts | Raise **Buffer** in **Listen together** (try 100–150 ms). Keep the devices near the PC. Two Bluetooth devices share one radio, and Wi-Fi on 2.4 GHz can interfere. |
| Sounds like a phone call | An app opened the headset's **microphone**, which switches Bluetooth to call mode. Choose another microphone in Windows sound settings. |
| An app doesn't switch device (**App routing**) | Pause and play again, or restart the app. Some apps pick their device only at start. |
| Connect does nothing | Switch the device on, make sure it isn't connected to a phone, or connect it once from Windows Bluetooth settings. |
| The window stays empty or shows a WebView2 message | Install the WebView2 Runtime from the link shown, then reopen DualAudio. Sharing keeps working from the tray icon meanwhile. |
| Glass looks black or odd | **Settings › Glass effect › Mica** (or Solid). |
| Something else | Check `%APPDATA%\DualAudio\log.txt` (**Settings › Open log folder**). |

Settings are stored in `%APPDATA%\DualAudio\settings.json` (the window's browser data in
`%LOCALAPPDATA%\DualAudio\WebView2`). **Settings** can start DualAudio when you sign in and
keep it running in the notification area. Start it with `--devtools` to get the browser
developer tools in the window.

## Building from source

GitHub Actions builds and tests every push (`.github/workflows/build.yml`). To publish a
release, push a version tag; the workflow builds both exes and attaches the zips:

```
git tag v1.2.0
git push origin v1.2.0
```

Without git: open **Actions › Build › Run workflow**, type the version (for example `1.2.0`)
and click **Run workflow**. Either way, the version also shows in the app. To build on your own PC you need the .NET 10 SDK.

```
build.cmd
```

or

```
dotnet publish src/DualAudio -c Release -r win-x64 --self-contained true ^
  -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -o dist
```

Use `-r win-arm64` for ARM PCs. Run the tests (they also run on Linux and macOS) with
`dotnet test tests/DualAudio.Core.Tests`.

Project layout:

```
src/DualAudio.Core/     platform-neutral audio code (format conversion, channel mixing, sync buffer)
src/DualAudio/          Windows app: WASAPI engine, Bluetooth / per-app / default-device interop, window host
src/DualAudio/Web/      the interface (index.html, app.css, app.js); open index.html in a browser to preview
tests/                  unit tests and clock-drift simulations for the core library
```

Uses [NAudio](https://github.com/naudio/NAudio) (MIT) and
[Microsoft Edge WebView2](https://developer.microsoft.com/microsoft-edge/webview2/).
