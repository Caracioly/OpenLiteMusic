<p align="center">
  <img src="assets/logo.png" width="128" alt="OpenLite Music logo">
</p>

<h1 align="center">OpenLite Music</h1>

<p align="center">A lightweight desktop client for YouTube Music on Windows.</p>

---

OpenLite Music opens the official YouTube Music web app in a native window, exactly as
Google ships it. It uses the **WebView2** engine that already ships with Windows instead of
bundling a whole browser, and focuses on doing that with as little overhead as possible.

## Principles

1. **Fidelity.** The page is never modified: no injected themes, CSS, ad blocking or UI
   changes. What you see is the standard YouTube Music.
2. **Measured efficiency.** An optimization only stays if measurements show it helps.
3. **Responsiveness.** Startup, restore-from-minimized and smoothness matter as much as RAM.

## Performance

Compared with YouTube Music in a Chrome app window, on the same machine, with music playing
and the window minimized (two rounds of 60 minutes per app):

| | OpenLite Music | Chrome | Difference |
|---|---:|---:|---:|
| RAM shown in Task Manager | **311 MB** | 546 MB | **−43%** |
| Committed memory | **494 MB** | 707 MB | **−30%** |
| CPU (average) | 0.20% | 0.19% | same |
| Processes | 8 | 11 | |
| Startup until usable (median) | **1.9 s** | 2.5 s | |
| Restore from minimized (median) | **45 ms** | 73 ms | |

Chrome ran in a separate, empty profile with no extensions, which is its best case. Every
process of each app was counted. Results come from one Windows 11 machine and will vary with
hardware, playlist and YouTube Music updates.

**Under the hood:** besides avoiding a bundled browser, the app runs WebView2 with
`--in-process-gpu` and `--js-flags=--optimize-for-size`. In testing, this pair cut committed
memory by about 31% with the window open and 25% minimized compared with stock settings,
with no change in CPU, startup or restore time. `--disable-gpu` saved slightly more memory
but used about 15× more CPU when playing music videos, so it was not adopted.

## Features

- Official YouTube Music web app, signed in with your Google account
- Chromium settings tuned by measurement for lower memory, with no CPU or speed cost
- Dark title bar and dark tray menu
- Tray icon with Play/Pause, Next and Previous
- Keyboard media keys and the Windows media controls work, even while minimized
- Opening it again brings the existing window to the front
- Remembers window size, position and maximized state
- Clear messages if WebView2 is missing or stops; the page reloads by itself if it crashes
- Follows the Windows display language (English, Portuguese), falling back to English
- Separate from your browser: closing or restarting Chrome/Edge does not stop the music
- Tiny executable (about 1.4 MB with its DLLs), no installer needed

## Download

Get the latest `OpenLiteMusic-win.zip` from [Releases](../../releases), extract it anywhere
and run `OpenLiteMusic.exe`. Keep all files from the zip in the same folder.

**Requirements:** Windows 10 or 11 with the Microsoft Edge WebView2 Runtime and .NET Framework 4.8.
Both come with current Windows. If WebView2 is missing, the app tells you and links to the
official download page.

## Build from source

Requires the [.NET SDK](https://dotnet.microsoft.com/download) (8 or newer). Clone this
repository, then in its folder:

```
dotnet publish -c Release -o publish
```

Run `publish\OpenLiteMusic.exe`.

## Translations

UI strings live in the `Strings` class in [`Program.cs`](Program.cs). To add a language, copy the
`"en"` block, change the key to the two-letter language code (for example `"es"`) and translate.

## Task Manager

The web engine runs in `msedgewebview2.exe` processes, which Windows labels "WebView2 Manager".
This name comes from Microsoft's runtime and cannot be changed by apps. They are grouped under
OpenLite Music in the Processes tab.

## Disclaimer

OpenLite Music is an independent project. It is not affiliated with, endorsed by or
sponsored by YouTube or Google. YouTube Music is a trademark of Google LLC.
All content is loaded from the official website.

## License

[MIT](LICENSE)
